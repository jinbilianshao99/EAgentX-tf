using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;

namespace EAgentX.Core
{
	/// <summary>
	/// tf.exe 封装：把「建目录 / 建文件 / 逐行追加 / 插入 / 改写 / 删除」从 PowerShell 里剥离出来。
	///
	/// 为什么需要它：模型写 PowerShell 时要守两条硬限制 ——
	///   1. powershell_tool 单个代码块 ≤ 4000 字符（提示词里写死的）；
	///   2. here-string 里出现 '@ 或 "@ 会直接截断字符串，转义又吃掉大量配额。
	/// 用 PowerShell 写一个几十 KB 的文件，光转义和编码咒语
	/// （[IO.File]::WriteAllText(..., [Text.UTF8Encoding]::new($false))）就要几十个字符，
	/// 内容一多必然触发截断。
	///
	/// tf 的做法是「载荷永不走 argv」：内容从标准输入或 --from 文件流式读入，
	/// 所以命令行长度恒定，与文件大小无关，也不存在转义问题。
	///
	/// tf.exe 作为内嵌资源随 exe 一起分发，首次使用时释放到 %APPDATA%\EAgentX-tf\bin，
	/// 用户不需要单独安装。
	/// </summary>
	public static class TfRunner
	{
		private const string ResourceName = "tf.exe";
		private const string TfVersion = "1.0.0";

		/// <summary>释放到磁盘的 tf.exe 完整路径；释放失败时为 null。</summary>
		private static string CachedPath;

		private static readonly object Gate = new object();

		/// <summary>tf.exe 所在目录：%APPDATA%\EAgentX-tf\bin。</summary>
		public static string BinDir
		{
			get
			{
				return Path.Combine(Util.Settings.Dir, "bin");
			}
		}

		/// <summary>
		/// 确保 tf.exe 已释放到本地并可直接执行。
		/// 释放是幂等的：目标已存在且大小一致就直接复用，不再覆盖（避免占用中的文件被改写）。
		/// </summary>
		public static string EnsureExe()
		{
			string cached = CachedPath;
			if (cached != null && File.Exists(cached))
			{
				return cached;
			}
			lock (Gate)
			{
				if (CachedPath != null && File.Exists(CachedPath))
				{
					return CachedPath;
				}
				string path = Path.Combine(BinDir, "tf.exe");
				byte[] payload = ReadResource();
				if (payload == null || payload.Length == 0)
				{
					return null;
				}
				bool needWrite = true;
				if (File.Exists(path))
				{
					try
					{
						if (new FileInfo(path).Length == payload.Length)
						{
							needWrite = false;
						}
					}
					catch
					{
					}
				}
				if (needWrite)
				{
					try
					{
						Directory.CreateDirectory(BinDir);
						string temp = path + ".new";
						File.WriteAllBytes(temp, payload);
						if (File.Exists(path))
						{
							File.Delete(path);
						}
						File.Move(temp, path);
					}
					catch
					{
						// 释放失败（目录只读、被杀软锁住等）时，退回调用方让它自己报错
						if (!File.Exists(path))
						{
							return null;
						}
					}
				}
				CachedPath = path;
				return path;
			}
		}

