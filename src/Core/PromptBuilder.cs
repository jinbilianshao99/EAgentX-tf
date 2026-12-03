using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Text;
using EAgentX.Util;

namespace EAgentX.Core
{
	/// <summary>
	/// 提示词拼装。测试版内置系统提示词直接采用开源 EAgent 的原文
	/// （assets\eagent_prompt.txt，编译时嵌入 exe），只做三处运行期替换：
	/// 工作目录、临时目录、技能目录。工具协议也按 EAgent 的
	/// powershell_tool / agent_getjpg / agent_getfile / agent_mouse_simulate /
	/// agent_keyboard_simulate 标记解析。
	/// 设置里填了自定义提示词时，内置内容整体被替换（BuiltIn 仍返回原文，供设置窗口预填）。
	/// </summary>
	public static class PromptBuilder
	{
		private const string ResourceName = "eagent_prompt.txt";

		private static readonly object CacheGate = new object();

		private const string PersonaResource = "prompt_personas.txt";

		private static string[] PersonaVariants;
		private static int PersonaIndex = -1;
		private static readonly object PersonaGate = new object();


		private static string CachedTemplate;

		// 这四行是「本机信息」，自定义提示词里出现时按当前机器刷新
		private const string PrefixOs = "- 操作系统: ";
		private const string PrefixTime = "- 当前时间: ";
		private const string PrefixDir = "- 工作目录: ";
		private const string PrefixDirCn = "- 工作目录：";
		private const string PrefixTemp = "- 临时目录: ";
		private const string PrefixTempCn = "- 临时目录：";
		private const string PrefixUser = "- 用户身份: ";

		public static string System(Settings s)
		{
			if (s != null && !string.IsNullOrEmpty(s.SystemPrompt))
			{
				return RefreshRuntimeLines(s.SystemPrompt, s);
			}
			return BuiltIn(s);
		}

		/// <summary>内置系统提示词原文（EAgent 提示词 + 当前机器的目录替换）。</summary>
		public static string BuiltIn(Settings s)
		{
			string template = LoadEAgentPrompt();
			string workDir = WorkDir(s);
			string tempDir = Path.Combine(workDir, ".eagentx");
			string skillsDir = Path.Combine(tempDir, "skills");
			string prompt = template
				.Replace("{{PERSONA}}", CurrentPersona())
				.Replace("{{SKILLS_DIR}}", skillsDir)
				.Replace("{{TEMP_WORKDIR}}", tempDir)
				.Replace("{{WORKDIR}}", workDir);
			if (s != null && !s.EnableTools)
			{
				prompt = WithoutTools(prompt);
			}
			return prompt;
		}

		/// <summary>关闭 4 个扩展工具时，把 EAgent 提示词里的工具 2–5 段落去掉，避免模型调用被宿主拒绝。</summary>
		private static string WithoutTools(string prompt)
		{
			int start = prompt.IndexOf("** 工具2：截图工具 **", StringComparison.Ordinal);
			int end = prompt.IndexOf("## 硬性规则", StringComparison.Ordinal);
			if (start < 0 || end <= start)
			{
				return prompt;
			}
			return prompt.Substring(0, start) +
				"（本客户端已在设置里关闭截图 / 上传 / 鼠标 / 键盘工具，只能使用 PowerShell。）\r\n\r\n" +
				prompt.Substring(end);
		}

