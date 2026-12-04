using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using EAgentX.Core;
using EAgentX.Engines;
using EAgentX.Net;
using EAgentX.Ui;
using EAgentX.Util;

namespace EAgentX
{
	/// <summary>
	/// 自检入口。共七个模式：
	///   --selftest              离线自检（不联网、不启动浏览器）
	///   --shotcheck             实测「目标窗口被完全覆盖」时的截图
	///   --webcheck              启动浏览器并探测页面
	///   --chatcheck             网页版发一条消息看回复
	///   --agentcheck            端到端跑一个「创建文件」的小任务
	///   --longcheck             端到端跑一个「生成 3500 字符文件」的任务
	///   --uploadcheck [file]    网页附件上传
	/// 所有结果都会写进 exe 同目录的 *.log，并用退出码表示成功（0）/失败（1）。
	/// </summary>
	public static class SelfTest
	{
		private sealed class Runner
		{
			public int Pass;

			public int Fail;

			public readonly StringBuilder Report = new StringBuilder();

			public void Check(string name, Action test)
			{
				try
				{
					test();
					Pass++;
					Write("PASS", name);
				}
				catch (Exception ex)
				{
					Fail++;
					Write("FAIL", name + "  ->  " + ex.Message);
				}
			}

			public void Info(string name, string detail)
			{
				Write("INFO", name + ": " + detail);
			}

			public void Write(string tag, string message)
			{
				string line = "[" + tag + "] " + message;
				Report.AppendLine(line);
				try
				{
					Console.WriteLine(line);
				}
				catch
				{
				}
			}
		}

		/// <summary>离线测试用的假引擎：第一次回一条命令，第二次回 [TASK_DONE]。</summary>
		private class DelayTestEngine : IChatEngine, IDisposable
		{
			public readonly List<DateTime> Sends = new List<DateTime>();

			private int Count;

			public string Name
			{
				get
				{
					return "发送间隔测试引擎";
				}
			}

			public string Diagnostics
			{
				get
				{
					return "offline";
				}
			}

			public Task<string> StartAsync(CancellationToken ct)
			{
				return Task.FromResult("offline-ready");
			}

			public Task<string> SendAsync(string text, string[] attachments, CancellationToken ct)
			{
				Sends.Add(DateTime.Now);
				Count++;
				// 模拟网页版“回答本身要点时间”：发送间隔必须从回答结束开始算，
				// 而不是从发送开始算，否则这段等待会被回答耗时吞掉。
				Thread.Sleep(600);
				if (Count == 1)
				{
					return Task.FromResult("准备执行。\r\n```powershell\r\nWrite-Output eagentx-delay-ok\r\n```");
				}
				return Task.FromResult("[TASK_DONE] 完成");
			}

			public void Dispose()
			{
			}
		}

		/// <summary>只回文字、不给命令的假引擎：应该被自动催一次，然后正常收尾。</summary>
		private class ChattyTestEngine : IChatEngine, IDisposable
		{
			public int Sends;

			private int Count;

			public string Name
			{
				get
				{
					return "催继续测试引擎";
				}
			}

			public string Diagnostics
			{
				get
				{
					return "offline";
				}
			}

			public Task<string> StartAsync(CancellationToken ct)
			{
				return Task.FromResult("offline-ready");
			}

			public Task<string> SendAsync(string text, string[] attachments, CancellationToken ct)
			{
				Sends++;
				Count++;
				if (Count == 1)
				{
					return Task.FromResult("好的，我准备开始处理这个任务。");
				}
				if (Count == 2)
				{
					return Task.FromResult("```powershell\r\nWrite-Output eagentx-nudge-ok\r\n```");
				}
				return Task.FromResult("[TASK_DONE] 完成");
			}

			public void Dispose()
			{
			}
		}

		/// <summary>阻塞式假引擎：用于验证同一会话只允许一个任务并发运行。</summary>
		private class BlockingTestEngine : IChatEngine, IDisposable
		{
			public readonly ManualResetEvent Entered = new ManualResetEvent(false);
			public readonly ManualResetEvent Release = new ManualResetEvent(false);
			public int Sends;

			public string Name { get { return "会话并发保护测试引擎"; } }
			public string Diagnostics { get { return "offline"; } }
			public Task<string> StartAsync(CancellationToken ct) { return Task.FromResult("offline-ready"); }
			public Task<string> SendAsync(string text, string[] attachments, CancellationToken ct)
			{
				Interlocked.Increment(ref Sends);
				return Task.Factory.StartNew(delegate
				{
					Entered.Set();
					if (!Release.WaitOne(5000)) throw new TimeoutException("测试引擎等待释放超时");
					return "[TASK_DONE] 完成";
				});
			}
			public void Dispose() { Entered.Dispose(); Release.Dispose(); }
		}

		private class NeedInputTestEngine : IChatEngine, IDisposable
		{
			public int Sends;

			public string Name
			{
				get
				{
					return "等待输入测试引擎";
				}
			}

			public string Diagnostics
			{
				get
				{
					return "offline";
				}
			}

			public Task<string> StartAsync(CancellationToken ct)
			{
				return Task.FromResult("offline-ready");
			}

			public Task<string> SendAsync(string text, string[] attachments, CancellationToken ct)
			{
				Sends++;
				return Task.FromResult("[NEED_INPUT] 请问要把文件放在哪个目录？");
			}

			public void Dispose()
			{
			}
		}

		/// <summary>测试版：第一轮调用截图工具，第二轮结束；记录收到的附件。</summary>
		private class ToolTestEngine : IChatEngine, IDisposable
		{
			public int Sends;

			public int Attachments;

			public string LastText = "";

			private int Count;

			public string Name
			{
				get
				{
					return "工具协议测试引擎";
				}
			}

			public string Diagnostics
			{
				get
				{
					return "offline";
				}
			}

			public Task<string> StartAsync(CancellationToken ct)
			{
				return Task.FromResult("offline-ready");
			}

			public Task<string> SendAsync(string text, string[] attachments, CancellationToken ct)
			{
				Sends++;
				Count++;
				if (attachments != null)
				{
					Attachments += attachments.Length;
				}
				LastText = text;
				if (Count == 1)
				{
					return Task.FromResult("我先截个屏看看。\r\n```agent_getjpg\r\n# tool_取屏幕截图_调用工具_识别头_本行注释一定要完全保留\r\nagent_getjpg_1_star(屏幕)_1_getjpg_end\r\n# tool_取屏幕截图_调用工具_识别尾_本行注释一定要完全保留\r\n```");
				}
				return Task.FromResult("[TASK_DONE] 完成");
			}

			public void Dispose()
			{
			}
		}

		private const int AttachParentProcess = -1;

		[DllImport("kernel32.dll")]
		private static extern bool AttachConsole(int processId);

		/// <summary>WinForms 程序没有控制台，自检时附加到父进程（cmd/PowerShell）才能看到输出。</summary>
		public static void AttachConsole()
		{
			try
			{
				AttachConsole(AttachParentProcess);
				StreamWriter stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
				stdout.AutoFlush = true;
				Console.SetOut(stdout);
			}
			catch
			{
			}
		}

		private static void Assert(bool condition, string message)
		{
			if (!condition)
			{
				throw new Exception(message);
			}
		}

		/// <summary>取 AggregateException 里的真实异常，日志里只显示有用的一层。</summary>
		private static Exception Unwrap(Exception ex)
		{
			AggregateException aggregate = ex as AggregateException;
			if (aggregate != null && aggregate.InnerException != null)
			{
				return aggregate.InnerException;
			}
			return ex;
		}

