using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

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
		private const string TfVersion = "1.5.1";
		private const int MaxCapturedOutputBytes = 256 * 1024;

		/// <summary>释放到磁盘的 tf.exe 完整路径；释放失败时为 null。</summary>
		private static string CachedPath;

		private static readonly object Gate = new object();

		// 与 vendor/tf/src/lock_win.cpp 保持完全相同的锁文件和 Win32 共享语义。
		private const uint GenericReadWrite = 0xC0000000;
		private const uint OpenAlways = 4;
		private const uint FileAttributeHidden = 0x2;
		private const uint FileAttributeNormal = 0x80;
		private const uint MoveFileReplaceExisting = 0x1;
		private const uint MoveFileWriteThrough = 0x8;
		private const uint ReplaceFileIgnoreMergeErrors = 0x2;
		private const int ErrorAccessDenied = 5;
		private const int ErrorSharingViolation = 32;

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
		private static extern SafeFileHandle CreateFileNative(string fileName, uint desiredAccess, uint shareMode,
			IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "DeleteFileW")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool DeleteFileNative(string fileName);

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ReplaceFileW")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool ReplaceFileNative(string replacedFileName, string replacementFileName,
			string backupFileName, uint replaceFlags, IntPtr exclude, IntPtr reserved);

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "MoveFileExW")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool MoveFileExNative(string existingFileName, string newFileName, uint flags);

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
		/// 释放是幂等的：以嵌入资源的 SHA-256 校验目标文件；版本变化时使用同目录临时文件原子替换。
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
				byte[] payload = ReadResource();
				if (payload == null || payload.Length == 0)
				{
					return null;
				}

				string path = Path.Combine(BinDir, "tf.exe");
				string temp = null;
				try
				{
					Directory.CreateDirectory(BinDir);
					string embeddedHash = Sha256(payload);
					bool current = false;
					if (File.Exists(path))
					{
						try
						{
							current = string.Equals(Sha256File(path), embeddedHash, StringComparison.OrdinalIgnoreCase);
						}
						catch
						{
							current = false;
						}
					}
					if (!current)
					{
						temp = path + "." + Guid.NewGuid().ToString("N") + ".new";
						using (FileStream output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
						{
							output.Write(payload, 0, payload.Length);
							output.Flush(true);
						}
						if (!string.Equals(Sha256File(temp), embeddedHash, StringComparison.OrdinalIgnoreCase))
						{
							throw new IOException("tf.exe 临时文件 SHA-256 校验失败");
						}
						if (File.Exists(path))
						{
							// 同目录原子替换；旧 tf.exe 被其他实例占用时保留旧文件并明确失败。
							File.Replace(temp, path, null);
						}
						else
						{
							File.Move(temp, path);
						}
						temp = null;
					}
					CachedPath = path;
					return path;
				}
				catch
				{
					return null;
				}
				finally
				{
					if (temp != null)
					{
						try { if (File.Exists(temp)) File.Delete(temp); } catch { }
					}
				}
			}
		}

		private static string Sha256(byte[] data)
		{
			using (SHA256 sha = SHA256.Create())
			{
				byte[] hash = sha.ComputeHash(data);
				StringBuilder text = new StringBuilder(hash.Length * 2);
				for (int i = 0; i < hash.Length; i++) text.Append(hash[i].ToString("x2"));
				return text.ToString();
			}
		}

		private static string Sha256File(string path)
		{
			using (SHA256 sha = SHA256.Create())
			using (FileStream input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
			{
				byte[] hash = sha.ComputeHash(input);
				StringBuilder text = new StringBuilder(hash.Length * 2);
				for (int i = 0; i < hash.Length; i++) text.Append(hash[i].ToString("x2"));
				return text.ToString();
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
					return (offset == data.Length) ? data : null;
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
				if (EnsureExe() == null) return false;
				RunResult version = Run(new string[] { "--version" }, null, null, 20);
				return version.ExitCode == 0 && version.Output != null &&
					version.Output.IndexOf("tf " + TfVersion, StringComparison.Ordinal) >= 0;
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
			return Run(args, stdinPayload, workDir, timeoutSec, CancellationToken.None);
		}

		public static RunResult Run(string[] args, string stdinPayload, string workDir, int timeoutSec, CancellationToken cancellationToken)
		{
			RunResult result = new RunResult();
			if (cancellationToken.IsCancellationRequested)
			{
				result.ExitCode = -1;
				result.Cancelled = true;
				result.Output = "tf 操作执行前已取消。";
				return result;
			}
			Stopwatch watch = Stopwatch.StartNew();
			string exe = EnsureExe();
			if (exe == null)
			{
				watch.Stop();
				result.ExitCode = -1;
				result.Output = "tf.exe 不可用：内嵌资源释放失败或文件被占用；请重新构建并嵌入 tf " + TfVersion;
				result.ElapsedMs = watch.ElapsedMilliseconds;
				return result;
			}
			result.Command = "tf " + string.Join(" ", args ?? new string[0]);
			Process process = null;
			CaptureBuffer stdout = new CaptureBuffer(MaxCapturedOutputBytes);
			CaptureBuffer stderr = new CaptureBuffer(MaxCapturedOutputBytes);
			Task stdoutCopy = null;
			Task stderrCopy = null;
			Task stdinWrite = null;
			Exception stdinError = null;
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
				startInfo.StandardOutputEncoding = new UTF8Encoding(false);
				startInfo.StandardErrorEncoding = new UTF8Encoding(false);
				process = new Process();
				process.StartInfo = startInfo;
				process.Start();

				// 先并行排空 stdout/stderr，再发送 stdin，避免子进程输出管道写满后与父进程互等。
				stdoutCopy = Task.Factory.StartNew(delegate { CopyToCapture(process.StandardOutput.BaseStream, stdout); });
				stderrCopy = Task.Factory.StartNew(delegate { CopyToCapture(process.StandardError.BaseStream, stderr); });
				if (stdinPayload != null)
				{
					stdinWrite = Task.Factory.StartNew(delegate
					{
						try
						{
							using (StreamWriter writer = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false), 81920))
							{
								writer.Write(stdinPayload);
								writer.Flush();
							}
						}
						catch (Exception ex)
						{
							stdinError = ex;
							try { process.StandardInput.Close(); } catch { }
						}
					});
				}

				int boundedTimeout = Math.Max(5, Math.Min(3600, timeoutSec));
				Stopwatch execution = Stopwatch.StartNew();
				bool exited = false;
				while (execution.ElapsedMilliseconds < boundedTimeout * 1000L)
				{
					if (process.WaitForExit(0))
					{
						exited = true;
						break;
					}
					if (cancellationToken.IsCancellationRequested)
					{
						result.Cancelled = true;
						break;
					}
					int remaining = boundedTimeout * 1000 - (int)execution.ElapsedMilliseconds;
					if (process.WaitForExit(Math.Max(1, Math.Min(100, remaining))))
					{
						exited = true;
						break;
					}
				}
				if (!exited && process.WaitForExit(0)) exited = true;
				if (!exited)
				{
					if (!result.Cancelled) result.TimedOut = true;
					try { if (!process.HasExited) process.Kill(); } catch { }
					try { process.WaitForExit(5000); } catch { }
				}
				WaitCopy(stdinWrite, 10000);
				WaitCopy(stdoutCopy, 10000);
				WaitCopy(stderrCopy, 10000);

				string outText = stdout.GetText();
				string errText = stderr.GetText();
				try { result.ExitCode = (result.Cancelled || result.TimedOut) ? -1 : process.ExitCode; }
				catch { result.ExitCode = -1; }
				StringBuilder output = new StringBuilder();
				if (!string.IsNullOrEmpty(outText)) output.Append(outText.TrimEnd());
				if (!string.IsNullOrEmpty(errText))
				{
					if (output.Length > 0) output.AppendLine();
					output.Append("【stderr】").AppendLine().Append(errText.TrimEnd());
				}
				if (stdout.Truncated || stderr.Truncated)
				{
					output.AppendLine().Append("（进程输出超过 ").Append(MaxCapturedOutputBytes / 1024).Append(" KiB，已截断捕获；子进程仍已完整排空输出。）");
				}
				if (result.Cancelled)
				{
					if (output.Length > 0) output.AppendLine();
					output.Append("（用户已取消 tf 操作。）");
				}
				else if (result.TimedOut)
				{
					if (output.Length > 0) output.AppendLine();
					output.Append("（tf 操作超时。）");
				}
				if (stdinError != null)
				{
					if (output.Length > 0) output.AppendLine();
					output.Append("stdin 写入失败：").Append(stdinError.Message);
					if (result.ExitCode == 0) result.ExitCode = -1;
				}
				if (output.Length == 0) output.Append("（无输出）");
				result.Output = Truncate(output.ToString());
			}
			catch (Exception ex)
			{
				if (process != null)
				{
					try
					{
						if (!process.HasExited)
						{
							process.Kill();
							process.WaitForExit(3000);
						}
					}
					catch { /* 异常清理不能覆盖原始执行错误。 */ }
				}
				result.ExitCode = -1;
				result.Output = "tf 执行器异常: " + ex.Message;
			}
			finally
			{
				watch.Stop();
				result.ElapsedMs = watch.ElapsedMilliseconds;
				if (process != null)
				{
					try { process.Dispose(); } catch { }
				}
				stdout.Dispose();
				stderr.Dispose();
			}
			return result;
		}

		/// <summary>
		/// 把一段文本写入文件。append 直接写目标；overwrite 先在同目录完整写临时文件，成功后原子替换。
		/// 因此新内容生成失败或提交失败时，原目标文件保持不变。
		/// </summary>
		public static RunResult WriteFile(string path, string content, string mode, string workDir, int timeoutSec)
		{
			return WriteFile(path, content, mode, workDir, timeoutSec, CancellationToken.None);
		}

		public static RunResult WriteFile(string path, string content, string mode, string workDir, int timeoutSec, CancellationToken cancellationToken)
		{
			if (cancellationToken.IsCancellationRequested) return Cancelled("tf_write 执行前已取消。");
			if (string.IsNullOrWhiteSpace(path)) return Failure("缺少目标路径");
			string normalizedMode = string.IsNullOrWhiteSpace(mode) ? "append" : mode.Trim().ToLowerInvariant();
			if (normalizedMode != "append" && normalizedMode != "overwrite")
				return Failure("tf_write mode 仅支持 append 或 overwrite，收到：" + mode);

			string full;
			try
			{
				string basis = (string.IsNullOrEmpty(workDir) || !Directory.Exists(workDir)) ? Environment.CurrentDirectory : workDir;
				full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(basis, path));
			}
			catch (Exception ex)
			{
				return Failure("目标路径无效：" + ex.Message);
			}

			if (normalizedMode == "append")
			{
				return Run(new string[] { "append", "-f", full, "--parents" }, content ?? "", workDir, timeoutSec, cancellationToken);
			}

			string parent = Path.GetDirectoryName(full);
			string tempPrefix = TempPrefixForTarget(full);
			string temp = Path.Combine(parent, tempPrefix + Guid.NewGuid().ToString("N") + ".tmp");
			string lockPath = Path.Combine(parent, "." + Path.GetFileName(full) + ".tf.lock");
			SafeFileHandle targetLock = null;
			try
			{
				// 先确保父目录存在，再取得与 tf 原生命令兼容的目标锁，并在锁内探测格式、写临时文件和提交。
				Directory.CreateDirectory(parent);
				targetLock = AcquireTargetLock(lockPath, 5000, cancellationToken);
				cancellationToken.ThrowIfCancellationRequested();
				CleanupStaleOverwriteTemps(parent, tempPrefix);
				TextFileFormat format = ProbeTextFileFormat(full);
				string[] stageArgs = new string[] { "append", "-f", temp, "--parents", "--eol", format.Eol };
				if (format.HasUtf8Bom) stageArgs = new string[] { "append", "-f", temp, "--parents", "--eol", format.Eol, "--bom", "add" };
				RunResult staged = Run(stageArgs, content ?? "", workDir, timeoutSec, cancellationToken);
				if (staged.ExitCode != 0 || staged.TimedOut || staged.Cancelled)
				{
					try { if (File.Exists(temp)) File.Delete(temp); } catch { }
					return staged;
				}
				if (!File.Exists(temp))
				{
					return Failure("tf 已返回成功，但临时文件不存在；目标文件未修改。");
				}
				cancellationToken.ThrowIfCancellationRequested();
				AtomicReplace(temp, full);
				staged.Command = "tf_write overwrite " + full;
				staged.Output = staged.Output.Replace(temp, full);
				if (staged.Output.StartsWith("OK append ", StringComparison.Ordinal))
					staged.Output = "OK overwrite " + staged.Output.Substring("OK append ".Length);
				return staged;
			}
			catch (OperationCanceledException)
			{
				return Cancelled("tf_write 覆盖操作已取消；临时文件已清理，原目标文件未提交修改。");
			}
			catch (Exception ex)
			{
				return Failure("覆盖提交失败，原目标文件未主动删除；如提交失败，原文件保持不变。原因：" + ex.Message);
			}
			finally
			{
				try { if (File.Exists(temp)) File.Delete(temp); } catch { }
				if (targetLock != null)
				{
					targetLock.Dispose();
					// 与 tf FileLock::~FileLock 一样：若另一个等待者已抢先打开，删除会自然失败。
					try { DeleteFileNative(ToLongPath(lockPath)); } catch { }
				}
			}
		}

		private sealed class TextFileFormat
		{
			public bool HasUtf8Bom;
			public string Eol = "crlf";
		}

		private static string TempPrefixForTarget(string fullPath)
		{
			byte[] pathBytes = Encoding.Unicode.GetBytes(fullPath.ToUpperInvariant());
			string hash = Sha256(pathBytes);
			return ".eagentx-tf-" + hash.Substring(0, 16) + "-";
		}

		private static void CleanupStaleOverwriteTemps(string parent, string prefix)
		{
			try
			{
				string[] files = Directory.GetFiles(parent, prefix + "*.tmp", SearchOption.TopDirectoryOnly);
				DateTime cutoff = DateTime.UtcNow.AddHours(-24);
				for (int i = 0; i < files.Length; i++)
				{
					try
					{
						string name = Path.GetFileName(files[i]);
						string token = name.Substring(prefix.Length, name.Length - prefix.Length - 4);
						Guid ignored;
						if (Guid.TryParseExact(token, "N", out ignored) && File.GetLastWriteTimeUtc(files[i]) < cutoff)
							File.Delete(files[i]);
					}
					catch { /* 临时文件正在使用或无删除权限时保留，不能影响本次写入。 */ }
				}
			}
			catch { /* 枚举清理失败不影响正常的覆盖写入。 */ }
		}

		private static TextFileFormat ProbeTextFileFormat(string path)
		{
			TextFileFormat format = new TextFileFormat();
			if (!File.Exists(path)) return format;
			using (FileStream input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			{
				byte[] buffer = new byte[65536];
				int total = 0;
				while (total < buffer.Length)
				{
					int read = input.Read(buffer, total, buffer.Length - total);
					if (read <= 0) break;
					total += read;
				}
				int start = 0;
				if (total >= 4 && ((buffer[0] == 0xFF && buffer[1] == 0xFE && buffer[2] == 0x00 && buffer[3] == 0x00) ||
					(buffer[0] == 0x00 && buffer[1] == 0x00 && buffer[2] == 0xFE && buffer[3] == 0xFF)))
				{
					throw new InvalidDataException("tf_write 当前只支持 UTF-8 文本；检测到 UTF-32 BOM，请先显式转换编码。");
				}
				if (total >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF)))
				{
					throw new InvalidDataException("tf_write 当前只支持 UTF-8 文本；检测到 UTF-16 BOM，请先显式转换编码。");
				}
				if (total >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
				{
					format.HasUtf8Bom = true;
					start = 3;
				}
				// tf 的行语义以 LF 为分隔符；独立 CR 属于正文，不作为换行类型。
				for (int i = start; i < total; i++)
				{
					if (buffer[i] == 0x0A)
					{
						format.Eol = (i > start && buffer[i - 1] == 0x0D) ? "crlf" : "lf";
						break;
					}
				}
			}
			return format;
		}

		private static void AtomicReplace(string temp, string target)
		{
			string tempNative = ToLongPath(temp);
			string targetNative = ToLongPath(target);
			if (File.Exists(target))
			{
				if (ReplaceFileNative(targetNative, tempNative, null, ReplaceFileIgnoreMergeErrors, IntPtr.Zero, IntPtr.Zero)) return;
				int replaceError = Marshal.GetLastWin32Error();
				if (MoveFileExNative(tempNative, targetNative, MoveFileReplaceExisting | MoveFileWriteThrough)) return;
				int moveError = Marshal.GetLastWin32Error();
				throw new IOException("原子替换失败：ReplaceFileW=" + replaceError + ", MoveFileExW=" + moveError);
			}
			if (!MoveFileExNative(tempNative, targetNative, MoveFileWriteThrough))
				throw new IOException("安装新文件失败：MoveFileExW=" + Marshal.GetLastWin32Error());
		}

		private static SafeFileHandle AcquireTargetLock(string lockPath, int timeoutMs, CancellationToken cancellationToken)
		{
			string nativePath = ToLongPath(lockPath);
			Stopwatch wait = Stopwatch.StartNew();
			for (;;)
			{
				cancellationToken.ThrowIfCancellationRequested();
				SafeFileHandle handle = CreateFileNative(nativePath, GenericReadWrite, 0, IntPtr.Zero,
					OpenAlways, FileAttributeHidden | FileAttributeNormal, IntPtr.Zero);
				if (handle != null && !handle.IsInvalid) return handle;
				int error = Marshal.GetLastWin32Error();
				if (handle != null) handle.Dispose();
				if ((error == ErrorSharingViolation || error == ErrorAccessDenied) && wait.ElapsedMilliseconds < timeoutMs)
				{
					cancellationToken.WaitHandle.WaitOne(50);
					continue;
				}
				throw new IOException("无法取得 tf 目标锁：" + lockPath + "（Win32 error " + error + "）");
			}
		}

		private static string ToLongPath(string path)
		{
			string value = path.Replace('/', '\\');
			if (value.StartsWith("\\\\?\\", StringComparison.Ordinal)) return value;
			if (value.StartsWith("\\\\", StringComparison.Ordinal)) return "\\\\?\\UNC\\" + value.Substring(2);
			return "\\\\?\\" + value;
		}

		private static RunResult Failure(string message)
		{
			RunResult result = new RunResult();
			result.ExitCode = -1;
			result.Output = message;
			return result;
		}

		private static RunResult Cancelled(string message)
		{
			RunResult result = new RunResult();
			result.ExitCode = -1;
			result.Cancelled = true;
			result.Output = message;
			return result;
		}

		private sealed class CaptureBuffer : IDisposable
		{
			private readonly byte[] Head;
			private readonly byte[] Tail;
			private int HeadCount;
			private int TailCount;
			private int TailPosition;
			private long TotalBytes;
			public bool Truncated { get { return TotalBytes > Head.Length + Tail.Length; } }

			public CaptureBuffer(int limit)
			{
				int headLength = Math.Max(1, limit / 2);
				Head = new byte[headLength];
				Tail = new byte[Math.Max(1, limit - headLength)];
			}

			public void Capture(Stream input)
			{
				byte[] chunk = new byte[8192];
				int read;
				while ((read = input.Read(chunk, 0, chunk.Length)) > 0)
				{
					int offset = 0;
					int headAvailable = Head.Length - HeadCount;
					int headCopy = Math.Min(read, headAvailable);
					if (headCopy > 0)
					{
						Buffer.BlockCopy(chunk, 0, Head, HeadCount, headCopy);
						HeadCount += headCopy;
						offset += headCopy;
					}
					for (int i = offset; i < read; i++)
					{
						Tail[TailPosition] = chunk[i];
						TailPosition = (TailPosition + 1) % Tail.Length;
						if (TailCount < Tail.Length) TailCount++;
					}
					if (long.MaxValue - TotalBytes < read) TotalBytes = long.MaxValue;
					else TotalBytes += read;
				}
			}

			public string GetText()
			{
				if (!Truncated)
				{
					byte[] all = new byte[HeadCount + TailCount];
					if (HeadCount > 0) Buffer.BlockCopy(Head, 0, all, 0, HeadCount);
					CopyTail(all, HeadCount, 0, TailCount);
					return new UTF8Encoding(false).GetString(all);
				}

				int headLength = TrimIncompleteUtf8End(Head, HeadCount);
				int tailStart = TailCount == Tail.Length ? TailPosition : 0;
				int skip = 0;
				while (skip < Math.Min(4, TailCount) && (Tail[(tailStart + skip) % Tail.Length] & 0xC0) == 0x80) skip++;
				byte[] tail = new byte[TailCount - skip];
				CopyTail(tail, 0, skip, tail.Length);
				string headText = new UTF8Encoding(false).GetString(Head, 0, headLength);
				string tailText = new UTF8Encoding(false).GetString(tail);
				return headText + "\r\n...（中间输出已省略；单路捕获上限 " + (Head.Length + Tail.Length) + " 字节，实际至少 " + TotalBytes + " 字节）...\r\n" + tailText;
			}

			private void CopyTail(byte[] destination, int destinationOffset, int skip, int count)
			{
				int start = TailCount == Tail.Length ? TailPosition : 0;
				for (int i = 0; i < count; i++)
					destination[destinationOffset + i] = Tail[(start + skip + i) % Tail.Length];
			}

			private static int TrimIncompleteUtf8End(byte[] bytes, int length)
			{
				int start = Math.Max(0, length - 4);
				int lead = length - 1;
				while (lead >= start && (bytes[lead] & 0xC0) == 0x80) lead--;
				if (lead < start) return length;
				int first = bytes[lead] & 0xFF;
				int needed = (first & 0x80) == 0 ? 1 : ((first & 0xE0) == 0xC0 ? 2 : ((first & 0xF0) == 0xE0 ? 3 : ((first & 0xF8) == 0xF0 ? 4 : 1)));
				return (length - lead < needed) ? lead : length;
			}

			public void Dispose() { }
		}

		private static void CopyToCapture(Stream input, CaptureBuffer capture)
		{
			capture.Capture(input);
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
			if (value == null) return "\"\"";
			if (value.Length > 0 && value.IndexOfAny(new char[] { ' ', '\t', '\n', '\v', '\"' }) < 0) return value;
			StringBuilder quoted = new StringBuilder();
			quoted.Append('\"');
			int slashes = 0;
			for (int i = 0; i < value.Length; i++)
			{
				char ch = value[i];
				if (ch == '\\') { slashes++; continue; }
				if (ch == '\"')
				{
					quoted.Append('\\', slashes * 2 + 1).Append('\"');
					slashes = 0;
					continue;
				}
				if (slashes > 0) { quoted.Append('\\', slashes); slashes = 0; }
				quoted.Append(ch);
			}
			if (slashes > 0) quoted.Append('\\', slashes * 2);
			quoted.Append('\"');
			return quoted.ToString();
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