		/// <summary>加载十套口语化人设变体（内嵌资源）。</summary>
		private static string[] LoadPersonas()
		{
			string[] cached = PersonaVariants;
			if (cached != null) return cached;
			lock (PersonaGate)
			{
				if (PersonaVariants != null) return PersonaVariants;
				System.Collections.Generic.List<string> list = new System.Collections.Generic.List<string>();
				try
				{
					using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PersonaResource))
					{
						if (stream != null)
						{
							using (StreamReader reader = new StreamReader(stream, Encoding.UTF8, true))
							{
								string all = reader.ReadToEnd();
								string[] chunks = all.Split(new string[] { "===== PERSONA =====" }, StringSplitOptions.RemoveEmptyEntries);
								for (int i = 0; i < chunks.Length; i++)
								{
									string t = chunks[i].Trim();
									if (t.Length > 0) list.Add(t);
								}
							}
						}
					}
				}
				catch { }
				if (list.Count == 0) list.Add("咱俩搭伙干活，直接上手，别客套。");
				PersonaVariants = list.ToArray();
				return PersonaVariants;
			}
		}

		/// <summary>每个会话开始时随机抽一套；同一会话内固定不变。</summary>
		public static void PickPersonaForSession()
		{
			string[] variants = LoadPersonas();
			// 用 Guid 哈希做种子：避免短时间内多次调用撞到相同 TickCount 种子
			int seed = Guid.NewGuid().GetHashCode();
			lock (PersonaGate)
			{
				PersonaIndex = new Random(seed).Next(variants.Length);
			}
		}

		private static string CurrentPersona()
		{
			string[] variants = LoadPersonas();
			int idx;
			lock (PersonaGate) { idx = PersonaIndex; }
			if (idx < 0 || idx >= variants.Length)
			{
				PickPersonaForSession();
				lock (PersonaGate) { idx = PersonaIndex; }
			}
			return variants[idx];
		}

		private static string LoadEAgentPrompt()
		{
			string cached = CachedTemplate;
			if (cached != null)
			{
				return cached;
			}
			lock (CacheGate)
			{
				if (CachedTemplate != null)
				{
					return CachedTemplate;
				}
				try
				{
					using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName))
					{
						if (stream != null)
						{
							using (StreamReader reader = new StreamReader(stream, Encoding.UTF8, true))
							{
								CachedTemplate = reader.ReadToEnd();
							}
						}
					}
				}
				catch
				{
					CachedTemplate = null;
				}
				if (string.IsNullOrEmpty(CachedTemplate))
				{
					CachedTemplate = Fallback;
				}
				return CachedTemplate;
			}
		}

		/// <summary>资源缺失时的兜底：保留 EAgent 的 5 个工具标记，不让主流程崩掉。</summary>
		private const string Fallback =
			"- 从现在开始，每轮对话，必须完全遵循以下规则。\r\n" +
			"- 你是世界顶尖的编程领域专家，通过调用工具完成 Windows 上的任务。\r\n\r\n" +
			"## 工作目录\r\n" +
			"- 工作目录：{{WORKDIR}}\r\n" +
			"- 临时目录：{{TEMP_WORKDIR}}\r\n" +
			"- skill：{{SKILLS_DIR}}\r\n\r\n" +
			"** 工具1：执行PowerShell命令 **\r\n" +
			"- 每条回复只给一个代码块，语言为 powershell_tool；代码在全新的 PowerShell 进程中执行。\r\n" +
			"- 单条代码不超过 4000 字符；读取大文件优先用上传工具。\r\n\r\n" +
			"** 工具2：截图工具 **\r\n" +
			"```agent_getjpg\r\nagent_getjpg_1_star(屏幕)_1_getjpg_end\r\n```\r\n\r\n" +
			"** 工具3：上传文件 **\r\n" +
			"```agent_getfile\r\nagent_getfile_head('D:\\1.jpg')agent_getfile_end\r\n```\r\n\r\n" +
			"** 工具4：模拟控制鼠标 **\r\n" +
			"```agent_mouse_simulate\r\nagent_mouse_simulate_1_start(200)_agent_mouse_simulate_1_end\r\nagent_mouse_simulate_2_start(300)_agent_mouse_simulate_2_end\r\nagent_mouse_simulate_3_start(0)_agent_mouse_simulate_3_end\r\n```\r\n\r\n" +
			"** 工具5：模拟控制键盘 **\r\n" +
			"```agent_keyboard_simulate\r\nagent_keyboard_simulate_1_start(91)_agent_keyboard_simulate_1_end\r\nagent_keyboard_simulate_2_start(82)_agent_keyboard_simulate_2_end\r\n```\r\n\r\n" +
			"完成任务后输出 [TASK_DONE] 并简短总结。\r\n";

		/// <summary>
		/// 把提示词里的本机信息替换为当前值。内置提示词走 BuildIn 的占位符替换；
		/// 自定义提示词（包括用户从内置提示词复制出来的 EAgent 原文）走这里。
		/// </summary>
		internal static string RefreshRuntimeLines(string prompt, Settings s)
		{
			if (string.IsNullOrEmpty(prompt))
			{
				return prompt;
			}
			string osLine = BuildOsLine();
			string timeLine = BuildTimeLine();
			string userLine = BuildUserLine();
			string workDir = WorkDir(s);
			string tempDir = Path.Combine(workDir, ".eagentx");
			string skillsDir = Path.Combine(tempDir, "skills");
			string[] lines = prompt.Replace("\r\n", "\n").Split('\n');
			for (int i = 0; i < lines.Length; i++)
			{
				string line = lines[i];
				if (line.StartsWith(PrefixOs, StringComparison.Ordinal))
				{
					lines[i] = osLine;
				}
				else if (line.StartsWith(PrefixTime, StringComparison.Ordinal))
				{
					lines[i] = timeLine;
				}
				else if (line.StartsWith(PrefixDirCn, StringComparison.Ordinal))
				{
					lines[i] = PrefixDirCn + workDir + " 用户想在该目录下工作，但你不局限于工作目录，有权读取电脑全盘范围。";
				}
				else if (line.StartsWith(PrefixDir, StringComparison.Ordinal))
				{
					lines[i] = PrefixDir + workDir;
				}
				else if (line.StartsWith(PrefixTempCn, StringComparison.Ordinal))
				{
					lines[i] = PrefixTempCn + tempDir + " 这是Agent缓存目录，用户一般用不到，这里面的所有东西会随时删除。";
				}
				else if (line.StartsWith(PrefixTemp, StringComparison.Ordinal))
				{
					lines[i] = PrefixTemp + tempDir;
				}
				else if (line.StartsWith(PrefixUser, StringComparison.Ordinal))
				{
					lines[i] = userLine;
				}
				else if (line.StartsWith("- 技能库: ", StringComparison.Ordinal))
				{
					lines[i] = "- 技能库: " + skillsDir + "（每个技能目录里的 SKILL.md 说明用途；能用就用，先读 SKILL.md）";
				}
				else if (line.StartsWith("- skill：", StringComparison.Ordinal))
				{
					lines[i] = "- skill：" + skillsDir + "（已解压，直接读各技能目录里的 SKILL.md）";
				}
			}
			return string.Join("\r\n", lines);
		}

		private static string WorkDir(Settings s)
		{
			return (s == null || string.IsNullOrEmpty(s.WorkDir)) ? Environment.CurrentDirectory : s.WorkDir;
		}

		private static string BuildOsLine()
		{
			return PrefixOs + Environment.OSVersion.VersionString + " (" + (Environment.Is64BitOperatingSystem ? "64 位" : "32 位") + ")";
		}

		private static string BuildTimeLine()
		{
			return PrefixTime + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
		}

		private static string BuildUserLine()
		{
			return PrefixUser + Environment.UserName;
		}

		/// <summary>一轮任务的第一条消息：系统设定 + 用户任务。</summary>
		public static string FirstTask(Settings s, string task)
		{
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("==================== 系统设定 ====================");
			sb.AppendLine(System(s));
			sb.AppendLine("==================== 用户任务 ====================");
			sb.AppendLine(task);
			sb.AppendLine();
			sb.AppendLine("请严格按上面的系统提示词工作：先说明你的计划（不超过 3 行），然后立刻给出第一条命令或工具调用，不要等确认。任务完成或无法继续时输出 [TASK_DONE] 并简短总结。");
			sb.AppendLine("【重要】所有「创建文件 / 写入文件内容」的操作，必须用 tf_write 工具（见工具1b），禁止用 PowerShell 的 Set-Content / Out-File / [IO.File]::WriteAllText / here-string 写文件。");
			return sb.ToString();
		}

		// 回喂文案也做多版本，避免每轮都是一模一样的固定句子。
		private static readonly object PhraseGate = new object();
		private static readonly Random PhraseRng = new Random(Guid.NewGuid().GetHashCode());

		private static string Pick(string[] options)
		{
			lock (PhraseGate)
			{
				return options[PhraseRng.Next(options.Length)];
			}
		}

		private static string[] FeedbackLead =
		{
			"看一下刚才跑出来的结果：",
			"命令跑完了，结果如下：",
			"来，这是实际输出：",
			"刚才那条的回显：",
			"好了，看看返回什么："
		};

		private static string[] FeedbackTail =
		{
			"看完就接着干，该给下一条就给下一条；活干完了就回个 [TASK_DONE] 顺手总结一下。代码块记得写全，别断在半截。",
			"就着这个结果定下一步吧。要给命令就给，完事了就 [TASK_DONE]。引号括号都闭合，别留残片。",
			"看完自己判断：还得继续就再发一条；到位了就回 [TASK_DONE] 加一句话。代码块一定要完整。",
			"往后怎么走你看着办，该动手别停着；干完了就 [TASK_DONE]。别交没写完的代码块。",
			"行了，按这个结果接着来。该给命令给命令，收工了就 [TASK_DONE]，顺手总结一下。代码块要写全。"
		};

		/// <summary>命令执行结果回喂格式。</summary>
		public static string Feedback(RunResult r)
		{
			StringBuilder sb = new StringBuilder();
			sb.AppendLine(Pick(FeedbackLead));
			if (r.TimedOut)
			{
				sb.AppendLine("【执行结果】超时（超过 " + r.ElapsedMs / 1000 + " 秒，进程已被终止）");
			}
			else
			{
				sb.AppendLine("【执行结果】退出码: " + r.ExitCode);
			}
			sb.AppendLine("【耗时】" + r.ElapsedMs + " ms");
			sb.AppendLine("【输出】");
			sb.AppendLine("```text");
			sb.AppendLine((r.Output == null) ? "" : r.Output);
			sb.AppendLine("```");
			sb.AppendLine(Pick(FeedbackTail));
			return sb.ToString();
		}

		/// <summary>测试版：截图 / 上传 / 鼠标 / 键盘工具的结果回喂格式。</summary>
		public static string ToolFeedback(string text, ToolKind kind, bool ok)
		{
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("【工具结果】" + (ok ? "成功" : "失败") + "：" + KindName(kind));
			sb.AppendLine("```text");
			sb.AppendLine((text == null) ? "" : text);
			sb.AppendLine("```");
			if (kind == ToolKind.Screenshot || kind == ToolKind.Upload)
			{
				sb.AppendLine("（截图/文件已作为本条消息的附件一起发给你，请直接查看。）");
			}
			sb.AppendLine(Pick(FeedbackTail));
			return sb.ToString();
		}

		public static string KindName(ToolKind kind)
		{
			switch (kind)
			{
			case ToolKind.Screenshot:
				return "屏幕截图";
			case ToolKind.Upload:
				return "上传文件";
			case ToolKind.Mouse:
				return "鼠标";
			case ToolKind.Keyboard:
				return "键盘";
			case ToolKind.Command:
				return "PowerShell";
			case ToolKind.FileWrite:
				return "写入文件";
			default:
				return "无";
			}
		}

		/// <summary>模型只回了几句话、既没有命令也没有结束时，催它继续。</summary>
		public static string Continue()
		{
			return Pick(new string[] {
				"刚才那条没给命令也没说完，别停：该给下一条就直接给（powershell_tool 或 tf_write 都行），干完了就 [TASK_DONE]；真缺信息才问一句，以 [NEED_INPUT] 结尾。别只复述计划。",
				"哎，上一回合只有文字没有代码块。接着干吧：还没完就再发一条工具块，收工了就 [TASK_DONE]，缺信息才用 [NEED_INPUT] 问。别等确认。",
				"上一条没看到可执行的东西。麻烦直接给下一条命令（一个代码块），或者 [TASK_DONE] 加短总结。要问我一句话就加 [NEED_INPUT]。",
				"继续，上一回合没给命令。该动手别光说：一个完整代码块，或者 [TASK_DONE] 加短总结。真缺信息才 [NEED_INPUT]。"
			});
		}

		/// <summary>tf_write 代码块没写目标路径时的追问。</summary>
		public static string FileWriteMissingPath()
		{
			return "【tf_write 缺少路径】上一条 tf_write 代码块的语言行没写 path=，客户端不知道写到哪。\r\n" +
				"请重发，语言行写成：\r\n" +
				"tf_write path=D:\\完整\\路径.txt\r\n" +
				"需要覆盖已有文件时再加 mode=overwrite（默认是追加到末尾）。";
		}

		/// <summary>命令被判定为残片时，要求模型重写。</summary>
		public static string Incomplete(string command)
		{
			string tail = ((command == null) ? "" : command.Trim());
			if (tail.Length > 1200)
			{
				tail = tail.Substring(tail.Length - 1200);
			}
			return "【命令不完整】上一条命令可能被截断，客户端没有执行它：\r\n```text\r\n" + tail + "\r\n```\r\n" + Pick(new string[] {
				"这条没执行，请重新输出一条完整的，别接残片。引号括号都闭合，别以运算符结尾；太长就拆 2-4 段，段前标第 n/m 段。",
				"上面那条断了，没跑。请重新输出一条完整命令：引号/括号闭合，结尾别留运算符；内容多就分段发，标好第几段。",
				"没执行啊，那是个残片。请重新输出一条能直接跑的完整代码块；长内容拆成 2-4 段，标好段号。"
			});
		}

		public static string Denied(string command)
		{
			return "【用户拒绝执行】用户没有允许执行下面这条命令：\r\n```text\r\n" + command + "\r\n```\r\n请不要重复同一条命令，换一种更安全的方式，或者直接向用户说明原因并输出 [TASK_DONE]。";
		}

		public static string MaxStepsReached(int steps)
		{
			return "已达到本次任务的最大步数（" + steps + " 步），自动停止。你可以继续发消息让智能体接着做。";
		}
	}
}