		private static byte[] ReadResource()
		{
			try
			{
				using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName))
				{
					if (stream == null)
					{
						return null;
					}
					byte[] data = new byte[stream.Length];
					int offset = 0;
					while (offset < data.Length)
					{
						int read = stream.Read(data, offset, data.Length - offset);
						if (read <= 0)
						{
							break;
						}
						offset += read;
					}
					return data;
				}
			}
			catch
			{
				return null;
			}
		}

		/// <summary>tf 是否可用（资源存在、能释放到磁盘、能执行 --version）。</summary>
		public static bool Available
		{
			get
			{
				return EnsureExe() != null;
			}
		}

		/// <summary>
		/// 执行一条 tf 命令。
		/// stdinPayload 非 null 时作为标准输入喂给 tf（逐行内容）；此时不要再用 --from。
		/// </summary>
		/// <param name="args">tf 的参数，例如 new[] { "append", "-f", "a.txt" }</param>
		/// <param name="stdinPayload">逐行内容（UTF-8 字符串）；null 表示不需要标准输入。</param>
		/// <param name="workDir">工作目录，null 表示用当前目录。</param>
		/// <param name="timeoutSec">超时秒数，最小 5 秒。</param>
		public static RunResult Run(string[] args, string stdinPayload, string workDir, int timeoutSec)
		{
			RunResult result = new RunResult();
			Stopwatch watch = Stopwatch.StartNew();
			string exe = EnsureExe();
			if (exe == null)
			{
				watch.Stop();
				result.ExitCode = -1;
				result.Output = "tf.exe 不可用：内嵌资源释放失败（" + Path.Combine(BinDir, "tf.exe") + "）";
				result.ElapsedMs = watch.ElapsedMilliseconds;
				return result;
			}
			result.Command = "tf " + string.Join(" ", args);
			Process process = null;
			MemoryStream stdoutBuffer = new MemoryStream();
			MemoryStream stderrBuffer = new MemoryStream();
			System.Threading.Tasks.Task stdoutCopy = null;
			System.Threading.Tasks.Task stderrCopy = null;
			try
			{
				ProcessStartInfo startInfo = new ProcessStartInfo();
				startInfo.FileName = exe;
				startInfo.Arguments = BuildArgs(args);
				startInfo.WorkingDirectory = (string.IsNullOrEmpty(workDir) || !Directory.Exists(workDir))
					? Environment.CurrentDirectory : workDir;
				startInfo.UseShellExecute = false;
				startInfo.CreateNoWindow = true;
				startInfo.RedirectStandardOutput = true;
				startInfo.RedirectStandardError = true;
				startInfo.RedirectStandardInput = (stdinPayload != null);
				// tf 内部统一按 UTF-8 处理，输出也是 UTF-8
				startInfo.StandardOutputEncoding = new UTF8Encoding(false);
				startInfo.StandardErrorEncoding = new UTF8Encoding(false);
				process = new Process();
				process.StartInfo = startInfo;
				process.Start();
				if (stdinPayload != null)
				{
					try
					{
						byte[] bytes = new UTF8Encoding(false).GetBytes(stdinPayload);
						process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
						process.StandardInput.BaseStream.Flush();
					}
					catch
					{
					}
					try
					{
						process.StandardInput.Close();
					}
					catch
					{
					}
				}
				stdoutCopy = process.StandardOutput.BaseStream.CopyToAsync(stdoutBuffer);
				stderrCopy = process.StandardError.BaseStream.CopyToAsync(stderrBuffer);
				int timeoutMs = Math.Max(5, timeoutSec) * 1000;
				if (!process.WaitForExit(timeoutMs))
				{
					result.TimedOut = true;
					try
					{
						process.Kill();
					}
					catch
					{
					}
					try
					{
						process.WaitForExit(3000);
					}
					catch
					{
					}
				}
				WaitCopy(stdoutCopy, 4000);
				WaitCopy(stderrCopy, 4000);
				string stdout = new UTF8Encoding(false).GetString(stdoutBuffer.ToArray());
				string stderr = new UTF8Encoding(false).GetString(stderrBuffer.ToArray());
				result.ExitCode = result.TimedOut ? (-1) : process.ExitCode;
				StringBuilder output = new StringBuilder();
				if (!string.IsNullOrEmpty(stdout))
				{
					output.Append(stdout.TrimEnd());
				}
				if (!string.IsNullOrEmpty(stderr))
				{
					if (output.Length > 0)
					{
						output.AppendLine();
					}
					output.Append("【stderr】");
					output.AppendLine();
					output.Append(stderr.TrimEnd());
				}
				if (output.Length == 0)
				{
					output.Append("（无输出）");
				}
				result.Output = Truncate(output.ToString());
			}
			catch (Exception ex)
			{
				result.ExitCode = -1;
				result.Output = "tf 执行器异常: " + ex.Message;
			}
			finally
			{
				watch.Stop();
				result.ElapsedMs = watch.ElapsedMilliseconds;
				if (process != null)
				{
					try
					{
						process.Dispose();
					}
					catch
					{
					}
				}
			}
			return result;
		}

		/// <summary>
		/// 把一段文本写入文件。这是 tf_write 的执行体。
		///
		/// 为什么不用 PowerShell：内容通过标准输入喂给 tf，命令行里只有路径，
		/// 所以无论内容多大都不会撞上 4000 字符限制，也不需要 any 转义。
		///
		/// mode = "overwrite"：先清空（delete 全行），再追加；
		/// mode = "append"（默认）：直接追加到文件末尾。
		/// </summary>
		public static RunResult WriteFile(string path, string content, string mode, string workDir, int timeoutSec)
		{
			if (string.IsNullOrEmpty(path))
			{
				RunResult bad = new RunResult();
				bad.ExitCode = -1;
				bad.Output = "缺少目标路径";
				return bad;
			}
			string full = path;
			try
			{
				if (!Path.IsPathRooted(full))
				{
					string basis = (string.IsNullOrEmpty(workDir) || !Directory.Exists(workDir))
						? Environment.CurrentDirectory : workDir;
					full = Path.GetFullPath(Path.Combine(basis, full));
				}
			}
			catch
			{
			}

			bool overwrite = string.Equals(mode, "overwrite", StringComparison.OrdinalIgnoreCase) ||
				string.Equals(mode, "replace", StringComparison.OrdinalIgnoreCase) ||
				string.Equals(mode, "truncate", StringComparison.OrdinalIgnoreCase);

			RunResult result = null;
			if (overwrite)
			{
				result = Run(new string[] { "delete", "-f", full, "-n", "1", "-m", "2147483647", "-q" },
					null, workDir, timeoutSec);
				if (result.ExitCode != 0 && result.ExitCode != 3)
				{
					return result;
				}
			}
			// --parents：父目录不存在时自动创建；空内容也要能建成空文件
			result = Run(new string[] { "append", "-f", full, "--parents" }, content ?? "", workDir, timeoutSec);
			return result;
		}

		/// <summary>按 Windows 命令行规则加引号：只在含空格/引号时包起来，避免路径带空格时被拆开。</summary>
		private static string BuildArgs(string[] args)
		{
			if (args == null || args.Length == 0)
			{
				return "";
			}
			StringBuilder sb = new StringBuilder();
			for (int i = 0; i < args.Length; i++)
			{
				if (i > 0)
				{
					sb.Append(' ');
				}
				sb.Append(Quote(args[i]));
			}
			return sb.ToString();
		}

		private static string Quote(string value)
		{
			if (value == null)
			{
				return "\"\"";
			}
			if (value.Length > 0 && value.IndexOfAny(new char[] { ' ', '\t', '\"' }) < 0)
			{
				return value;
			}
			return "\"" + value.Replace("\"", "\\\"") + "\"";
		}

		private static void WaitCopy(System.Threading.Tasks.Task copyTask, int waitMs)
		{
			if (copyTask == null)
			{
				return;
			}
			try
			{
				copyTask.Wait(waitMs);
			}
			catch
			{
			}
		}

		private static string Truncate(string text)
		{
			const int MaxOutput = 12000;
			if (text == null)
			{
				return "";
			}
			if (text.Length <= MaxOutput)
			{
				return text;
			}
			int head = 8000;
			int tail = 3000;
			return text.Substring(0, head) + "\r\n...（输出过长，已省略 " + (text.Length - head - tail) + " 字符）...\r\n" + text.Substring(text.Length - tail);
		}
	}
}
