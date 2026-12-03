# EAgentX-tf

> **本项目是 [yrtnb666/EAgentX](https://github.com/yrtnb666/EAgentX) 的 fork**，原作又基于 [YaoGaoChaoLe/EAgent](https://github.com/YaoGaoChaoLe/EAgent)（易语言，GPL-3.0）。
> 本 fork 只做一件事：**把文件创建 / 写入 / 逐行改写从 PowerShell 里剥离出来，交给内置的 `tf.exe` 行编辑器**，彻底绕开 PowerShell 的字数限制。

---

## 版本、作者与免责声明

| 项 | 值 |
|---|---|
| 版本 | **v1.0.11**（exe 文件属性、标题栏、状态栏、「关于」窗口四处一致） |
| 作者 GitHub | [jinbilianshao99](https://github.com/jinbilianshao99/EAgentX-tf) |
| 联系邮箱 | 2013182991@qq.com |
| 用途 | 仅供技术学习与交流 |

![关于窗口](docs/shots/after-about-light.png)

**免责声明**：本软件仅供技术学习与交流使用，请勿用于任何商业用途，或用于违反目标平台服务条款的用途。本软件通过浏览器自动化（Chrome DevTools Protocol）操作 DeepSeek 网页版，该方式可能与平台服务条款存在冲突。使用者应自行评估并承担全部风险，包括但不限于：账号被限流、被警告、被封禁或永久停用，以及由此产生的数据丢失、订阅损失等后果。因使用本软件产生的任何直接或间接损失与责任，均由使用者自行承担；作者不承担任何形式的责任，也不作任何明示或暗示的担保。若不同意上述条款，请立即停止使用并删除本软件。

版本号只有一个来源：`src/AssemblyInfo.cs` 里的 `AssemblyVersion`。界面、关于窗口、状态栏、自检统一从 `src/Util/AppInfo.cs` 读取，发版只改一处，不会再出现「exe 属性里是旧版本」的情况。

---

## 这个 fork 解决什么问题

### 原版遇到的坎

EAgentX 的工作方式是：模型在 `powershell_tool` 代码块里写 PowerShell，宿主执行后把输出回喂。这条链路有两个硬限制：

| 限制 | 来源 | 后果 |
|---|---|---|
| **单条命令 ≤ 4000 字符** | 系统提示词里写死 | 想写一个大文件，命令必然被截断 |
| **here-string 会被内容截断** | PowerShell 语法 | 内容里出现 `@'` 或 `"@` 就提前结束字符串 |

用 PowerShell 写文件的典型写法长这样：

```powershell
# 光是「写一个 UTF-8 无 BOM 文件」的样板就占掉 90 个字符
$t = @'
...几千行内容...
'@
[IO.File]::WriteAllText($p, $t, [Text.UTF8Encoding]::new($false))
```

内容一长，命令直接撞上 4000 字符上限被截断，然后就是 `CommandShape` 判定为残缺 → 让模型重写 → 又被截断的**死循环**。

### 本 fork 的做法

内置一个用 C++17 写的单文件行编辑器 `tf.exe`（214 KB，静态链接，只依赖 `KERNEL32.dll`），并给模型两个入口：

| 入口 | 用途 | 受 4000 字符限制？ |
|---|---|---|
| **`tf_write` 代码块** | 整段写入文件 | **不受**——块体原样落盘，不做任何转义 |
| **`tf` 命令** | 改写 / 删除 / 插入某一行 | 受限制，但命令本身极短 |

关键设计：**载荷永不走命令行参数**。

```
模型输出 tf_write 代码块
        ↓  (块体 = 文件内容，原样取出)
宿主把内容通过 stdin 喂给 tf.exe
        ↓  (命令行只有路径，长度恒定)
tf.exe 逐行写入磁盘
```

所以无论内容是 4000 字符还是 4 MB，命令行长度都一样，不存在截断，也不需要任何转义。

---

## 相比原版改了什么

| 文件 | 改动 |
|---|---|
| `src/Core/TfRunner.cs` | **新增**。tf.exe 的封装：资源释放、参数引号、stdin 喂数据、超时与进程清理 |
| `src/Core/CommandParser.cs` | 识别 `tf_write` 代码块；语言行支持 `path=` / `mode=` 参数 |
| `src/Core/ParsedCommand.cs` | 新增 `ToolKind.FileWrite` 与两个字段 |
| `src/Core/AgentSession.cs` | 新增 FileWrite 执行分支（含审批） |
| `src/Core/PromptBuilder.cs` | 新增 `FileWriteMissingPath()`，`KindName` 支持 FileWrite |
| `assets/eagent_prompt.txt` | 新增「工具1b：tf_write」章节与 tf 命令速查 |
| `assets/tf.exe` | **新增**。内嵌的行编辑器本体 |
| `build.ps1` / `EAgentX-tf.csproj` | 把 `assets/tf.exe` 打成嵌入资源 |
| `src/SelfTest.cs` | 新增 5 项 tf 相关自检 |

**完全向后兼容**：原有的 `powershell_tool` 路径一字未动，模型不用 tf 也能照常工作。

---

## 与上游共存

本 fork 的产物名、配置目录、单实例标识全部独立，**可以和你机器上的 EAgentX / EAgentX-UI 同时存在**，互不干扰：

| 项目 | 上游 EAgentX | 本 fork |
|---|---|---|
| 可执行文件 | `dist\EAgentX.exe` | **`dist\EAgentX-tf.exe`** |
| 配置 / 日志 | `%APPDATA%\EAgentX-UI` | **`%APPDATA%\EAgentX-tf`** |
| 浏览器 profile | `%APPDATA%\EAgentX-UI\edge-profile` | **`%APPDATA%\EAgentX-tf\edge-profile`** |
| 内置 tf.exe | — | **`%APPDATA%\EAgentX-tf\bin\tf.exe`** |
| 单实例 Mutex | `EAgentX.UI.SingleInstance.5C8A72` | **`EAgentX.tf.SingleInstance.5C8A72`** |

> 注意：因为配置目录独立，**首次启动本 fork 需要重新登录 DeepSeek**，不会继承上游的登录状态。

---

## 提示词与发送节奏

- **口语化人设**：把内置提示词开头那句「从现在开始，必须完全遵循以下规则…」换成十套口语化说法（同事搭话、别端着、说人话办实事等）。
- **按会话随机抽**：每次新建会话从十套里随机抽一套，整个会话内保持一致；变体库在 `assets/prompt_personas.txt`。
- **回喂文案多态**：执行结果、催继续、命令不完整、拒绝执行等回喂文案各有多个版本随机取，避免每轮同一句模板。
- **协议骨架不动**：代码块标记、识别头尾、`[TASK_DONE]` / `[NEED_INPUT]`、五个工具定义、硬性规则、占位符全部原样保留——这些是宿主解析器契约，改了工具就失效。
- **发送节奏随机**：`NextIntervalMs()` 从整数秒均匀随机改为毫秒级连续抖动，默认由固定 3 秒改为 **2–7 秒随机**；仍叠加在上次回答结束之后。设置里可改下限/上限。

> 说明：这些改动只让发出的文本与节奏不再千篇一律。平台风控主要看浏览器指纹 / CDP 特征 / 账号行为，本项目本身是 CDP 网页自动化（见下方协议风险声明），改提示词不构成规避检测的保证。
## 快速开始

### 构建

```powershell
git clone https://github.com/jinbilianshao99/EAgentX-tf.git
cd EAgentX-tf
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
.\dist\EAgentX-tf.exe
```

构建产物 `dist\EAgentX-tf.exe` 约 **843 KB**（比原版多约 214 KB，就是内嵌的 tf.exe）。

前置条件：Windows 自带 `.NET Framework 4.x`。不需要装 Visual Studio、不需要 NuGet、不需要联网。

### 验证

```powershell
.\dist\EAgentX-tf.exe --selftest
```

应看到 **通过 32 项，失败 0 项**，其中 5 项与 tf 相关：

```
[PASS] tf · 内嵌 exe 释放
[PASS] tf · 写入超过 4000 字符（无 here-string、无转义）
[PASS] tf · 改写与删除指定行
[PASS] tf_write e2e: parse -> write -> read back
[PASS] tf_write 代码块解析
```

### 首次运行

tf.exe 会在第一次使用时自动从 exe 内嵌资源释放到：

```
%APPDATA%\EAgentX-tf\bin\tf.exe
```

用户**不需要**单独安装或下载。该文件约 214 KB，只在首次运行时写一次。

---

## 模型怎么写 tf_write

### 语法

```
```tf_write path=<绝对路径> [mode=overwrite]
（这里就是文件内容，原样写入，不做任何转义）
```
```

| 参数 | 必填 | 默认 | 说明 |
|---|---|---|---|
| `path=` | 是 | — | 目标文件的绝对路径。父目录不存在会自动创建 |
| `mode=` | 否 | `append` | `append` 追加到末尾；`overwrite` 覆盖整个文件 |

### 示例一：追加

```
```tf_write path=D:\proj\notes.txt
第一行
第二行
```
```

### 示例二：覆盖

```
```tf_write path=D:\proj\app.py mode=overwrite
def main():
    print("hello")

if __name__ == "__main__":
    main()
```
```

### 示例三：写 HTML（含各种危险字符也没事）

```
```tf_write path=D:\proj\page.html mode=overwrite
<!DOCTYPE html>
<html>
<script>
  var tpl = `@';   /* 反引号、@'、"@ 全部安全 */
</script>
</html>
```
```

> 注意：块体就是文件内容。**不要**在里面加 `#` 注释，**不要**加 `Write-Output`，**不要**用 here-string。

---

## tf 命令速查（改写 / 删除行）

`tf_write` 负责整段写入；**改某一行、删某一行**用 tf 命令行更快。

### 调用方式

路径里可能有空格，所以固定用 `Join-Path` + `&`：

```powershell
$TF = Join-Path $env:APPDATA "EAgentX-tf\bin\tf.exe"
```

### 命令

| 命令 | 作用 |
|---|---|
| `& $TF mkdir <目录> --parents` | 建目录（多级、幂等） |
| `& $TF create -f <文件> --parents` | 建空文件（幂等） |
| `& $TF count -f <文件>` | 输出行数 |
| `& $TF read -f <文件> -n <行> -m <数>` | 读若干行 |
| `& $TF append -f <文件> --from <内容文件>` | 从文件追加 |
| `& $TF insert -f <文件> -n <行> -t "<内容>"` | 在第 n 行前插入 |
| `& $TF replace -f <文件> -n <行> -t "<新内容>"` | 改写第 n 行 |
| `& $TF delete -f <文件> -n <行> [-m <数>]` | 删除，`-n -1` 表示最后一行 |

### 示例

```powershell
$TF = Join-Path $env:APPDATA "EAgentX-tf\bin\tf.exe"
$f = "D:\proj\config.ini"

# 改第 3 行
& $TF replace -f $f -n 3 -t "timeout=30"

# 删最后一行
& $TF delete -f $f -n -1

# 删前 100 行
& $TF delete -f $f -n 1 -m 100

# 看行数
& $TF count -f $f
```

### 退出码

| 码 | 含义 |
|---|---|
| 0 | 成功 |
| 1 | I/O 错误（权限、只读、磁盘满） |
| 2 | 用法错误（参数冲突、`-t` 含换行） |
| 3 | 找不到文件或父目录 |
| 4 | 被另一个 tf 实例锁定 |
| 5 | 编码错误（非法字节） |
| 6 | 行号越界 |

---

## tf 的行为约定

### 行尾保真

| 情形 | 行为 |
|---|---|
| 文件中原有的行 | 逐行保留原本的 CRLF / LF（混合行尾也一样） |
| 新增的行 | 跟随文件首个带行尾的行的风格；空文件用 CRLF |
| 末行原本没有换行 | 保持没有换行；`append` 时先补一个行尾防粘连 |

### 编码

- 默认 UTF-8，严格校验非法字节（报行号与偏移，**绝不静默替换成问号**）
- 支持 GBK 老文件：`--encoding gbk`
- BOM 会探测并保留，只在文件头写一次，绝不污染中间行

### 安全性

- **原子写入**：改写走临时文件 + `ReplaceFileW`，崩溃不会损坏原文件
- **失败回滚**：`append` 中途出错会截断回原始长度，不留半截数据
- **并发锁**：第二个 tf 实例立即失败（退出码 4），不会写坏文件

---

## 审批

`tf_write` 走和 PowerShell 命令**同一套审批流程**（设置里关掉确认则自动通过）。默认每次写入前会弹出：

```
【写入文件】D:\proj\a.txt（overwrite，3842 字符）
```

用户点拒绝后，模型会收到拒绝通知并换方案，不会闷头重试。

---

## 为什么不让模型直接用 PowerShell 调 tf

能调，但不如 `tf_write` 省：

```powershell
# PowerShell 写法：内容还得先落到某个地方，且有引号转义问题
$content = @'
...内容...
'@
$content | & $TF append -f D:\a.txt

# tf_write 写法：内容就是代码块本体，零转义
```

`tf_write` 的价值在于**把内容从『需要转义的字符串』变成『代码块原文』**。

---

## 原版其余功能（未改动）

- 网页版 DeepSeek 驱动：连接浏览器里的网页会话，不需要 API Key；也支持 OpenAI 兼容 API
- 截图 / 文件上传 / 鼠标 / 键盘工具
- 技能库（26 个内置技能）
- 浏览器嵌入、随机发送间隔、命令审批
- 日间 / 夜间双主题
- 配置文件：`%APPDATA%\EAgentX-tf`

日间主界面：

![日间界面](docs/ui-theme-light.png)

夜间主界面：

![夜间界面](docs/ui-theme-dark.png)

---

## 目录结构

```
EAgentX-tf\
├── assets\
│   ├── eagent_prompt.txt    系统提示词（已加入 tf_write 说明）
│   ├── skill_zip.zip        26 个技能的内嵌包
│   └── tf.exe               行编辑器本体（内嵌进 exe）
├── build.ps1                一键构建
├── EAgentX-tf.csproj
├── docs\                    截图与设计文档
│   └── shots\               界面截图（Before / After，浅色与深色）
├── src\
│   ├── Core\
│   │   ├── AgentSession.cs      主循环（已加 FileWrite 分支）
│   │   ├── CommandParser.cs     代码块解析（已支持 tf_write）
│   │   ├── ParsedCommand.cs     解析结果
│   │   ├── CommandShape.cs      命令完整性检查
│   │   ├── PowerShellRunner.cs  PowerShell 执行器
│   │   ├── TfRunner.cs          【新增】tf.exe 执行器
│   │   └── PromptBuilder.cs     提示词拼装
│   ├── Engines\                 网页 / API 引擎
│   ├── Net\                     CDP / Edge 启动
│   ├── Ui\                      WinForms 界面
│   ├── Util\                    配置 / 日志 / JSON
│   │   └── AppInfo.cs           版本 / 作者 / 邮箱 / 免责声明（唯一来源）
│   └── SelfTest.cs              自检（32 项）
├── tests\deep\                 反射式深度验证（人设随机性 + 随机间隔）
└── tools\
    └── shoot\                   进程内截图（DrawToBitmap，无需真实桌面）
```

---

## 自检与回归

```powershell
# 全量自检（32 项）
.\dist\EAgentX-tf.exe --selftest

# 只看报告文件
Get-Content .\dist\selftest.log
```

tf 相关的 5 项覆盖：资源释放、超 4000 字符写入、here-string 危险片段、改写删除、端到端闭环。

---

## 深度验证：人设随机性与发送节奏

`--selftest` 是冒烟测试；随机性这类东西只能靠统计。仓库里附了一套反射式深度验证，直接调用 exe 里真实的
`LoadPersonas` / `PickPersonaForSession` / `NextIntervalMs`，不复制逻辑、不 mock：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\deep\run.ps1
```

报告写到 `tests\deep\report.txt`。v1.0.11 的结果：**通过 66 项，失败 0 项**。

| 检验 | 方法 | 结果 |
|---|---|---|
| 人设加载 | 内嵌资源按 `===== PERSONA =====` 切分 | 10 套，48–66 字符，互不相同 |
| 人设分布 | 200 次「新会话」抽取 + 卡方 | 10/10 全部命中，χ²=7.40（df=9，临界 27.88） |
| 会话内稳定 | 同一会话重读 50 次 | 逐字相同，人设固定在提示词开头 |
| 协议完整性 | 逐套强制注入后检查整段提示词 | 10/10 保留 `powershell_tool` / `tf_write` / 首轮 `[TASK_DONE]`，无未替换占位符 |
| 并发安全 | 8 线程 × 200 次抽取 + 构建 | 无异常、无空人设 |
| 间隔分布 | 2–7 秒区间采样 5000 次 | 最小 2000 ms / 最大 6997 ms / 均值 4460.6 / 标准差 1453.1（理论 1443） |
| 间隔均匀性 | 50 个 100 ms 桶卡方 + 滞后 1 自相关 | χ²=53.70（临界 87.0），无空桶，r=0.007 |
| 边界 | 下限=上限 / 下限 0 / 1 秒宽区间 | 固定 3000 ms / 0 / 铺满 [4000,5000) |
| 不是死代码 | 在 IL 里找真实调用点 | 命中 async 状态机 `MoveNext` |
| 关于按钮联线 | 反射点按钮 + 等弹窗出现 | 弹出「关于 EAgentX-tf」626×499，含版本 / 邮箱 / 免责声明 |

同一个区间连跑 3 次自检（设置 1–2 秒）实测：**1874 ms / 1731 ms / 2579 ms**，每次都不同——等待时长是运行时现算的，不是固定值。

深度验证顺手查出一个真 bug：`AssemblyVersion` 从 1.0.9 起就没跟着升，exe 属性一直显示 1.0.8.0。
v1.0.11 已改为单一来源，并新增自检项「版本号与关于信息」守住这条不变量。

### 界面

![主界面-浅色](docs/shots/after-main-light.png)

![主界面-深色](docs/shots/after-main-dark.png)

---

## 与原作的关系

```
YaoGaoChaoLe/EAgent  （易语言原作，GPL-3.0）
        ↓ C# 重写
yrtnb666/EAgentX     （C# / .NET Framework 版）
        ↓ 集成 tf.exe
jinbilianshao99/EAgentX-tf   （本仓库）
```

- 核心思路、CDP 网页驱动方案、提示词结构源自 **YaoGaoChaoLe/EAgent**
- 界面与 C# 实现来自 **yrtnb666/EAgentX**
- 本 fork 只增加 tf 集成，其余功能保持原样

---

## 依赖的上游项目

`assets/tf.exe` 来自 [jinbilianshao99/tf](https://github.com/jinbilianshao99/tf)：

| 项 | 值 |
|---|---|
| 版本 | tf 1.2.0 |
| 大小 | 219,136 字节 |
| SHA-256 | E372E5D07B96D74CD7995577C30B18724C45FA03DBF2896A9819750E21CCD1A6 |
| 依赖 | 仅 `KERNEL32.dll`（静态链接 CRT） |
| 源码 | [github.com/jinbilianshao99/tf](https://github.com/jinbilianshao99/tf) |
| 许可证 | MIT |

需要更新时：从 tf 仓库下载 `tf.exe`，替换 `assets/tf.exe`，重新构建即可。

---

## License

本仓库基于 [YaoGaoChaoLe/EAgent](https://github.com/YaoGaoChaoLe/EAgent)（GPL-3.0）重写，
按 **GPL-3.0** 发布，仅供学习交流，不提供任何担保。完整条款见 [LICENSE](LICENSE)。

内置的 `tf.exe` 为 MIT 许可，见 [tf 仓库](https://github.com/jinbilianshao99/tf)。

原作声明同样适用：EAgent 不是反代、没有第三方中转、没有逆向 DeepSeek 网页，
但**基于 CDP 自动化操控网页，同样违反了 [DeepSeek 用户协议](https://cdn.deepseek.com/policies/zh-CN/deepseek-terms-of-use.html)**，
请自行评估账号风险。
