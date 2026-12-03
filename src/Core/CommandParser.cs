using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace EAgentX.Core
{
	/// <summary>
	/// 从模型回复里提取要执行的命令。
	/// 规则（对应 README 第 4 节）：
	///   1. 优先取第一个带 shell 语言标记的代码块（powershell/ps1/pwsh/cmd/bat/shell…）；
	///   2. 只有一个无标记代码块时也当成命令（兼容模型偷懒不写语言）；
	///   3. 回复里出现 [TASK_DONE] 且没有新命令 → 本轮结束；
	///   4. 命令会剥掉 "$ "、"PS> " 之类的提示符前缀。
	/// </summary>
	public static class CommandParser
	{
		// info = 语言行整串（例如 "tf_write path=D:\a.txt mode=append"），
		// 语言名是它的第一个 token，其余 key=value 供 tf_write 使用。
		private static readonly Regex Fence = new Regex("```[ \\t]*(?<info>[^\\r\\n]*)\\r?\\n(?<code>[\\s\\S]*?)```", RegexOptions.Compiled);

		private static readonly HashSet<string> ShellLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"powershell", "powershell_tool", "ps1", "pwsh", "ps", "cmd", "bat", "batch", "shell", "sh", "bash",
			"console"
		};

		/// <summary>代码块围栏是不是没闭合（长回复被截断的典型特征）。</summary>
		public static bool HasUnclosedFence(string reply)
		{
			if (string.IsNullOrEmpty(reply))
			{
				return false;
			}
			int fenceCount = 0;
			int index = 0;
			while (true)
			{
				int found = reply.IndexOf("```", index, StringComparison.Ordinal);
				if (found < 0)
				{
					break;
				}
				fenceCount++;
				index = found + 3;
			}
			return fenceCount % 2 != 0;
		}

		/// <summary>测试版：截图 / 上传 / 鼠标 / 键盘的工具代码块语言。</summary>
		private static ToolKind ToolFromLang(string lang)
		{
			switch (lang)
			{
			case "screenshot":
			case "shot":
			case "screen":
			case "capture":
			case "agent_getjpg":
				return ToolKind.Screenshot;
			case "upload":
			case "file":
			case "attach":
			case "agent_getfile":
				return ToolKind.Upload;
			case "mouse":
			case "click":
			case "agent_mouse_simulate":
				return ToolKind.Mouse;
			case "keyboard":
			case "key":
			case "keys":
			case "agent_keyboard_simulate":
				return ToolKind.Keyboard;
			case "tf_write":
			case "tfwrite":
				// 代码块原文就是文件内容：不做 here-string、不做转义、不占 4000 字符配额
				return ToolKind.FileWrite;
			default:
				return ToolKind.None;
			}
		}

		public static ParsedCommand Parse(string reply)
		{
			ParsedCommand parsed = new ParsedCommand();
			parsed.Reply = ((reply == null) ? "" : reply.Trim());
			parsed.Done = parsed.Reply.IndexOf("[TASK_DONE]", StringComparison.OrdinalIgnoreCase) >= 0;
			if (string.IsNullOrEmpty(parsed.Reply))
			{
				return parsed;
			}
			string shellCode = null;
			string untaggedCode = null;
			string toolPayload = null;
			ToolKind tool = ToolKind.None;
			int blockCount = 0;
			string fileWritePath = null;
			string fileWriteMode = null;
			foreach (Match block in Fence.Matches(parsed.Reply))
			{
				string info = (block.Groups["info"].Value ?? "").Trim();
				string lang = NormalizeLang(info);
				string code = Clean(block.Groups["code"].Value);
				if (string.Equals(lang, "powershell_tool", StringComparison.OrdinalIgnoreCase))
				{
					code = StripPowerShellToolMarkers(code);
				}
				// tf_write 的块体就是文件内容：原样取出，不做 here-string 拼接，
				// 也不吃 4000 字符的命令配额——这正是它比 PowerShell 写文件可靠的原因。
				if (string.Equals(lang, "tf_write", StringComparison.OrdinalIgnoreCase) ||
					string.Equals(lang, "tfwrite", StringComparison.OrdinalIgnoreCase))
				{
					code = block.Groups["code"].Value ?? "";
					ParseFileWriteInfo(info, out fileWritePath, out fileWriteMode);
					// 语言行没写 path= 时，再从正文第一行里取（模型常这么写）。
					if (string.IsNullOrEmpty(fileWritePath))
					{
						string fallback = ExtractLeadingPath(ref code, ref fileWriteMode);
						if (!string.IsNullOrEmpty(fallback))
						{
							fileWritePath = fallback;
						}
					}
					// 最后兜底：整条回复里恰好只有一个绝对路径时采用
					if (string.IsNullOrEmpty(fileWritePath))
					{
						fileWritePath = FindSinglePathInReply(parsed.Reply);
					}
				}
				if (string.IsNullOrEmpty(code))
				{
					continue;
				}
				blockCount++;
				ToolKind candidate = ToolFromLang(lang);
				if (candidate != ToolKind.None)
				{
					// 一个回复只用一个工具；第一个工具块生效
					if (tool == ToolKind.None)
					{
						tool = candidate;
						toolPayload = code;
					}
				}
				else if (ShellLangs.Contains(lang))
				{
					if (shellCode == null)
					{
						shellCode = code;
					}
				}
				else if (lang.Length == 0 && untaggedCode == null)
				{
					untaggedCode = code;
				}
			}
			if (shellCode != null)
			{
				parsed.Command = shellCode;
				parsed.Tool = ToolKind.Command;
			}
			else if (tool == ToolKind.FileWrite)
			{
				parsed.Tool = ToolKind.FileWrite;
				parsed.ToolPayload = toolPayload;
				parsed.FileWritePath = fileWritePath;
				parsed.FileWriteMode = fileWriteMode;
			}
			else if (tool != ToolKind.None)
			{
				parsed.Tool = tool;
				parsed.ToolPayload = toolPayload;
			}
			else if (blockCount == 1 && untaggedCode != null)
			{
				// 只有一个没有语言标记的代码块：当命令用
				parsed.Command = untaggedCode;
				parsed.Tool = ToolKind.Command;
			}
			return parsed;
		}

		/// <summary>
		/// EAgent 的 powershell_tool 代码块头尾各有一行识别注释，网页版还可能把
		/// “powershell_tool复制下载” 工具栏文字一起抓进来。执行前只去掉这些标记，
		/// 用户自己的注释和代码原样保留。
		/// </summary>
		private static string StripPowerShellToolMarkers(string code)
		{
			if (string.IsNullOrEmpty(code))
			{
				return null;
			}
			string[] lines = code.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			StringBuilder sb = new StringBuilder();
			for (int i = 0; i < lines.Length; i++)
			{
				string line = lines[i];
				string trimmed = line.Trim();
				if (trimmed.IndexOf("powershell_tool_调用工具_识别", StringComparison.Ordinal) >= 0)
				{
					continue;
				}
				if (trimmed.Equals("powershell_tool复制下载", StringComparison.OrdinalIgnoreCase) ||
					trimmed.Equals("powershell_tool复制", StringComparison.OrdinalIgnoreCase) ||
					trimmed.Equals("复制下载", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				sb.AppendLine(line);
			}
			string result = sb.ToString().Trim();
			return (result.Length == 0) ? null : result;
		}

		/// <summary>
		/// 解析 tf_write 语言行里的 key=value：
		///   tf_write path=D:\a.txt            追加到文件末尾（默认）
		///   tf_write path=D:\a.txt mode=overwrite   覆盖整个文件
		/// 也支持只有第一个参数不带 key 的写法：tf_write "D:\a.txt"
		/// </summary>
				private static void ParseFileWriteInfo(string info, out string path, out string mode)
		{
			path = null;
			mode = null;
			if (string.IsNullOrEmpty(info))
			{
				return;
			}
			// 网页工具栏会把「复制下载」拼进语言行（tf_write复制下载），
			// 所以不能只按空格切。直接在整串里搜 path=/mode=。
			Match quoted = Regex.Match(info, "path\\s*=\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
			if (!quoted.Success)
			{
				quoted = Regex.Match(info, "path\\s*=\\s*'([^']+)'", RegexOptions.IgnoreCase);
			}
			if (!quoted.Success)
			{
				quoted = Regex.Match(info, "path\\s*=\\s*([^\\s\u3002\uff0c\uff1b]+)", RegexOptions.IgnoreCase);
			}
			if (quoted.Success)
			{
				path = quoted.Groups[1].Value.Trim();
			}
			Match m = Regex.Match(info, "mode\\s*=\\s*([A-Za-z]+)", RegexOptions.IgnoreCase);
			if (m.Success)
			{
				mode = m.Groups[1].Value.ToLowerInvariant();
			}
		}

		/// <summary>
		/// 从 tf_write 块体内部再挡一层：模型常把目标路径写在正文第一行。
		/// 支持两种写法：
		///   path=D:\a.txt        { "path": "D:\\a.txt" }
		/// 匹配成功时从正文里剔除该行，避免它被写进文件。
		/// </summary>
		internal static string ExtractLeadingPath(ref string body, ref string mode)
		{
			if (string.IsNullOrEmpty(body))
			{
				return null;
			}
			string[] lines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			int idx = 0;
			while (idx < lines.Length && lines[idx].Trim().Length == 0)
			{
				idx++;
			}
			if (idx >= lines.Length)
			{
				return null;
			}
			string head = lines[idx].Trim();
			Match pm = Regex.Match(head, "^path\\s*=\\s*(.+)$", RegexOptions.IgnoreCase);
			if (!pm.Success)
			{
				// 注释式：# path: D:\a.txt   // path: D:\a.txt
				pm = Regex.Match(head, "^[#/]+\\s*path\\s*[:=]\\s*(.+)$", RegexOptions.IgnoreCase);
			}
			if (!pm.Success)
			{
				pm = Regex.Match(head, "^\"path\"\\s*:\\s*\"(.+?)\"", RegexOptions.IgnoreCase);
			}
			if (!pm.Success)
			{
				return null;
			}
			string value = pm.Groups[1].Value.Trim().Trim('"', '\'');
			if (value.Length == 0)
			{
				return null;
			}
			// 同一行可能还带 mode=overwrite
			Match mm = Regex.Match(head, "mode\\s*=\\s*([A-Za-z]+)", RegexOptions.IgnoreCase);
			if (mm.Success && string.IsNullOrEmpty(mode))
			{
				mode = mm.Groups[1].Value.ToLowerInvariant();
			}
			value = Regex.Replace(value, "\\s*mode\\s*=\\s*[A-Za-z]+.*$", "", RegexOptions.IgnoreCase).Trim();
			// 剔掉该行（以及它前面的空行）
			System.Text.StringBuilder sb = new System.Text.StringBuilder();
			for (int i = idx + 1; i < lines.Length; i++)
			{
				sb.AppendLine(lines[i]);
			}
			body = sb.ToString();
			return value;
		}

		/// <summary>
		/// 最后一道兜底：从整条回复里找绝对路径。
		/// 仅当候选恰好一个时才采用，避免猜错目标。
		/// </summary>
		internal static string FindSinglePathInReply(string reply)
		{
			if (string.IsNullOrEmpty(reply))
			{
				return null;
			}
			// 只认带盘符、带扩展名的绝对路径，且不能含变量 / 通配符
			MatchCollection hits = Regex.Matches(reply, "[A-Za-z]:\\\\[^\\\\s\"'<>|*?\r\n]+[.](?<ext>[A-Za-z0-9]{1,6})");
			System.Collections.Generic.List<string> uniq = new System.Collections.Generic.List<string>();
			for (int i = 0; i < hits.Count; i++)
			{
				string cand = hits[i].Value.Trim().TrimEnd('.', ',', ')', ']');
				if (cand.Length < 4)
				{
					continue;
				}
				bool seen = false;
				for (int k = 0; k < uniq.Count; k++)
				{
					if (string.Equals(uniq[k], cand, StringComparison.OrdinalIgnoreCase))
					{
						seen = true;
						break;
					}
				}
				if (!seen)
				{
					uniq.Add(cand);
				}
			}
			return (uniq.Count == 1) ? uniq[0] : null;
		}

		/// <summary>把 "PowerShell"、"PS1" 之类统一成小写语言名。</summary>
		private static string NormalizeLang(string raw)
		{
			if (string.IsNullOrEmpty(raw))
			{
				return "";
			}
			Match token = Regex.Match(raw, "[A-Za-z0-9_+#\\-]+");
			if (!token.Success)
			{
				return "";
			}
			return token.Value.ToLowerInvariant();
		}

		/// <summary>去掉首尾空白，并反复剥掉 "$ "、"PS> "、"PS C:\> " 之类提示符。</summary>
		private static string Clean(string code)
		{
			if (code == null)
			{
				return null;
			}
			string text = code.Trim();
			if (text.Length == 0)
			{
				return null;
			}
			string[] prompts = new string[4] { "$ ", "PS> ", "PS C:\\> ", "> " };
			string[] shells = new string[2] { "powershell ", "pwsh " };
			bool stripped = true;
			while (stripped && text.Length > 0)
			{
				stripped = false;
				foreach (string prompt in prompts)
				{
					if (text.StartsWith(prompt, StringComparison.OrdinalIgnoreCase))
					{
						text = text.Substring(prompt.Length).TrimStart();
						stripped = true;
					}
				}
				foreach (string shell in shells)
				{
					if (!text.StartsWith(shell, StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}
					string rest = text.Substring(shell.Length).TrimStart();
					// "powershell -Command ..." 是一条真实命令，不能当成提示符剥掉
					if (rest.StartsWith("-", StringComparison.Ordinal))
					{
						continue;
					}
					text = rest;
					stripped = true;
				}
			}
			if (text.Length == 0)
			{
				return null;
			}
			return text;
		}
	}
}
