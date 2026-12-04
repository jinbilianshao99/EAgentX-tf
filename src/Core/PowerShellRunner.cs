using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EAgentX.Core
{
	/// <summary>
	/// PowerShell 执行器：脚本分文件、stdout/stderr 并行排空、输出有界捕获、支持取消与超时杀进程树。
	/// </summary>
	public class PowerShellRunner
	{
		private const int MaxOutputChars = 12000;
		private const int MaxCaptureBytesPerStream = 128 * 1024;

		public string WorkDir { get; set; }
		public int TimeoutMs { get; set; }

		public static string PowerShellPath
		{
			get
			{
				string systemPowerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell\\v1.0\\powershell.exe");
				return File.Exists(systemPowerShell) ? systemPowerShell : "powershell.exe";
			}
		}

		public PowerShellRunner(string workDir, int timeoutSec)
		{
			WorkDir = workDir;
			TimeoutMs = Math.Max(5, Math.Min(3600, timeoutSec)) * 1000;
		}

		public RunResult Run(string command)
		{
			return Run(command, CancellationToken.None);
		}

		public RunResult Run(string command, CancellationToken cancellationToken)
		{
			RunResult result = new RunResult();
			result.Command = command;
			Stopwatch watch = Stopwatch.StartNew();
			if (string.IsNullOrWhiteSpace(command))
			{
				result.ExitCode = 0;
				result.Output = "（空命令）";
				result.ElapsedMs = watch.ElapsedMilliseconds;
				return result;
			}
			if (cancellationToken.IsCancellationRequested)
			{
				result.Cancelled = true;
				result.ExitCode = -1;
				result.Output = "命令执行前已取消。";
				result.ElapsedMs = watch.ElapsedMilliseconds;
				return result;
			}

			string token = Guid.NewGuid().ToString("N");
			string commandScript = Path.Combine(Path.GetTempPath(), "eagentx-cmd-" + token + ".ps1");
			string runnerScript = Path.Combine(Path.GetTempPath(), "eagentx-run-" + token + ".ps1");
			try
			{
				File.WriteAllText(commandScript, command, new UTF8Encoding(true));
				File.WriteAllText(runnerScript, BuildRunnerScript(commandScript), new UTF8Encoding(true));
			}
			catch (Exception ex)
			{
				result.ExitCode = -1;
				result.Output = "写入临时脚本失败: " + ex.Message;
				result.ElapsedMs = watch.ElapsedMilliseconds;
				DeleteQuietly(commandScript);
				DeleteQuietly(runnerScript);
				return result;
			}

			Process process = null;
			CaptureBuffer stdout = new CaptureBuffer(MaxCaptureBytesPerStream);
			CaptureBuffer stderr = new CaptureBuffer(MaxCaptureBytesPerStream);
			Task stdoutCopy = null;
			Task stderrCopy = null;
			try
			{
				ProcessStartInfo startInfo = new ProcessStartInfo();
				startInfo.FileName = PowerShellPath;
				startInfo.Arguments = "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + runnerScript + "\"";
				startInfo.WorkingDirectory = Directory.Exists(WorkDir) ? WorkDir : Environment.CurrentDirectory;
				startInfo.UseShellExecute = false;
				startInfo.CreateNoWindow = true;
				startInfo.RedirectStandardOutput = true;
				startInfo.RedirectStandardError = true;
				process = new Process();
				process.StartInfo = startInfo;
				process.Start();

				// 两路管道在等待进程退出前开始持续读取，避免任一路写满造成死锁。
				stdoutCopy = Task.Factory.StartNew(delegate { stdout.Capture(process.StandardOutput.BaseStream); }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
				stderrCopy = Task.Factory.StartNew(delegate { stderr.Capture(process.StandardError.BaseStream); }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

				Stopwatch execution = Stopwatch.StartNew();
				bool exited = false;
				while (execution.ElapsedMilliseconds < TimeoutMs)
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
					int remaining = TimeoutMs - (int)execution.ElapsedMilliseconds;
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
					KillProcessTree(process);
				}

				WaitCopy(stdoutCopy, 5000);
				WaitCopy(stderrCopy, 5000);
				string outText = stdout.GetText();
				string errText = stderr.GetText();
				try { result.ExitCode = (result.Cancelled || result.TimedOut) ? -1 : process.ExitCode; }
				catch { result.ExitCode = -1; }

				StringBuilder output = new StringBuilder();
				if (stdout.Truncated || stderr.Truncated)
					output.Append("【进程输出超出捕获上限；已保留首尾片段并持续排空管道】").AppendLine();
				if (!string.IsNullOrEmpty(outText)) output.Append(outText.TrimEnd());
				if (!string.IsNullOrEmpty(errText))
				{
					if (output.Length > 0) output.AppendLine();
					output.Append("【stderr】").AppendLine().Append(errText.TrimEnd());
				}
				if (result.Cancelled)
				{
					if (output.Length > 0) output.AppendLine();
					output.Append("（用户已取消命令，进程树已终止。）");
				}
				else if (result.TimedOut)
				{
					if (output.Length > 0) output.AppendLine();
					output.Append("（命令执行超时，进程树已终止。）");
				}
				if (output.Length == 0) output.Append("（无输出）");
				result.Output = Truncate(output.ToString());
			}
			catch (Exception ex)
			{
				if (process != null) KillProcessTree(process);
				result.ExitCode = -1;
				result.Output = "执行器异常: " + ex.Message;
			}
			finally
			{
				watch.Stop();
				result.ElapsedMs = watch.ElapsedMilliseconds;
				if (process != null) { try { process.Dispose(); } catch { } }
				stdout.Dispose();
				stderr.Dispose();
				DeleteQuietly(commandScript);
				DeleteQuietly(runnerScript);
			}
			return result;
		}

		private static string BuildRunnerScript(string commandPath)
		{
			string quotedPath = "'" + commandPath.Replace("'", "''") + "'";
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("$ErrorActionPreference = 'Continue'");
			sb.AppendLine("try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}");
			sb.AppendLine("try { $OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}");
			sb.AppendLine("$__eagentx_ok = $true");
			sb.AppendLine("try { & " + quotedPath + " } catch { Write-Error $_; $__eagentx_ok = $false }");
			sb.AppendLine("if (-not $__eagentx_ok) { exit 1 }");
			sb.AppendLine("if ($null -ne $LASTEXITCODE) { exit $LASTEXITCODE }");
			return sb.ToString();
		}

		private static void KillProcessTree(Process process)
		{
			if (process == null) return;
			// 先用 taskkill /T 保留父 PID 关系并终止整棵树，再用 Process.Kill 兜底。
			try
			{
				if (!process.HasExited && process.Id > 0)
				{
					ProcessStartInfo info = new ProcessStartInfo();
					info.FileName = "taskkill.exe";
					info.Arguments = "/T /F /PID " + process.Id;
					info.UseShellExecute = false;
					info.CreateNoWindow = true;
					info.RedirectStandardOutput = true;
					info.RedirectStandardError = true;
					using (Process killer = Process.Start(info))
					{
						if (killer != null)
						{
							// 即使 taskkill 只输出少量诊断，也必须排空重定向管道，避免它自身阻塞。
							Task output = killer.StandardOutput.ReadToEndAsync();
							Task error = killer.StandardError.ReadToEndAsync();
							if (!killer.WaitForExit(2500))
							{
								try { killer.Kill(); } catch { }
								try { killer.WaitForExit(1000); } catch { }
							}
							try { Task.WaitAll(new Task[] { output, error }, 1000); } catch { }
						}
					}
				}
			}
			catch { }
			try { if (!process.HasExited) process.Kill(); } catch { }
			try { process.WaitForExit(3000); } catch { }
		}

		private static void WaitCopy(Task task, int waitMs)
		{
			if (task == null) return;
			try { task.Wait(waitMs); } catch { }
		}

		private static void DeleteQuietly(string path)
		{
			try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
		}

		private static string Decode(byte[] data)
		{
			if (data == null || data.Length == 0) return "";
			int offset = data.Length >= 3 && data[0] == 239 && data[1] == 187 && data[2] == 191 ? 3 : 0;
			try { return new UTF8Encoding(false, true).GetString(data, offset, data.Length - offset); }
			catch { return Encoding.Default.GetString(data, offset, data.Length - offset); }
		}

		private static string Truncate(string text)
		{
			if (text == null || text.Length <= MaxOutputChars) return text ?? "";
			const int head = 8000;
			const int tail = 3000;
			return text.Substring(0, head) + "\r\n...（输出过长，已省略中间内容）...\r\n" + text.Substring(text.Length - tail);
		}

		private sealed class CaptureBuffer : IDisposable
		{
			private readonly byte[] Head;
			private readonly byte[] Tail;
			private readonly object Gate = new object();
			private int HeadCount;
			private int TailCount;
			private int TailPosition;
			private long TotalBytes;
			public bool Truncated { get { lock (Gate) { return TotalBytes > Head.Length + Tail.Length; } } }

			public CaptureBuffer(int limit)
			{
				Head = new byte[Math.Max(1, limit / 2)];
				Tail = new byte[Math.Max(1, limit - Head.Length)];
			}

			public void Capture(Stream input)
			{
				byte[] chunk = new byte[8192];
				int read;
				while ((read = input.Read(chunk, 0, chunk.Length)) > 0)
				{
					lock (Gate)
					{
						int offset = 0;
						int copy = Math.Min(read, Head.Length - HeadCount);
						if (copy > 0) { Buffer.BlockCopy(chunk, 0, Head, HeadCount, copy); HeadCount += copy; offset += copy; }
						for (int i = offset; i < read; i++)
						{
							Tail[TailPosition] = chunk[i];
							TailPosition = (TailPosition + 1) % Tail.Length;
							if (TailCount < Tail.Length) TailCount++;
						}
						TotalBytes = long.MaxValue - TotalBytes < read ? long.MaxValue : TotalBytes + read;
					}
				}
			}

			public string GetText()
			{
				lock (Gate)
				{
					if (!Truncated)
					{
						byte[] all = new byte[HeadCount + TailCount];
						if (HeadCount > 0) Buffer.BlockCopy(Head, 0, all, 0, HeadCount);
						CopyTail(all, HeadCount, 0, TailCount);
						return Decode(all);
					}
					int headLength = TrimIncompleteUtf8End(Head, HeadCount);
					int tailStart = TailCount == Tail.Length ? TailPosition : 0;
					int skip = 0;
					while (skip < Math.Min(4, TailCount) && (Tail[(tailStart + skip) % Tail.Length] & 0xC0) == 0x80) skip++;
					byte[] tail = new byte[TailCount - skip];
					CopyTail(tail, 0, skip, tail.Length);
					return Decode(HeadSlice(headLength)) + "\r\n...（中间输出已省略；捕获 " + TotalBytes + " 字节）...\r\n" + Decode(tail);
				}
			}

			private byte[] HeadSlice(int length)
			{
				byte[] value = new byte[length];
				if (length > 0) Buffer.BlockCopy(Head, 0, value, 0, length);
				return value;
			}

			private void CopyTail(byte[] destination, int destinationOffset, int skip, int count)
			{
				int start = TailCount == Tail.Length ? TailPosition : 0;
				for (int i = 0; i < count; i++) destination[destinationOffset + i] = Tail[(start + skip + i) % Tail.Length];
			}

			private static int TrimIncompleteUtf8End(byte[] bytes, int length)
			{
				int start = Math.Max(0, length - 4);
				int lead = length - 1;
				while (lead >= start && (bytes[lead] & 0xC0) == 0x80) lead--;
				if (lead < start) return length;
				int first = bytes[lead] & 0xFF;
				int needed = (first & 0x80) == 0 ? 1 : ((first & 0xE0) == 0xC0 ? 2 : ((first & 0xF0) == 0xE0 ? 3 : ((first & 0xF8) == 0xF0 ? 4 : 1)));
				return length - lead < needed ? lead : length;
			}

			public void Dispose() { }
		}
	}
}