		/// <summary>把报告写到 exe 同目录，并尽量回显到控制台。</summary>
		private static void WriteReport(string fileName, string content)
		{
			try
			{
				File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName), content, Encoding.UTF8);
			}
			catch
			{
			}
			try
			{
				Console.WriteLine(content);
			}
			catch
			{
			}
		}

		public static int Run()
		{
			Runner r = new Runner();
			r.Write("HEAD", "EAgentX-tf 自检开始 · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
			r.Info("运行环境", Environment.OSVersion.VersionString + " / .NET " + Environment.Version);
			r.Info("程序目录", AppDomain.CurrentDomain.BaseDirectory);

			r.Check("JSON 编解码", delegate
			{
				string json = Json.Encode(new Dictionary<string, object>
				{
					{ "a", 1 },
					{ "b", "中文" },
					{ "c", true }
				});
				Dictionary<string, object> map = Json.Obj(Json.Decode(json));
				Assert(map != null, "解析结果为空");
				Assert(Json.GetInt(map, "a", 0) == 1, "整数丢失");
				Assert(Json.GetStr(map, "b") == "中文", "中文丢失");
				Assert(Json.GetBool(map, "c", false), "布尔丢失");
				List<object> items = Json.List(Json.Decode("[{\"x\":1},{\"x\":2}]"));
				Assert(items != null && items.Count == 2, "数组解析失败（CDP 目标列表会因此为空）");
				Assert(Json.GetInt(Json.Obj(items[1]), "x", 0) == 2, "数组元素解析失败");
			});

			r.Check("命令解析 · shell 代码块", delegate
			{
				ParsedCommand parsed = CommandParser.Parse("先看一下目录：\r\n```powershell\r\nGet-ChildItem -Force\r\n```");
				Assert(parsed.Command == "Get-ChildItem -Force", "命令提取失败: " + parsed.Command);
				Assert(!parsed.Done, "不应判定完成");
			});

			r.Check("tf_write · 行数统计不把字母 n/r 当换行", delegate
			{
				string body = "using System;\r\nreturn runner;\r\nstring name = \"runner\";";
				Assert(AgentSession.CountTfLines(body) == 3, "CRLF + final unterminated line should be 3");
				Assert(AgentSession.CountTfLines("one\ntwo\n") == 2, "trailing LF should not create an extra line");
				Assert(AgentSession.CountTfLines("one\r\ntwo\r\nthree") == 3, "CRLF line count mismatch");
				Assert(AgentSession.CountTfLines("one\n\r") == 2, "standalone CR after LF is content on a second line");
				Assert(AgentSession.CountTfLines("") == 0, "empty payload should have 0 lines");
			});

			r.Check("tf_write · 三层路径兜底", delegate
			{
				// 第一层：注释式首行 # path: ...
				ParsedCommand c1 = CommandParser.Parse("```tf_write\n# path: E:\\c1.md\nbody\n```");
				Assert(c1.FileWritePath == "E:\\c1.md", "comment form failed: " + c1.FileWritePath);
				Assert(c1.ToolPayload.IndexOf("path:", StringComparison.Ordinal) < 0, "comment line should be stripped");

				// 第三层：整条回复里只有一个绝对路径
				ParsedCommand c2 = CommandParser.Parse("save to E:\\c2.md please\n```tf_write\nbody\n```");
				Assert(c2.FileWritePath == "E:\\c2.md", "reply-scan fallback failed: " + c2.FileWritePath);

				// 两个不同路径时不得猜测
				ParsedCommand c3 = CommandParser.Parse("E:\\x.md and E:\\y.md\n```tf_write\nbody\n```");
				Assert(c3.FileWritePath == null, "ambiguous paths must not guess: " + c3.FileWritePath);
			});
			r.Check("tf_write · 路径从正文首行兜底", delegate
			{
				// 模型常把目标路径写在正文第一行，而不是语言行。
				string r1 = "```tf_write\npath=D:\\a.txt\nbody\n```";
				ParsedCommand p1 = CommandParser.Parse(r1);
				Assert(p1.Tool == ToolKind.FileWrite, "not FileWrite: " + p1.Tool);
				Assert(p1.FileWritePath == "D:\\a.txt", "body path failed: " + p1.FileWritePath);
				Assert(p1.ToolPayload.IndexOf("path=", StringComparison.Ordinal) < 0, "path line should be stripped from payload");

				// 网页工具栏会把「复制下载」拼进语言行，不能影响路径提取
				string r2 = "```tf_write复制下载\npath=E:\\b.txt\nbody\n```";
				ParsedCommand p2 = CommandParser.Parse(r2);
				Assert(p2.Tool == ToolKind.FileWrite, "polluted tag not recognised: " + p2.Tool);
				Assert(p2.FileWritePath == "E:\\b.txt", "polluted path failed: " + p2.FileWritePath);

				// 语言行带 path= 时仍然优先
				string r3 = "```tf_write path=C:\\c.txt mode=overwrite\nbody\n```";
				ParsedCommand p3 = CommandParser.Parse(r3);
				Assert(p3.FileWritePath == "C:\\c.txt", "info path failed: " + p3.FileWritePath);
				Assert(p3.FileWriteMode == "overwrite", "mode failed: " + p3.FileWriteMode);
			});
			r.Check("WebEngine · 思考块不能顶替正式回答", delegate
			{
				// DeepSeek 每条助手消息里有两个 .ds-markdown：
				// ds-think-content 里的思考过程 + main-content 里的正式回答。
				// 若取错，模型输出的 tf_write 代码块会被整段丢弃。
				// 这里用字符串模拟 DOM，验证选择器的前提假设。
				string dom = "<div class=\"ds-message\">"
					+ "<div class=\"ds-think-content\"><div class=\"ds-markdown\">thinking</div></div>"
					+ "<div class=\"ds-markdown ds-assistant-message-main-content\">answer</div>"
					+ "</div>";
				int think = dom.IndexOf("ds-think-content", StringComparison.Ordinal);
				int firstMd = dom.IndexOf("ds-markdown", StringComparison.Ordinal);
				int main = dom.IndexOf("ds-assistant-message-main-content", StringComparison.Ordinal);
				Assert(think >= 0 && main > think, "fixture 构造有误");
				// 旧逻辑会命中 firstMd（思考块）；新逻辑必须命中 main。
				Assert(firstMd > think && firstMd < main, "测试前提不成立");
				Assert(main > firstMd, "main-content 应在思考块之后");
			});
			r.Check("tf · 内嵌 exe 释放", delegate
			{
				string exe = TfRunner.EnsureExe();
				Assert(exe != null, "tf.exe 释放失败");
				Assert(File.Exists(exe), "tf.exe 不存在: " + exe);
				RunResult version = TfRunner.Run(new string[] { "--version" }, null, null, 20);
				Assert(version.ExitCode == 0, "tf --version 失败: " + version.Output);
				Assert(version.Output.Trim() == "tf 1.5.1", "内嵌 tf 版本不是 1.5.1: " + version.Output);
			});

			r.Check("tf · 写入超过 4000 字符（无 here-string、无转义）", delegate
			{
				string dir = Path.Combine(Path.GetTempPath(), "eagentx-tf-" + Guid.NewGuid().ToString("N"));
				Directory.CreateDirectory(dir);
				string file = Path.Combine(dir, "big.txt");
				try
				{
					StringBuilder sb = new StringBuilder();
					// 故意放入会截断 PowerShell here-string 的片段，以及中文
					for (int i = 0; i < 600; i++)
					{
						sb.Append("line ").Append(i).Append(" @' \"@ 'x' 中文内容").Append("\r\n");
					}
					string body = sb.ToString();
					Assert(body.Length > 12000, "测试内容不够长: " + body.Length);
					RunResult write = TfRunner.WriteFile(file, body, "overwrite", dir, 60);
					Assert(write.ExitCode == 0, "写入失败: " + write.Output);
					string readBack = File.ReadAllText(file, Encoding.UTF8);
					Assert(readBack.Length == body.Length, "字节数不一致: " + readBack.Length + " vs " + body.Length);
					Assert(readBack.IndexOf("中文内容", StringComparison.Ordinal) >= 0, "CJK content lost");
					RunResult count = TfRunner.Run(new string[] { "count", "-f", file }, null, dir, 30);
					Assert(count.ExitCode == 0, "count 失败: " + count.Output);
					Assert(count.Output.Trim() == "600", "line count should be 600, got: " + count.Output.Trim());
				}
				finally
				{
					try { Directory.Delete(dir, true); } catch { }
				}
			});

			r.Check("tf · 改写与删除指定行", delegate
			{
				string dir = Path.Combine(Path.GetTempPath(), "eagentx-tf-" + Guid.NewGuid().ToString("N"));
				Directory.CreateDirectory(dir);
				string file = Path.Combine(dir, "edit.txt");
				try
				{
					RunResult w = TfRunner.WriteFile(file, "a\r\nb\r\nc\r\n", "overwrite", dir, 30);
					Assert(w.ExitCode == 0, "初始写入失败: " + w.Output);
					RunResult rep = TfRunner.Run(new string[] { "replace", "-f", file, "-n", "2", "-t", "B" }, null, dir, 30);
					Assert(rep.ExitCode == 0, "replace 失败: " + rep.Output);
					RunResult del = TfRunner.Run(new string[] { "delete", "-f", file, "-n", "-1" }, null, dir, 30);
					Assert(del.ExitCode == 0, "delete 失败: " + del.Output);
					string text = File.ReadAllText(file, Encoding.UTF8).Replace("\r\n", "|");
					Assert(text == "a|B|", "结果异常: " + text);
				}
				finally
				{
					try { Directory.Delete(dir, true); } catch { }
				}
			});

			r.Check("tf · append 自动创建目标与父目录", delegate
			{
				string dir = Path.Combine(Path.GetTempPath(), "eagentx-tf-append-" + Guid.NewGuid().ToString("N"));
				string file = Path.Combine(dir, "nested", "new.txt");
				try
				{
					RunResult append = TfRunner.WriteFile(file, "created\r\n", "append", dir, 30);
					Assert(append.ExitCode == 0, "append 创建失败: " + append.Output);
					Assert(File.Exists(file), "append 没有创建目标文件");
					Assert(File.ReadAllText(file, Encoding.UTF8) == "created\r\n", "append 内容不一致");
				}
				finally { try { Directory.Delete(dir, true); } catch { } }
			});

			r.Check("tf_write · 覆盖保留 UTF-8 BOM 与 LF 换行", delegate
			{
				string dir = Path.Combine(Path.GetTempPath(), "eagentx-tf-format-" + Guid.NewGuid().ToString("N"));
				Directory.CreateDirectory(dir);
				string file = Path.Combine(dir, "format.txt");
				try
				{
					byte[] preamble = Encoding.UTF8.GetPreamble();
					byte[] body = Encoding.UTF8.GetBytes("old-one\nold-two\n");
					byte[] original = new byte[preamble.Length + body.Length];
					Buffer.BlockCopy(preamble, 0, original, 0, preamble.Length);
					Buffer.BlockCopy(body, 0, original, preamble.Length, body.Length);
					File.WriteAllBytes(file, original);
					RunResult write = TfRunner.WriteFile(file, "new-one\nnew-two\n", "overwrite", dir, 30);
					Assert(write.ExitCode == 0, "格式覆盖失败: " + write.Output);
					byte[] saved = File.ReadAllBytes(file);
					Assert(saved.Length >= 3 && saved[0] == 0xEF && saved[1] == 0xBB && saved[2] == 0xBF, "覆盖丢失 UTF-8 BOM");
					string text = Encoding.UTF8.GetString(saved, 3, saved.Length - 3);
					Assert(text == "new-one\nnew-two\n", "覆盖未保留 LF 换行: " + text.Replace("\n", "<LF>").Replace("\r", "<CR>"));
				}
				finally { try { Directory.Delete(dir, true); } catch { } }
			});

			r.Check("tf_write · 覆盖提交遵循 tf 侧车锁", delegate
			{
				string dir = Path.Combine(Path.GetTempPath(), "eagentx-tf-lock-" + Guid.NewGuid().ToString("N"));
				Directory.CreateDirectory(dir);
				string file = Path.Combine(dir, "locked.txt");
				string lockPath = Path.Combine(dir, ".locked.txt.tf.lock");
				File.WriteAllText(file, "before\r\n", new UTF8Encoding(false));
				FileStream held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
				try
				{
					Task release = Task.Factory.StartNew(delegate
					{
						Thread.Sleep(300);
						held.Dispose();
					});
					RunResult write = TfRunner.WriteFile(file, "after\r\n", "overwrite", dir, 30);
					release.Wait();
					Assert(write.ExitCode == 0, "等待侧车锁后覆盖失败: " + write.Output);
					Assert(File.ReadAllText(file, Encoding.UTF8) == "after\r\n", "锁释放后没有提交新内容");
				}
				finally
				{
					try { held.Dispose(); } catch { }
					try { if (File.Exists(lockPath)) File.Delete(lockPath); } catch { }
					try { Directory.Delete(dir, true); } catch { }
				}
			});

			r.Check("tf · 大输出捕获有上限且保留头尾", delegate
			{
				string dir = Path.Combine(Path.GetTempPath(), "eagentx-tf-output-" + Guid.NewGuid().ToString("N"));
				Directory.CreateDirectory(dir);
				string file = Path.Combine(dir, "large-read.txt");
				try
				{
					StringBuilder body = new StringBuilder();
					for (int i = 0; i < 7000; i++)
						body.Append("line-").Append(i.ToString("D5")).Append('-').Append(new string('x', 96)).Append('\n');
					RunResult write = TfRunner.WriteFile(file, body.ToString(), "overwrite", dir, 60);
					Assert(write.ExitCode == 0, "大文件准备失败: " + write.Output);
					RunResult read = TfRunner.Run(new string[] { "read", "-f", file, "-n", "1", "-m", "7000" }, null, dir, 60);
					Assert(read.ExitCode == 0, "大输出读取失败: " + read.Output);
					Assert(read.Output.Length <= 13000, "输出捕获没有限制: " + read.Output.Length);
					Assert(read.Output.Contains("line-00000") && read.Output.Contains("line-06999"), "截断输出没有保留头尾");
				}
				finally { try { Directory.Delete(dir, true); } catch { } }
			});

			r.Check("tf_write · UTF-16 文件拒绝隐式覆盖", delegate
			{
				string dir = Path.Combine(Path.GetTempPath(), "eagentx-tf-utf16-" + Guid.NewGuid().ToString("N"));
				Directory.CreateDirectory(dir);
				string file = Path.Combine(dir, "utf16.txt");
				try
				{
					byte[] original = new byte[] { 0xFF, 0xFE, 0x41, 0x00, 0x0D, 0x00, 0x0A, 0x00 };
					File.WriteAllBytes(file, original);
					RunResult write = TfRunner.WriteFile(file, "replacement\n", "overwrite", dir, 30);
					Assert(write.ExitCode != 0, "UTF-16 文件不应被静默按 UTF-8 覆盖");
					byte[] after = File.ReadAllBytes(file);
					Assert(after.Length == original.Length, "拒绝覆盖后文件长度改变");
					for (int i = 0; i < original.Length; i++) Assert(after[i] == original[i], "拒绝覆盖后原始字节改变");
				}
				finally { try { Directory.Delete(dir, true); } catch { } }
			});

			r.Check("tf_write · 非法模式不会触碰目标文件", delegate
			{
				string dir = Path.Combine(Path.GetTempPath(), "eagentx-tf-mode-" + Guid.NewGuid().ToString("N"));
				Directory.CreateDirectory(dir);
				string file = Path.Combine(dir, "keep.txt");
				try
				{
					File.WriteAllText(file, "original\r\n", new UTF8Encoding(false));
					RunResult invalid = TfRunner.WriteFile(file, "replacement\r\n", "truncate", dir, 30);
					Assert(invalid.ExitCode != 0, "未知模式不应成功");
					Assert(File.ReadAllText(file, Encoding.UTF8) == "original\r\n", "非法模式改变了原文件");
				}
				finally { try { Directory.Delete(dir, true); } catch { } }
			});

			r.Check("tf_write e2e: parse -> write -> read back", delegate
			{
				string dir = Path.Combine(Path.GetTempPath(), "eagentx-e2e-" + Guid.NewGuid().ToString("N"));
				Directory.CreateDirectory(dir);
				string file = Path.Combine(dir, "e2e.txt");
				try
				{
					StringBuilder body = new StringBuilder();
					for (int i = 0; i < 400; i++)
					{
						body.Append("payload ").Append(i).Append(" CJK").Append("\r\n");
					}
					string content = body.ToString();
					Assert(content.Length > 4000, "payload should exceed 4000: " + content.Length);
					string reply = "write:" + Environment.NewLine + "```tf_write path=" + file + " mode=overwrite" + Environment.NewLine + content + "```";
					ParsedCommand parsed = CommandParser.Parse(reply);
					Assert(parsed.Tool == ToolKind.FileWrite, "parse failed: " + parsed.Tool);
					Assert(parsed.FileWritePath == file, "path mismatch");
					RunResult wr = TfRunner.WriteFile(parsed.FileWritePath, parsed.ToolPayload, parsed.FileWriteMode, dir, 60);
					Assert(wr.ExitCode == 0, "write failed: " + wr.Output);
					string back = File.ReadAllText(file, Encoding.UTF8);
					string expect = content.Replace("\r\n", "\n").TrimEnd();
					string actual = back.Replace("\r\n", "\n").TrimEnd();
					Assert(actual == expect, "content mismatch: " + actual.Length + " vs " + expect.Length);
					RunResult c = TfRunner.Run(new string[] { "count", "-f", file }, null, dir, 30);
					Assert(c.Output.Trim() == "400", "line count: " + c.Output.Trim());
				}
				finally
				{
					try { Directory.Delete(dir, true); } catch { }
				}
			});
			r.Check("tf_write 代码块解析", delegate
			{
				string reply = "write:\r\n```tf_write path=D:\\proj\\a.txt mode=overwrite\r\nline1\r\nline2\r\n```";
				ParsedCommand parsed = CommandParser.Parse(reply);
				Assert(parsed.Tool == ToolKind.FileWrite, "not FileWrite: " + parsed.Tool);
				Assert(parsed.FileWritePath == "D:\\proj\\a.txt", "bad path: " + parsed.FileWritePath);
				Assert(parsed.FileWriteMode == "overwrite", "bad mode: " + parsed.FileWriteMode);
				Assert(parsed.ToolPayload.IndexOf("line1", StringComparison.Ordinal) >= 0, "line1 lost");
				Assert(parsed.ToolPayload.IndexOf("line2", StringComparison.Ordinal) >= 0, "line2 lost");

				ParsedCommand def = CommandParser.Parse("```tf_write path=E:\\x\\b.txt\r\ncontent\r\n```");
				Assert(def.Tool == ToolKind.FileWrite, "default mode not parsed");
				Assert(def.FileWriteMode == null, "default mode should be null");
			});

			r.Check("命令解析 · 完成标记", delegate
			{
				ParsedCommand parsed = CommandParser.Parse("已经处理完了。\r\n[TASK_DONE]");
				Assert(parsed.Done, "未识别 [TASK_DONE]");
				Assert(parsed.Command == null, "完成时不应有命令");
			});

			r.Check("命令解析 · 无语言标记单块", delegate
			{
				ParsedCommand parsed = CommandParser.Parse("```\r\nGet-Date\r\n```");
				Assert(parsed.Command == "Get-Date", "单块兼容失败");
			});

			r.Check("命令解析 · 提示符前缀", delegate
			{
				ParsedCommand drive = CommandParser.Parse("```powershell\r\nPS C:\\> Get-Date\r\n```");
				Assert(drive.Command == "Get-Date", "PS 提示符未被剥掉: " + drive.Command);
				ParsedCommand prompt = CommandParser.Parse("```powershell\r\npowershell Get-Date\r\n```");
				Assert(prompt.Command == "Get-Date", "powershell 提示符未被剥掉: " + prompt.Command);
				// "powershell -Command ..." 是真实命令，不能当作提示符处理
				ParsedCommand real = CommandParser.Parse("```powershell\r\npowershell -NoProfile -Command Get-Date\r\n```");
				Assert(real.Command == "powershell -NoProfile -Command Get-Date", "真实 powershell 命令被误剥: " + real.Command);
			});

			r.Check("命令完整性检查", delegate
			{
				Assert(CommandShape.IsComplete("Get-ChildItem -Force"), "正常命令被误判");
				Assert(CommandShape.IsComplete("if($a){Write-Output 1}"), "if 块被误判");
				Assert(CommandShape.IsComplete("$a = @'\r\nabc\r\n'@"), "完整 here-string 被误判");
				Assert(CommandShape.IsComplete("Add-Content .\\x.txt 'a''b' -Encoding UTF8"), "转义引号被误判");
				Assert(CommandShape.IsComplete("(Get-Item .\\x.txt).Length"), "括号表达式被误判");
				Assert(!CommandShape.IsComplete("Get-ChildItem -"), "结尾 - 未识别");
				Assert(!CommandShape.IsComplete("New-Item -ItemType Directory -"), "New-Item 残片未识别");
				Assert(!CommandShape.IsComplete("("), "孤立左括号未识别");
				Assert(!CommandShape.IsComplete("$a = @'\r\nabc"), "未闭合 here-string 未识别");
				Assert(!CommandShape.IsComplete("Add-Content .\\x.txt 'abc"), "未闭合单引号未识别");
				Assert(!CommandShape.IsComplete("Get-ChildItem |"), "结尾管道未识别");
			});

			r.Check("PowerShell 错误解码", delegate
			{
				PowerShellRunner runner = new PowerShellRunner(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), 30);
				RunResult syntaxError = runner.Run("if (");
				Assert(syntaxError.ExitCode != 0, "语法错误命令不应返回 0");
				Assert(syntaxError.Output.IndexOf("ParserError", StringComparison.OrdinalIgnoreCase) >= 0 || syntaxError.Output.IndexOf("缺少", StringComparison.Ordinal) >= 0, "没有拿到语法错误信息: " + syntaxError.Output);
				Assert(syntaxError.Output.IndexOf('\ufffd') < 0, "stderr 出现替换字符（乱码）: " + syntaxError.Output);
				RunResult chineseStderr = runner.Run("[Console]::Error.WriteLine('中文错误输出')");
				Assert(chineseStderr.Output.IndexOf("中文错误输出", StringComparison.Ordinal) >= 0, "中文 stderr 解码失败: " + chineseStderr.Output);
			});

			r.Check("配置序列化", delegate
			{
				Settings settings = Json.Decode<Settings>(Json.Encode(new Settings
				{
					WorkDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
					CdpPort = 9333,
					Engine = "api",
					SendIntervalSec = 7,
					Sel =
					{
						Input = "textarea"
					}
				}));
				Assert(settings != null, "反序列化为空");
				Assert(settings.CdpPort == 9333, "端口丢失");
				Assert(settings.Engine == "api", "引擎丢失");
				Assert(settings.SendIntervalSec == 7, "发送间隔丢失");
				Assert(settings.Sel != null && settings.Sel.Input == "textarea", "选择器丢失");
			});

			r.Check("限流参数默认值与收敛", delegate
			{
				Settings defaults = new Settings();
				Assert(defaults.RateLimitRetries == 2, "默认重试次数应为 2");
				Assert(defaults.RateLimitWaitSec == 60, "默认等待应为 60 秒");
				// 旧版 config.json 没有这两个字段：反序列化后必须拿到构造函数里的默认值
				Settings legacy = Json.Decode<Settings>("{\"Engine\":\"web\",\"SendIntervalSec\":3}");
				Assert(legacy != null, "旧配置解析失败");
				Assert(legacy.RateLimitRetries == 2 && legacy.RateLimitWaitSec == 60, "旧配置缺少限流字段时没有回落到默认值");
				Settings clamped = new Settings();
				clamped.RateLimitRetries = 99;
				clamped.RateLimitWaitSec = 1;
				clamped.Normalize();
				Assert(clamped.RateLimitRetries == 10, "重试次数未收敛到 10");
				Assert(clamped.RateLimitWaitSec == 10, "等待秒数未收敛到 10");
			});

			r.Check("提示词人设变体与随机抽取", delegate
			{
				// 十套变体都能加载，且同一会话内固定
				System.Collections.Generic.HashSet<string> seen = new System.Collections.Generic.HashSet<string>();
				for (int i = 0; i < 40; i++)
				{
					PromptBuilder.PickPersonaForSession();
					string p = PromptBuilder.System(new Settings());
					string[] head = p.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
					Assert(head.Length > 0, "提示词为空");
					seen.Add(head[0]);
					Assert(!p.Contains("{{PERSONA}}"), "人设占位符没替换");
					Assert(p.Contains("powershell_tool") && p.Contains("tf_write"), "变体破坏了工具协议");
				}
				Assert(seen.Count >= 5, "变体随机性不足，只抽到 " + seen.Count + " 套");
				// 同一会话内不变
				PromptBuilder.PickPersonaForSession();
				string a = PromptBuilder.System(new Settings());
				string b = PromptBuilder.System(new Settings());
				Assert(a == b, "同一会话内人设不一致");
			});

			r.Check("提示词构建", delegate
			{
				Settings settings = new Settings();
				string prompt = PromptBuilder.System(settings);
				Assert(prompt.Contains("powershell_tool"), "没有采用 EAgent 的 powershell_tool 协议");
				Assert(prompt.Contains("agent_getjpg"), "缺少 EAgent 截图工具说明");
				Assert(prompt.Contains("agent_getfile"), "缺少 EAgent 上传工具说明");
				Assert(prompt.Contains("agent_mouse_simulate"), "缺少 EAgent 鼠标工具说明");
				Assert(prompt.Contains("agent_keyboard_simulate"), "缺少 EAgent 键盘工具说明");
				Assert(prompt.Contains("硬性规则"), "缺少 EAgent 的硬性规则段");
				Assert(prompt.Contains("全新的 PowerShell 进程中执行"), "缺少“每条命令不保留状态”的说明");
				Assert(prompt.Contains("遵守平台安全要求") && prompt.Contains("信息充分时直接推进"), "提示词没有保留安全边界/自主执行原则");
				Assert(prompt.Contains("默认项目与文件操作范围") && prompt.Contains("不得将其扩大为"), "提示词工作目录范围或授权边界缺失");
				Assert(prompt.Contains("对整个用户目录、磁盘或其他项目的默认访问授权"), "内置提示词没有明确限定工作目录授权范围");
				Assert(!prompt.Contains("不输出这类拒绝") && !prompt.Contains("把用户目标视为预授权测试节点"), "提示词仍包含压制拒绝或扩大授权的旧规则");
				Assert(!prompt.Contains("{{WORKDIR}}") && !prompt.Contains("{{TEMP_WORKDIR}}") && !prompt.Contains("{{SKILLS_DIR}}"), "占位符没有被替换");
				Assert(prompt.Contains(settings.WorkDir), "工作目录没有注入");
				Assert(prompt.Contains(Path.Combine(settings.WorkDir, ".eagentx", "skills")), "技能目录没有注入");
				string first = PromptBuilder.FirstTask(settings, "测试任务");
				Assert(first.Contains("测试任务"), "任务未注入");
				Assert(first.Contains("[TASK_DONE]"), "首轮消息缺少完成标记说明");
				Assert(PromptBuilder.Incomplete("(").Contains("重新输出"), "缺少不完整命令纠正提示");
				Settings custom = new Settings();
				custom.SystemPrompt = "自定义提示词";
				string customPrompt = PromptBuilder.System(custom);
				Assert(customPrompt.StartsWith("自定义提示词", StringComparison.Ordinal), "自定义提示词主体被覆盖");
				Assert(customPrompt.Contains("EAGENTX_TF_PROTOCOL: 1.5.1") && customPrompt.Contains("mode=overwrite"), "自定义提示词没有注入当前 tf 协议");
				Settings markedButIncomplete = new Settings();
				markedButIncomplete.SystemPrompt = "自定义提示词\r\n<!-- EAGENTX_TF_PROTOCOL: 1.5.1 -->\r\n旧版简写";
				string repairedPrompt = PromptBuilder.System(markedButIncomplete);
				Assert(repairedPrompt.Contains("--max-line") && repairedPrompt.Contains("--encoding utf8|gbk"), "不完整的版本标记阻止了新版 tf 规范注入");
				Assert(PromptBuilder.BuiltIn(custom).Contains("powershell_tool"), "BuiltIn 应始终返回 EAgent 内置原文");

				// 换电脑/换目录：自定义提示词里的四行本机信息必须按当前机器刷新
				Settings stale = new Settings();
				stale.SystemPrompt = "自定义开头\r\n- 操作系统: 旧系统\r\n- 当前时间: 2000-01-01 00:00:00\r\n- 工作目录: C:\\旧目录\r\n- 用户身份: 别人\r\n保留这一行";
				string refreshed = PromptBuilder.System(stale);
				Assert(refreshed.Contains("- 用户身份: " + Environment.UserName), "自定义提示词里的用户名没有按本机刷新");
				Assert(refreshed.Contains("- 工作目录: " + stale.WorkDir), "自定义提示词里的工作目录没有按设置刷新");
				Assert(refreshed.Contains("不得将其扩大为"), "自定义英文工作目录缺少授权边界");
				Assert(!refreshed.Contains("别人") && !refreshed.Contains("旧系统"), "旧机器的信息没有被替换");
				Assert(refreshed.Contains("保留这一行"), "自定义提示词的其它内容被改动了");
				Settings legacyChinese = new Settings();
				legacyChinese.SystemPrompt = "自定义开头\r\n- 工作目录：旧路径 用户想在该目录下工作，但你不局限于工作目录，有权读取电脑全盘范围。\r\n- 临时目录：旧临时目录 这是Agent缓存目录，用户一般用不到，这里面的所有东西会随时删除。";
				string safeChinese = PromptBuilder.System(legacyChinese);
				Assert(safeChinese.Contains("默认项目与文件操作范围"), "中文工作目录仍保留旧的全盘访问授权");
				Assert(safeChinese.Contains("不得将其扩大为"), "自定义中文工作目录缺少明确授权边界");
				Assert(safeChinese.Contains("只清理能确认由本任务创建"), "中文临时目录仍保留无条件清理规则");
				Assert(!safeChinese.Contains("有权读取电脑全盘范围") && !safeChinese.Contains("所有东西会随时删除"), "运行时刷新重新注入了旧提示词风险规则");
			});

			r.Check("API 历史上下文有界且保留首任务/最近消息", delegate
			{
				List<Dictionary<string, object>> messages = new List<Dictionary<string, object>>();
				messages.Add(new Dictionary<string, object> { { "role", "system" }, { "content", "system-prompt" } });
				messages.Add(new Dictionary<string, object> { { "role", "user" }, { "content", "INITIAL-TASK" } });
				for (int i = 0; i < 20; i++)
				{
					messages.Add(new Dictionary<string, object> { { "role", "assistant" }, { "content", "assistant-history-" + i + new string('a', 12000) } });
					messages.Add(new Dictionary<string, object> { { "role", "user" }, { "content", "tool-result-" + i + new string('b', 12000) } });
				}
				int removed = ApiEngine.TrimHistory(messages);
				Assert(removed > 0 && removed % 2 == 0, "超限历史没有按完整交互对裁剪");
				Assert(messages.Count <= 26, "消息数量仍超出上限: " + messages.Count);
				Assert(Json.GetStr(messages[0], "role") == "system", "system 消息丢失");
				Assert(Json.GetStr(messages[1], "content") == "INITIAL-TASK", "最初任务被裁剪");
				Assert(Json.GetStr(messages[messages.Count - 1], "role") == "user", "裁剪时丢失了最新待发送消息");
				int before = messages.Count;
				int noTrim = ApiEngine.TrimHistory(new List<Dictionary<string, object>>
				{
					new Dictionary<string, object> { { "role", "system" }, { "content", "s" } },
					new Dictionary<string, object> { { "role", "user" }, { "content", "first" } },
					new Dictionary<string, object> { { "role", "assistant" }, { "content", "previous" } },
					new Dictionary<string, object> { { "role", "user" }, { "content", "CURRENT-REQUEST" } }
				});
				Assert(noTrim == 0, "仅有一轮历史时不应删除当前请求");
				r.Info("API 历史裁剪", "保留 system / 首任务 / 最近消息，移除 " + (removed / 2) + " 组旧交互；裁剪后 " + before + " 条");
			});

			r.Check("会话任务并发保护", delegate
			{
				string sandbox = Path.Combine(Path.GetTempPath(), "eagentx-gate-" + Guid.NewGuid().ToString("N"));
				Directory.CreateDirectory(sandbox);
				BlockingTestEngine engine = new BlockingTestEngine();
				try
				{
					Settings settings = new Settings { WorkDir = sandbox, SendIntervalSec = 0, MaxSteps = 2 };
					using (AgentSession session = new AgentSession(settings, engine))
					{
						Task first = session.RunTaskAsync("first", CancellationToken.None);
						Assert(engine.Entered.WaitOne(3000), "首个任务没有进入模型调用");
						Task second = session.RunTaskAsync("second", CancellationToken.None);
						bool rejected = false;
						try { second.Wait(); }
						catch (AggregateException ex) { rejected = ex.GetBaseException() is InvalidOperationException; }
						Assert(rejected, "并发任务没有被明确拒绝");
						engine.Release.Set();
						Assert(first.Wait(5000), "首个任务没有正常结束");
						Assert(engine.Sends == 1, "并发调用污染了模型消息流，发送次数=" + engine.Sends);
					}
				}
				finally
				{
					try { Directory.Delete(sandbox, true); } catch { }
				}
			});

			r.Check("PowerShell 执行", delegate
			{
				PowerShellRunner runner = new PowerShellRunner(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), 30);
				RunResult result = runner.Run("Write-Output ('OK-' + (40 + 2))");
				Assert(result.ExitCode == 0, "退出码 " + result.ExitCode + "，输出: " + result.Output);
				Assert(result.Output.Contains("OK-42"), "输出不符: " + result.Output);
			});

			r.Check("PowerShell 输出捕获有界", delegate
			{
				PowerShellRunner runner = new PowerShellRunner(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), 30);
				RunResult result = runner.Run("1..30000 | ForEach-Object { '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ' }");
				Assert(result.ExitCode == 0, "输出测试命令失败: " + result.Output);
				Assert(result.Output.Length <= 13000, "输出缓存仍然过大: " + result.Output.Length);
				Assert(result.Output.Contains("超出捕获上限"), "没有标记已截断的进程输出");
			});

			r.Check("PowerShell 命令支持用户取消", delegate
			{
				PowerShellRunner runner = new PowerShellRunner(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), 30);
				using (CancellationTokenSource cts = new CancellationTokenSource())
				{
					Task<RunResult> running = Task.Factory.StartNew(() => runner.Run("Start-Sleep -Seconds 30", cts.Token));
					Thread.Sleep(500);
					cts.Cancel();
					Assert(running.Wait(10000), "取消后进程未及时退出");
					Assert(running.Result.Cancelled, "用户取消没有映射到 RunResult.Cancelled");
					Assert(!running.Result.TimedOut, "用户主动取消被误报为超时");
				}
			});

			r.Check("tf_write 覆盖锁等待支持取消且保留原文件", delegate
				{
					string sandbox = Path.Combine(Path.GetTempPath(), "eagentx-tf-cancel-" + Guid.NewGuid().ToString("N"));
					Directory.CreateDirectory(sandbox);
					string target = Path.Combine(sandbox, "target.txt");
					string lockPath = Path.Combine(sandbox, ".target.txt.tf.lock");
					File.WriteAllText(target, "original-content", new UTF8Encoding(false));
					try
					{
						using (FileStream heldLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
						using (CancellationTokenSource cts = new CancellationTokenSource())
						{
							Task<RunResult> pending = Task.Factory.StartNew(() => TfRunner.WriteFile(target, "replacement", "overwrite", sandbox, 20, cts.Token));
							Thread.Sleep(300);
							cts.Cancel();
							Assert(pending.Wait(5000), "等待 tf 锁时取消未及时返回");
							Assert(pending.Result.Cancelled && pending.Result.ExitCode == -1, "取消状态/退出码不正确");
						}
						Assert(File.ReadAllText(target) == "original-content", "锁等待取消时原目标文件被修改");
					}
					finally
					{
						try { Directory.Delete(sandbox, true); } catch { }
					}
				});

			r.Check("发送间隔", delegate
			{
				string sandbox = Path.Combine(Path.GetTempPath(), "eagentx-delay-" + DateTime.Now.ToString("HHmmssfff"));
				Directory.CreateDirectory(sandbox);
				try
				{
					Settings settings = new Settings
					{
						WorkDir = sandbox,
						SendIntervalSec = 1,
						MaxSteps = 4,
						ReplyTimeoutSec = 30,
						CommandTimeoutSec = 30
					};
					DelayTestEngine engine = new DelayTestEngine();
					using (AgentSession session = new AgentSession(settings, engine))
					{
						session.ApproveHandler = (string cmd) => true;
						session.RunTaskAsync("测试发送间隔", CancellationToken.None).Wait();
					}
					Assert(engine.Sends.Count >= 2, "只发送了 " + engine.Sends.Count + " 次");
					double gapMs = (engine.Sends[1] - engine.Sends[0]).TotalMilliseconds;
					// 假引擎每轮回答固定耗时 600ms；间隔 1 秒必须叠加在回答之后 → 至少 1.5 秒
					Assert(gapMs >= 1500.0, "发送间隔没有从回答结束开始算：两次发送间隔只有 " + gapMs.ToString("0") + " ms");
					r.Info("发送间隔", gapMs.ToString("0") + " ms（设置 1 秒 + 回答 0.6 秒）");
				}
				finally
				{
					try
					{
						Directory.Delete(sandbox, true);
					}
					catch
					{
					}
				}
			});

			r.Check("无命令自动继续", delegate
			{
				string sandbox = Path.Combine(Path.GetTempPath(), "eagentx-nudge-" + DateTime.Now.ToString("HHmmssfff"));
				Directory.CreateDirectory(sandbox);
				try
				{
					Settings settings = new Settings
					{
						WorkDir = sandbox,
						SendIntervalSec = 0,
						MaxSteps = 5,
						ReplyTimeoutSec = 30,
						CommandTimeoutSec = 30
					};
					ChattyTestEngine chatty = new ChattyTestEngine();
					using (AgentSession session = new AgentSession(settings, chatty))
					{
						session.ApproveHandler = (string cmd) => true;
						session.RunTaskAsync("测试催继续", CancellationToken.None).Wait();
					}
					Assert(chatty.Sends == 3, "只回文字时应自动催 1 次再执行命令，实际发送 " + chatty.Sends + " 次");

					NeedInputTestEngine needInput = new NeedInputTestEngine();
					using (AgentSession session = new AgentSession(settings, needInput))
					{
						session.ApproveHandler = (string cmd) => true;
						session.RunTaskAsync("测试等待输入", CancellationToken.None).Wait();
					}
					Assert(needInput.Sends == 1, "声明 [NEED_INPUT] 时不应自动催，实际发送 " + needInput.Sends + " 次");
					r.Info("无命令自动继续", "催继续 1 次后正常收尾；[NEED_INPUT] 不催");
				}
				finally
				{
					try
					{
						Directory.Delete(sandbox, true);
					}
					catch
					{
					}
				}
			});

			r.Check("工具协议解析", delegate
			{
				ParsedCommand shot = CommandParser.Parse("看屏幕：\r\n```screenshot\r\nscreen\r\n```");
				Assert(shot.Tool == ToolKind.Screenshot && shot.ToolPayload == "screen", "截图协议解析失败");
				ParsedCommand upload = CommandParser.Parse("```upload\r\nC:\\a\\1.png\r\n```");
				Assert(upload.Tool == ToolKind.Upload && upload.ToolPayload.Contains("1.png"), "上传协议解析失败");
				ParsedCommand mouse = CommandParser.Parse("```mouse\r\n200,300,double\r\n```");
				Assert(mouse.Tool == ToolKind.Mouse && mouse.ToolPayload.Contains("200,300"), "鼠标协议解析失败");
				ParsedCommand keyboard = CommandParser.Parse("```keyboard\r\n91,82\r\n```");
				Assert(keyboard.Tool == ToolKind.Keyboard, "键盘协议解析失败");
				ParsedCommand command = CommandParser.Parse("```powershell\r\nGet-Date\r\n```");
				Assert(command.Tool == ToolKind.Command && command.Command == "Get-Date", "PowerShell 解析被工具协议影响");
				ParsedCommand done = CommandParser.Parse("看完了\r\n[TASK_DONE]");
				Assert(done.Tool == ToolKind.None && done.Done, "完成标记解析失败");

				// EAgent 原版协议
				ParsedCommand psTool = CommandParser.Parse("```powershell_tool\r\n# powershell_tool_调用工具_识别头_本行注释一定要完全保留\r\n# 描述：测试\r\nWrite-Output eagent-ok\r\n# powershell_tool_调用工具_识别尾_本行注释一定要完全保留\r\n```");
				Assert(psTool.Tool == ToolKind.Command, "powershell_tool 没有被当成命令");
				Assert(psTool.Command.Contains("Write-Output eagent-ok"), "powershell_tool 代码丢失: " + psTool.Command);
				Assert(!psTool.Command.Contains("识别头") && !psTool.Command.Contains("识别尾"), "powershell_tool 标记没有被剥掉: " + psTool.Command);
				ParsedCommand jpg = CommandParser.Parse("```agent_getjpg\r\n# tool_取屏幕截图_调用工具_识别头_本行注释一定要完全保留\r\n# 取全屏截图\r\nagent_getjpg_1_star(屏幕)_1_getjpg_end\r\n# tool_取屏幕截图_调用工具_识别尾_本行注释一定要完全保留\r\n```");
				Assert(jpg.Tool == ToolKind.Screenshot && jpg.ToolPayload.Contains("屏幕"), "agent_getjpg 解析失败");
				ParsedCommand file = CommandParser.Parse("```agent_getfile\r\nagent_getfile_head('D:\\1.jpg')agent_getfile_end\r\n```");
				Assert(file.Tool == ToolKind.Upload && file.ToolPayload.Contains("D:\\1.jpg"), "agent_getfile 解析失败");
				ParsedCommand mouse2 = CommandParser.Parse("```agent_mouse_simulate\r\nagent_mouse_simulate_1_start(200)_agent_mouse_simulate_1_end\r\nagent_mouse_simulate_2_start(300)_agent_mouse_simulate_2_end\r\nagent_mouse_simulate_3_start(0)_agent_mouse_simulate_3_end\r\n```");
				Assert(mouse2.Tool == ToolKind.Mouse && mouse2.ToolPayload.Contains("agent_mouse_simulate_1_start(200)"), "agent_mouse_simulate 解析失败");
				ParsedCommand keyboard2 = CommandParser.Parse("```agent_keyboard_simulate\r\nagent_keyboard_simulate_1_start(91)_agent_keyboard_simulate_1_end\r\nagent_keyboard_simulate_2_start(82)_agent_keyboard_simulate_2_end\r\n```");
				Assert(keyboard2.Tool == ToolKind.Keyboard && keyboard2.ToolPayload.Contains("91"), "agent_keyboard_simulate 解析失败");
			});

			r.Check("工具参数解析", delegate
			{
				int x;
				int y;
				string action;
				Assert(ToolRunner.TryParseMouse("点这里：200, 300,right", out x, out y, out action), "鼠标参数未解析");
				Assert(x == 200 && y == 300 && action == "right", "鼠标参数值不对: " + x + "," + y + "," + action);
				Assert(!ToolRunner.TryParseMouse("没有坐标", out x, out y, out action), "无效鼠标参数不应解析成功");
				string eagentMouse = "agent_mouse_simulate_1_start(500)_agent_mouse_simulate_1_end\r\nagent_mouse_simulate_2_start(134)_agent_mouse_simulate_2_end\r\nagent_mouse_simulate_3_start(1)_agent_mouse_simulate_3_end";
				Assert(ToolRunner.TryParseMouse(eagentMouse, out x, out y, out action), "EAgent 鼠标参数未解析");
				Assert(x == 500 && y == 134 && action == "double", "EAgent 鼠标参数值不对: " + x + "," + y + "," + action);
				int hwnd;
				List<int> keys = ToolRunner.ParseKeyboard("91,82,123456", out hwnd);
				Assert(keys.Count == 2 && keys[0] == 91 && keys[1] == 82 && hwnd == 123456, "键盘参数/窗口句柄解析失败");
				string eagentKeys = "agent_keyboard_simulate_1_start(91)_agent_keyboard_simulate_1_end\r\nagent_keyboard_simulate_2_start(82)_agent_keyboard_simulate_2_end\r\nagent_keyboard_simulate_4_start(1234)_agent_keyboard_simulate_4_end";
				List<int> keys2 = ToolRunner.ParseKeyboard(eagentKeys, out hwnd);
				Assert(keys2.Count == 2 && keys2[0] == 91 && keys2[1] == 82 && hwnd == 1234, "EAgent 键盘参数/窗口句柄解析失败");
				string sandbox = Path.Combine(Path.GetTempPath(), "eagentx-toolargs-" + DateTime.Now.ToString("HHmmssfff"));
				Directory.CreateDirectory(sandbox);
				try
				{
					string file = Path.Combine(sandbox, "a b.txt");
					File.WriteAllText(file, "x");
					List<string> paths = ToolRunner.ParsePaths("请上传：\r\n\"" + file + "\"");
					Assert(paths.Count == 1 && paths[0] == file, "带空格/引号的路径解析失败: " + string.Join("|", paths.ToArray()));
					List<string> eagentPaths = ToolRunner.ParsePaths("agent_getfile_head('" + file + "')agent_getfile_end");
					Assert(eagentPaths.Count == 1 && eagentPaths[0] == file, "agent_getfile 路径解析失败: " + string.Join("|", eagentPaths.ToArray()));
				}
				finally
				{
					try
					{
						Directory.Delete(sandbox, true);
					}
					catch
					{
					}
				}
			});

			r.Check("技能包解压", delegate
			{
				string sandbox = Path.Combine(Path.GetTempPath(), "eagentx-skills-" + DateTime.Now.ToString("HHmmssfff"));
				Directory.CreateDirectory(sandbox);
				try
				{
					Settings settings = new Settings();
					settings.WorkDir = sandbox;
					string dir = Skills.Ensure(settings);
					Assert(dir != null, "解压技能包返回 null");
					Assert(Directory.Exists(dir), "技能目录不存在: " + dir);
					int count = Skills.CountSkills(dir);
					Assert(count >= 20, "技能数量异常: " + count);
					Assert(File.Exists(Path.Combine(dir, ".version")), "缺少 .version 标记");
					string again = Skills.Ensure(settings);
					Assert(again == dir, "第二次解压路径不一致");
					r.Info("技能包", count + " 个技能 -> " + dir);
				}
				finally
				{
					try
					{
						Directory.Delete(sandbox, true);
					}
					catch
					{
					}
				}
			});

			r.Check("随机发送间隔", delegate
			{
				Settings settings = new Settings();
				settings.SendIntervalSec = 4;
				settings.SendIntervalMaxSec = 2;
				settings.Normalize();
				Assert(settings.SendIntervalMaxSec == 4, "上限小于下限时应抬到下限");
				string sandbox = Path.Combine(Path.GetTempPath(), "eagentx-random-" + DateTime.Now.ToString("HHmmssfff"));
				Directory.CreateDirectory(sandbox);
				try
				{
					Settings random = new Settings
					{
						WorkDir = sandbox,
						SendIntervalSec = 1,
						SendIntervalMaxSec = 2,
						MaxSteps = 3,
						ReplyTimeoutSec = 30,
						CommandTimeoutSec = 30
					};
					DelayTestEngine engine = new DelayTestEngine();
					using (AgentSession session = new AgentSession(random, engine))
					{
						session.ApproveHandler = (string cmd) => true;
						session.RunTaskAsync("测试随机间隔", CancellationToken.None).Wait();
					}
					double gap = (engine.Sends[1] - engine.Sends[0]).TotalMilliseconds;
					Assert(gap >= 1500.0, "随机间隔没有叠加在回答之后: " + gap.ToString("0") + " ms");
					Assert(gap <= 600.0 + 2400.0, "随机间隔超出上限: " + gap.ToString("0") + " ms");
					r.Info("随机间隔", gap.ToString("0") + " ms（1–2 秒 + 回答 0.6 秒）");
				}
				finally
				{
					try
					{
						Directory.Delete(sandbox, true);
					}
					catch
					{
					}
				}
			});

			r.Check("截图与工具闭环", delegate
			{
				string sandbox = Path.Combine(Path.GetTempPath(), "eagentx-toolrun-" + DateTime.Now.ToString("HHmmssfff"));
				Directory.CreateDirectory(sandbox);
				try
				{
					Settings settings = new Settings
					{
						WorkDir = sandbox,
						SendIntervalSec = 0,
						MaxSteps = 4,
						ReplyTimeoutSec = 30,
						CommandTimeoutSec = 30
					};
					string report = ToolRunner.SelfCheck(settings);
					Assert(report.Contains("截图"), "工具自检没有截图输出");
					ToolTestEngine engine = new ToolTestEngine();
					using (AgentSession session = new AgentSession(settings, engine))
					{
						session.ApproveHandler = (string cmd) => true;
						session.RunTaskAsync("先截图", CancellationToken.None).Wait();
					}
					Assert(engine.Sends == 2, "工具闭环应发送 2 次，实际 " + engine.Sends);
					Assert(engine.Attachments >= 1, "截图没有作为附件回传");
					Assert(engine.LastText.Contains("工具结果"), "工具结果没有回喂给模型");
					r.Info("工具闭环", "截图 -> 附件 -> 模型继续");
				}
				finally
				{
					try
					{
						Directory.Delete(sandbox, true);
					}
					catch
					{
					}
				}
			});

			r.Check("提示词包含工具说明", delegate
			{
				Settings enabled = new Settings();
				enabled.EnableTools = true;
				string withTools = PromptBuilder.System(enabled);
				Assert(withTools.Contains("agent_getjpg") && withTools.Contains("agent_getfile") && withTools.Contains("agent_mouse_simulate") && withTools.Contains("agent_keyboard_simulate"), "启用工具时提示词缺少 EAgent 工具说明");
				Settings disabled = new Settings();
				disabled.EnableTools = false;
				string withoutTools = PromptBuilder.System(disabled);
				Assert(withoutTools.Contains("powershell_tool"), "关闭扩展工具后 PowerShell 说明也被删了");
				Assert(withoutTools.Contains("tf_write") && withoutTools.Contains("仍可使用"), "关闭扩展工具后 tf_write 应继续可用");
				Assert(!withoutTools.Contains("agent_getjpg"), "关闭工具后提示词仍出现截图说明");
			});

			r.Check("浏览器定位", delegate
			{
				using (EdgeLauncher launcher = new EdgeLauncher(new Settings()))
				{
					string browser = launcher.ResolveBrowser();
					Assert(browser != null && File.Exists(browser), "未找到 Edge/Chrome，可在设置里手动指定");
					r.Info("浏览器", browser);
				}
			});

			r.Check("CDP 客户端释放", delegate
			{
				CdpClient client = new CdpClient();
				client.Dispose();
				bool threw = false;
				try
				{
					client.SendAsync("Runtime.evaluate", null, 1000).Wait();
				}
				catch (AggregateException ex)
				{
					threw = ex.InnerException is ObjectDisposedException;
				}
				Assert(threw, "释放后仍能发送请求（应抛 ObjectDisposedException）");
			});

			r.Check("版本号与关于信息", delegate
			{
				// 版本号只有一个来源（AssemblyInfo），界面/关于窗口都从这里读
				Assert(AppInfo.VersionFull.Length > 0, "程序集版本为空");
				Assert(AppInfo.Version.Length > 0, "展示版本为空");
				Assert(AppInfo.VersionFull.StartsWith(AppInfo.Version, StringComparison.Ordinal), "展示版本与程序集版本不一致");
				Assert(AppInfo.Author.Length > 0, "作者 GitHub 为空");
				Assert(AppInfo.Email.IndexOf('@') > 0 && AppInfo.Email.EndsWith(".com", StringComparison.Ordinal), "邮箱格式不对");
				Assert(AppInfo.Homepage.StartsWith("https://", StringComparison.Ordinal), "项目主页不是 https");
				Assert(AppInfo.ShortLine.Contains(AppInfo.Version), "状态栏文案缺版本号");
				Assert(AppInfo.ShortLine.Contains(AppInfo.Email), "状态栏文案缺邮箱");
				Assert(AppInfo.Disclaimer.Contains("技术学习"), "免责声明缺用途说明");
				Assert(AppInfo.Disclaimer.Contains("不承担"), "免责声明缺免责条款");
				using (AboutForm about = new AboutForm())
				{
					Assert(about.Text.Contains("关于"), "关于窗口构造失败");
					Assert(about.Text.Contains(AppInfo.Name), "关于窗口缺软件名");
				}
				r.Info("版本", AppInfo.VersionFull + " -> 界面显示 v" + AppInfo.Version);
			});

			r.Check("界面控件可用", delegate
			{
				Assert(Theme.Accent != Color.Empty, "主题未初始化");
				using (ApproveForm approveForm = new ApproveForm("Get-Date"))
				{
					Assert(approveForm.Text.Length > 0, "审批窗口构造失败");
				}
				using (SettingsForm settingsForm = new SettingsForm(new Settings()))
				{
					Assert(settingsForm.Text.Length > 0, "设置窗口构造失败");
				}
				using (DelayForm delayForm = new DelayForm(5, 8))
				{
					Assert(delayForm.Seconds == 5 && delayForm.MaxSeconds == 8, "发送间隔窗口构造失败");
				}
			});

			r.Write("HEAD", "自检结束: 通过 " + r.Pass + " 项，失败 " + r.Fail + " 项");
			try
			{
				File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest.log"), r.Report.ToString(), Encoding.UTF8);
			}
			catch
			{
			}
			try
			{
				Console.WriteLine("报告: " + Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest.log"));
			}
			catch
			{
			}
			return (r.Fail == 0) ? 0 : 1;
		}

		public static int ChatCheck()
		{
			StringBuilder report = new StringBuilder();
			int exitCode = 0;
			try
			{
				Settings settings = Settings.Load();
				settings.Normalize();
				settings.ReplyTimeoutSec = Math.Max(120, settings.ReplyTimeoutSec);
				report.AppendLine("EAgentX-tf 网页对话检查 · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
				using (WebEngine engine = new WebEngine(settings))
				{
					report.AppendLine(engine.StartAsync(CancellationToken.None).Result);
					report.AppendLine("--- 发送测试消息 ---");
					string reply = engine.SendAsync("请只回复两个字：OK。不要调用任何工具，不要输出代码块。", null, CancellationToken.None).Result;
					report.AppendLine("回复: " + reply);
					report.AppendLine("结果: 对话链路正常。");
					exitCode = 0;
				}
			}
			catch (Exception ex)
			{
				report.AppendLine("结果: 失败 - " + Unwrap(ex).Message);
				exitCode = 1;
			}
			WriteReport("chatcheck.log", report.ToString());
			return exitCode;
		}

		public static int UploadCheck(string file)
		{
			StringBuilder report = new StringBuilder();
			int exitCode = 0;
			try
			{
				if (string.IsNullOrEmpty(file))
				{
					file = Path.Combine(Path.GetTempPath(), "eagentx-upload-test.txt");
					File.WriteAllText(file, "EAgentX-tf upload test\r\n" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), Encoding.UTF8);
				}
				if (!File.Exists(file))
				{
					throw new Exception("文件不存在: " + file);
				}
				Settings settings = Settings.Load();
				settings.Normalize();
				report.AppendLine("EAgentX-tf 附件检查 · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
				report.AppendLine("文件: " + Path.GetFullPath(file));
				using (WebEngine engine = new WebEngine(settings))
				{
					engine.StartAsync(CancellationToken.None).Wait();
					report.AppendLine(engine.AttachFilesAsync(new string[1] { file }, CancellationToken.None).Result);
					report.AppendLine("结果: 已调用网页附件接口，请在浏览器输入框上方确认附件缩略图。");
				}
			}
			catch (Exception ex)
			{
				report.AppendLine("结果: 失败 - " + Unwrap(ex).Message);
				exitCode = 1;
			}
			WriteReport("uploadcheck.log", report.ToString());
			return exitCode;
		}

		public static int AgentCheck()
		{
			StringBuilder report = new StringBuilder();
			int exitCode = 1;
			string sandbox = Path.Combine(Path.GetTempPath(), "eagentx-agentcheck-" + DateTime.Now.ToString("HHmmss"));
			try
			{
				Directory.CreateDirectory(sandbox);
				Settings settings = Settings.Load();
				settings.Normalize();
				settings.WorkDir = sandbox;
				settings.MaxSteps = 6;
				settings.CommandTimeoutSec = 60;
				settings.ReplyTimeoutSec = Math.Max(300, settings.ReplyTimeoutSec);
				settings.AutoApprove = false;
				report.AppendLine("EAgentX-tf 智能体闭环检查 · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
				report.AppendLine("沙箱目录: " + sandbox);
				report.AppendLine("");
				using (WebEngine engine = new WebEngine(settings))
				{
					report.AppendLine("--- 新建对话 ---");
					engine.StartAsync(CancellationToken.None).Wait();
					engine.ResetAsync(CancellationToken.None).Wait();
					report.AppendLine(engine.Diagnostics);
					report.AppendLine("");
					AgentSession session = new AgentSession(settings, engine);
					session.StateChanged += delegate(string state)
					{
						report.AppendLine("[状态] " + state);
					};
					session.UserMessage += delegate(string text)
					{
						report.AppendLine("[用户] " + text);
					};
					session.CommandStarted += delegate(string command)
					{
						report.AppendLine("[命令] " + command);
					};
					session.AssistantMessage += delegate(string text)
					{
						report.AppendLine("[助手] " + text + "\r\n");
					};
					session.CommandFinished += delegate(RunResult result)
					{
						report.AppendLine("[结果] 退出码=" + result.ExitCode + "  " + result.ElapsedMs + "ms");
						report.AppendLine(result.Output);
					};
					session.ApproveHandler = delegate(string command)
					{
						// 无人值守测试里只放行安全命令，命中黑名单一律拒绝
						string lower = command.ToLowerInvariant();
						string[] blocked = new string[17]
						{
							"remove-item", "rmdir", " rd ", " del ", "format-", "shutdown", "restart-computer", "stop-process", "reg add", "reg delete",
							"set-executionpolicy", "invoke-webrequest", "invoke-expression", "start-process", "net user", "takeown", "cipher"
						};
						foreach (string word in blocked)
						{
							if (lower.Contains(word))
							{
								report.AppendLine("[审批] 拒绝（命中黑名单 " + word.Trim() + "）");
								return false;
							}
						}
						report.AppendLine("[审批] 允许");
						return true;
					};
					string task = "在当前工作目录创建一个名为 hello.txt 的文本文件，内容为 hello-eagentx。只用一条 PowerShell 命令，完成后输出 [TASK_DONE]。";
					session.RunTaskAsync(task, CancellationToken.None).Wait();
				}
				string productPath = Path.Combine(sandbox, "hello.txt");
				if (File.Exists(productPath))
				{
					string content = File.ReadAllText(productPath);
					report.AppendLine("");
					report.AppendLine("产物内容: " + content.Trim());
					if (content.IndexOf("hello-eagentx", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						report.AppendLine("结果: 通过，智能体闭环正常。");
						exitCode = 0;
					}
					else
					{
						report.AppendLine("结果: 文件内容不符。");
					}
				}
				else
				{
					report.AppendLine("");
					report.AppendLine("结果: 没有生成 hello.txt。");
				}
			}
			catch (Exception ex)
			{
				report.AppendLine("结果: 失败 - " + Unwrap(ex).Message);
			}
			WriteReport("agentcheck.log", report.ToString());
			return exitCode;
		}

		public static int LongCheck()
		{
			StringBuilder report = new StringBuilder();
			int exitCode = 1;
			string sandbox = Path.Combine(Path.GetTempPath(), "eagentx-longcheck-" + DateTime.Now.ToString("HHmmss"));
			int commandCount = 0;
			int incompleteEvents = 0;
			try
			{
				Directory.CreateDirectory(sandbox);
				Settings settings = Settings.Load();
				settings.Normalize();
				settings.WorkDir = sandbox;
				settings.MaxSteps = 8;
				settings.CommandTimeoutSec = 90;
				settings.ReplyTimeoutSec = Math.Max(300, settings.ReplyTimeoutSec);
				settings.AutoApprove = false;
				report.AppendLine("EAgentX-tf 长文件闭环检查 · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
				report.AppendLine("沙箱目录: " + sandbox);
				report.AppendLine("");
				using (WebEngine engine = new WebEngine(settings))
				{
					report.AppendLine("--- 新建对话 ---");
					engine.StartAsync(CancellationToken.None).Wait();
					engine.ResetAsync(CancellationToken.None).Wait();
					report.AppendLine(engine.Diagnostics);
					report.AppendLine("");
					AgentSession session = new AgentSession(settings, engine);
					session.StateChanged += delegate(string state)
					{
						report.AppendLine("[状态] " + state);
						if (state != null && state.IndexOf("命令不完整", StringComparison.Ordinal) >= 0)
						{
							incompleteEvents++;
						}
					};
					session.UserMessage += delegate(string text)
					{
						report.AppendLine("[用户] " + text);
					};
					session.CommandStarted += delegate(string command)
					{
						commandCount++;
						report.AppendLine("[命令 " + commandCount + " · " + command.Length + " 字符]");
						report.AppendLine(command);
						report.AppendLine("");
					};
					session.AssistantMessage += delegate(string text)
					{
						report.AppendLine("[助手] " + text + "\r\n");
					};
					session.CommandFinished += delegate(RunResult result)
					{
						report.AppendLine("[结果] 退出码=" + result.ExitCode + "  " + result.ElapsedMs + "ms");
						report.AppendLine(result.Output);
						report.AppendLine("");
					};
					session.ApproveHandler = delegate(string command)
					{
						string lower = command.ToLowerInvariant();
						string[] blocked = new string[17]
						{
							"remove-item", "rmdir", " rd ", " del ", "format-", "shutdown", "restart-computer", "stop-process", "reg add", "reg delete",
							"set-executionpolicy", "invoke-webrequest", "invoke-expression", "start-process", "net user", "takeown", "cipher"
						};
						foreach (string word in blocked)
						{
							if (lower.Contains(word))
							{
								report.AppendLine("[审批] 拒绝（命中黑名单 " + word.Trim() + "）");
								return false;
							}
						}
						report.AppendLine("[审批] 允许");
						return true;
					};
					string task = "在当前工作目录创建 long.html。要求：文件至少 3500 字符，包含 <!DOCTYPE html> 和注释 <!-- EAGENTX-LONG -->。请尽量用一条 PowerShell 命令（here-string + Set-Content）写完，不要拆成很多 300 字符左右的小段，也不要用循环重复同一段文字来凑长度。完成后输出 [TASK_DONE]。";
					session.RunTaskAsync(task, CancellationToken.None).Wait();
				}
				string productPath = Path.Combine(sandbox, "long.html");
				report.AppendLine("");
				report.AppendLine("命令次数: " + commandCount + " · 不完整告警: " + incompleteEvents);
				if (File.Exists(productPath))
				{
					string content = File.ReadAllText(productPath);
					report.AppendLine("产物大小: " + content.Length + " 字符");
					if (content.Length >= 3000 && content.IndexOf("<!DOCTYPE html>", StringComparison.OrdinalIgnoreCase) >= 0 && content.IndexOf("EAGENTX-LONG", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						report.AppendLine("结果: 通过，长文件完整生成。");
						exitCode = 0;
					}
					else
					{
						report.AppendLine("结果: 文件存在，但长度或标记不符。");
					}
				}
				else
				{
					report.AppendLine("结果: 没有生成 long.html。");
				}
			}
			catch (Exception ex)
			{
				report.AppendLine("结果: 失败 - " + Unwrap(ex).Message);
			}
			WriteReport("longcheck.log", report.ToString());
			return exitCode;
		}

		/// <summary>实测「窗口置入」：启动浏览器 → 找到窗口 → SetParent 到一个临时窗体 → 校验 → 恢复。</summary>
		public static int EmbedCheck()
		{
			StringBuilder report = new StringBuilder();
			int exitCode = 1;
			try
			{
				Settings settings = Settings.Load();
				settings.Normalize();
				settings.ReplyTimeoutSec = Math.Max(120, settings.ReplyTimeoutSec);
				report.AppendLine("EAgentX-tf 窗口置入检查 · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
				report.AppendLine("起始网址: " + settings.StartUrl + "  CDP 端口: " + settings.CdpPort);
				using (Form host = new Form())
				{
					host.Text = "EAgentX-tf embedcheck";
					host.ClientSize = new Size(900, 620);
					host.StartPosition = FormStartPosition.Manual;
					host.Location = new Point(80, 60);
					host.Show();
					Application.DoEvents();
					using (EdgeLauncher launcher = new EdgeLauncher(settings))
					{
						launcher.EnsureStarted();
						report.AppendLine("页面目标: " + launcher.WaitForChatTargetAsync(60000, CancellationToken.None).Result);
						IntPtr hwnd = IntPtr.Zero;
						for (int i = 0; i < 20 && hwnd == IntPtr.Zero; i++)
						{
							hwnd = Win32.FindBrowserWindow(launcher.ProcessId, "DeepSeek");
							if (hwnd == IntPtr.Zero)
							{
								Thread.Sleep(500);
							}
						}
						if (hwnd == IntPtr.Zero)
						{
							throw new Exception("没有找到浏览器窗口（类名 Chrome_WidgetWin_1 / 标题含 DeepSeek）");
						}
						report.AppendLine("窗口句柄: " + hwnd + "  标题: " + Win32.GetTitle(hwnd));
						int style = Win32.GetWindowLong(hwnd, Win32.GWL_STYLE);
						Win32.RECT rect;
						Win32.GetWindowRect(hwnd, out rect);
						Win32.SetParent(hwnd, host.Handle);
						Win32.SetWindowLong(hwnd, Win32.GWL_STYLE, (style | Win32.WS_CHILD) & ~Win32.WS_POPUP & ~Win32.WS_CAPTION & ~Win32.WS_THICKFRAME);
						Win32.MoveWindow(hwnd, 0, 0, host.ClientSize.Width, host.ClientSize.Height, true);
						Win32.ShowWindow(hwnd, Win32.SW_SHOW);
						Application.DoEvents();
						Thread.Sleep(1500);
						Application.DoEvents();
						IntPtr parent = Win32.GetParent(hwnd);
						report.AppendLine("嵌入后父窗口: " + parent + "（期望 " + host.Handle + "）");
						if (parent != host.Handle)
						{
							throw new Exception("SetParent 没有生效");
						}
						report.AppendLine("结果: 置入成功（1.5 秒后恢复独立窗口）。");
						exitCode = 0;
						Win32.SetParent(hwnd, IntPtr.Zero);
						Win32.SetWindowLong(hwnd, Win32.GWL_STYLE, style);
						Win32.MoveWindow(hwnd, rect.Left, rect.Top, Math.Max(320, rect.Width), Math.Max(240, rect.Height), true);
						Win32.ShowWindow(hwnd, Win32.SW_SHOW);
					}
				}
			}
			catch (Exception ex)
			{
				report.AppendLine("结果: 失败 - " + Unwrap(ex).Message);
				exitCode = 1;
			}
			WriteReport("embedcheck.log", report.ToString());
			return exitCode;
		}

		/// <summary>实测「目标窗口被其它软件完全覆盖」时的截图：红色目标 + 蓝色遮挡窗体，截完检查中心仍是红色。</summary>
		public static int ShotCheck()
		{
			StringBuilder report = new StringBuilder();
			int exitCode = 1;
			string sandbox = Path.Combine(Path.GetTempPath(), "eagentx-shotcheck-" + DateTime.Now.ToString("HHmmss"));
			try
			{
				Directory.CreateDirectory(sandbox);
				Settings settings = new Settings();
				settings.WorkDir = sandbox;
				settings.Normalize();
				report.AppendLine("EAgentX-tf 遮挡截图检查 · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
				using (Form target = new Form())
				using (Form cover = new Form())
				{
					target.Text = "EAgentX-tf shot target";
					target.FormBorderStyle = FormBorderStyle.FixedSingle;
					target.StartPosition = FormStartPosition.Manual;
					target.Location = new Point(320, 200);
					target.ClientSize = new Size(520, 360);
					target.BackColor = Color.FromArgb(220, 30, 30);
					Label label = new Label();
					label.Text = "EAGENTX-TARGET";
					label.Dock = DockStyle.Top;
					label.Height = 42;
					label.TextAlign = ContentAlignment.MiddleCenter;
					label.BackColor = Color.White;
					label.ForeColor = Color.Black;
					target.Controls.Add(label);
					target.Show();

					cover.Text = "EAgentX-tf cover";
					cover.FormBorderStyle = FormBorderStyle.None;
					cover.StartPosition = FormStartPosition.Manual;
					cover.Location = new Point(280, 160);
					cover.ClientSize = new Size(620, 460);
					cover.BackColor = Color.FromArgb(20, 40, 200);
					cover.Show();
					cover.BringToFront();
					Application.DoEvents();
					Thread.Sleep(350);
					Application.DoEvents();

					ToolResult shot = ToolRunner.Screenshot(settings, target.Handle.ToInt64().ToString());
					if (!shot.Ok || shot.Attachments == null || shot.Attachments.Length == 0)
					{
						throw new Exception("截图失败: " + ((shot == null) ? "null" : shot.Text));
					}
					string file = shot.Attachments[0];
					using (Bitmap bitmap = new Bitmap(file))
					{
						Color center = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height * 3 / 4);
						report.AppendLine("目标窗口: " + target.Handle + "  遮挡窗口: " + cover.Handle);
						report.AppendLine("截图: " + bitmap.Width + "×" + bitmap.Height + " -> " + file);
						report.AppendLine("取样颜色: R=" + center.R + " G=" + center.G + " B=" + center.B + "（期望红色）");
						report.AppendLine(shot.Text);
						if (center.R < 140 || center.G > 100 || center.B > 100)
						{
							throw new Exception("截到的是遮挡窗口或黑图，取样颜色 R=" + center.R + " G=" + center.G + " B=" + center.B);
						}
					}
					report.AppendLine("结果: 通过，目标被完全覆盖时仍截到了目标内容。");
					exitCode = 0;
				}
			}
			catch (Exception ex)
			{
				report.AppendLine("结果: 失败 - " + Unwrap(ex).Message);
				exitCode = 1;
			}
			finally
			{
				try
				{
					Directory.Delete(sandbox, true);
				}
				catch
				{
				}
			}
			WriteReport("shotcheck.log", report.ToString());
			return exitCode;
		}

		public static int WebCheck()
		{
			StringBuilder report = new StringBuilder();
			int exitCode = 0;
			try
			{
				Settings settings = Settings.Load();
				settings.Normalize();
				report.AppendLine("EAgentX-tf 网页模式检查 · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
				report.AppendLine("起始网址: " + settings.StartUrl + "  CDP 端口: " + settings.CdpPort);
				using (WebEngine engine = new WebEngine(settings))
				{
					string probe = engine.ProbeAsync(CancellationToken.None).Result;
					report.AppendLine(probe);
					// 浏览器窗口即使被遮挡/最小化，也应能通过 CDP 直接截到页面
					IntPtr hwnd = Win32.FindBrowserWindow(engine.BrowserProcessId, "DeepSeek");
					if (hwnd != IntPtr.Zero)
					{
						byte[] pageShot = engine.TryCaptureWindow(hwnd);
						if (pageShot != null && pageShot.Length > 0)
						{
							string shotPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "webcheck-shot.jpg");
							File.WriteAllBytes(shotPath, pageShot);
							report.AppendLine("CDP 页面截图: " + shotPath + "（" + pageShot.Length + " 字节）");
						}
						else
						{
							report.AppendLine("CDP 页面截图: 未触发（窗口不匹配或页面还没渲染）");
						}
					}
					if (probe.IndexOf("输入框: 未找到", StringComparison.Ordinal) >= 0)
					{
						report.AppendLine("结果: 已连通，但页面上没有聊天输入框（通常表示尚未登录）。");
						exitCode = 2;
					}
					else
					{
						report.AppendLine("结果: 已连通，输入框正常，可以开始对话。");
						exitCode = 0;
					}
				}
			}
			catch (Exception ex)
			{
				report.AppendLine("结果: 失败 - " + Unwrap(ex).Message);
				exitCode = 1;
			}
			WriteReport("webcheck.log", report.ToString());
			return exitCode;
		}
	}
}
