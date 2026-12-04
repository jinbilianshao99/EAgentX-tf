# EAgentX-tf

> **本项目是 [yrtnb666/EAgentX](https://github.com/yrtnb666/EAgentX) 的 fork**，原作又基于 [YaoGaoChaoLe/EAgent](https://github.com/YaoGaoChaoLe/EAgent)（易语言，GPL-3.0）。
> 本 fork 只做一件事：**把文件创建 / 写入 / 逐行改写从 PowerShell 里剥离出来，交给内置的 `tf.exe` 行编辑器**，彻底绕开 PowerShell 的字数限制。

---

## 版本、作者与免责声明

| 项 | 值 |
|---|---|
| 版本 | **v1.0.15.1**（exe 文件属性、标题栏、状态栏、「关于」窗口四处一致） |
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

内置用 C++17 编写的 Windows 行编辑器 `tf.exe`（当前版本 **1.5.1**），并给模型两个入口。tf 上游源码完整收录在 `vendor/tf/`，构建时从源码生成可执行文件，不再依赖手工替换旧二进制。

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
| `src/Core/PromptBuilder.cs` | 统一加载 tf 提示词；内置/自定义提示词共用同一份协议 |
| `assets/eagent_prompt.txt` | EAgent 工具协议骨架，引用独立 tf 规范资源 |
| `assets/tf_prompt.txt` | **唯一 tf 1.5.1 提示词规范**：命令、参数、退出码、性能和写入协议 |
| `vendor/tf/` | tf 1.5.1 完整 CMake/C++17 源码及上游测试 |
| `tools/build_tf.ps1` | 构建 tf、校验版本并更新嵌入资源 |
| `assets/tf.exe` | 构建生成的内嵌 Windows 行编辑器（不随源码包分发） |
| `build.ps1` / `EAgentX-tf.csproj` | 构建时确保 tf 版本正确，再嵌入 exe 和提示词资源 |
| `src/SelfTest.cs` | tf 版本、覆盖保护、行数语义及提示词同步自检 |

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
- **协议骨架与 tf 规范分离**：EAgent 的工具代码块标记仍由 `assets/eagent_prompt.txt` 定义；tf 命令、模式、退出码和性能策略集中在 `assets/tf_prompt.txt`，避免多个位置各写一份逐渐过期。用户自定义系统提示词也会自动补入当前 tf 规范。
- **发送节奏随机**：`NextIntervalMs()` 从整数秒均匀随机改为毫秒级连续抖动，默认由固定 3 秒改为 **2–7 秒随机**；仍叠加在上次回答结束之后。设置里可改下限/上限。

> 说明：这些改动只让发出的文本与节奏不再千篇一律。平台风控主要看浏览器指纹 / CDP 特征 / 账号行为，本项目本身是 CDP 网页自动化（见下方协议风险声明），改提示词不构成规避检测的保证。
## tf 集成设计与性能策略

- **提示词单一来源**：EAgent 工具定义保留在 `assets/eagent_prompt.txt`；tf 命令、参数、退出码、性能和写入协议集中在 `assets/tf_prompt.txt`。内置提示词和用户自定义提示词都会注入这份规范。
- **覆盖写入事务**：`tf_write mode=overwrite` 与 tf 原生命令共用同名侧车锁；在锁内探测原文件 UTF-8 BOM/CRLF/LF 格式，在目标同目录生成完整临时文件，只有写入成功后才原子替换；生成失败或提交失败时不会先清空原文件。
- **追加与局部编辑**：`tf_write` 使用 UTF-8；覆盖会保留已有 UTF-8 BOM 和 CRLF/LF 风格；遇到 UTF-16/UTF-32 BOM 会拒绝隐式覆盖。无 BOM 的 GBK 文件不能仅凭字节可靠自动识别，需用原始 tf 命令显式指定 `--encoding gbk`。二进制文件不要使用 tf_write。append 不重写既有文件内容，耗时主要由新增内容、文件探测和刷新策略决定；小范围变更优先用一次 insert/replace/delete，避免多轮扫描。
- **进程管道**：stdout/stderr 在发送 stdin 前并发排空，避免大输入/大输出时相互等待；每个输出流有固定捕获上限，保留头尾用于诊断，剩余输出继续排空但不缓存。
- **版本防漂移**：内嵌资源按 SHA-256 校验释放；构建时必须确认 `tf --version` 为 1.5.1；自检拒绝旧版二进制。
- **提示词工程化**：移除强制压制拒绝/安全说明的旧规则、固定 A/B/C 等待式规划和全盘默认访问倾向；改为尊重平台安全要求、按项目范围工作、信息充分时自主推进。

## M4 执行引擎可靠性与上下文性能

- **任务串行化**：同一 AgentSession 同时只允许一个任务运行，防止两个 UI/调用方并发污染同一段模型消息流、待发送附件和任务状态。
- **主动取消**：停止任务会把 CancellationToken 传入 PowerShell 与 tf 执行器；PowerShell 进程树会被终止，tf 覆盖写入在等待侧车锁或暂存写入阶段可取消，并区分用户取消与执行超时。
- **有界输出**：PowerShell stdout/stderr 分别采用固定内存捕获窗口，保留头尾并持续排空管道；避免超长输出在最终字符串截断之前先耗尽宿主内存。
- **API 历史控制**：API 模式保留系统提示词、用户最初任务和最近交互；历史超过消息数/字符预算时，成对裁剪较早的工具往返，避免每轮请求无限携带旧输出。
- **失败请求回滚**：API 请求失败、超时或取消时移除本次未完成的 user 消息，避免下次请求带上孤立消息。
- **单调时钟**：发送节奏使用 Stopwatch 计时，不受系统时间调整影响。
- **项目执行策略**：提示词新增有限范围扫描、结果复用、按影响范围测试、失败诊断和证据记录规则，降低重复工具调用和上下文开销。

## 快速开始

### 构建

```powershell
git clone https://github.com/jinbilianshao99/EAgentX-tf.git
cd EAgentX-tf
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
.\dist\EAgentX-tf.exe
```

构建前会先检查 `assets\tf.exe` 是否为 **tf 1.5.1**；旧版或损坏时，自动从 `vendor\tf` 使用 CMake + Ninja 重新构建并校验，再把二进制嵌入 EAgentX。产物大小取决于 C# 编译器、C++ 工具链和资源版本，不再在文档中写死旧版体积。

前置条件：
- Windows 10/11、Windows PowerShell 5.1、.NET Framework 4.8。
- CMake 3.21+、Ninja。
- 一个 C++17 Windows 工具链：Visual Studio Build Tools 的 MSVC（推荐），或 MinGW-w64 GCC。
- C# 编译器：优先使用系统 .NET Framework csc / Visual Studio Roslyn；缺少时 `build.ps1` 可按原逻辑下载 Roslyn Toolset。

不要求使用 Visual Studio IDE。CLion、VS Code 或终端均可；使用 MSVC 时，需要从 Developer PowerShell/Developer Command Prompt 启动构建，确保 `cl.exe` 在 PATH 中。使用 MinGW 时确保 `g++.exe` 在 PATH 中。

### 验证

```powershell
.\dist\EAgentX-tf.exe --selftest
```

### 打包源码

源码包不携带由本机工具链生成的 `assets\tf.exe`，防止旧 PE 文件混入发布；构建时会从 `vendor\tf` 自动生成并校验。需要制作干净源码包时：

```powershell
python .\tools\package_source.py
```

默认输出到 `dist\EAgentX-tf-source.zip`；会保留技能资源和文档图片，并排除 IDE 状态、构建缓存、测试二进制和日志。

当前版本包含 44 项离线自检；提示词构建检查还会验证内置提示词、中文/英文自定义提示词均明确限制工作目录授权范围，具体通过情况以 Windows 环境实际运行输出为准，其中包含内嵌 tf 版本、长内容写入、局部改写、非法模式保护、行数语义和提示词规范注入等检查。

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

用户**不需要**单独安装或下载。宿主按内嵌资源 SHA-256 检查版本；首次启动释放到该目录，后续版本变化时用同目录临时文件校验后原子替换。

---

## 模型怎么写 tf_write

### 语法

```text
```tf_write path="D:\Projects\My App\README.md" mode=overwrite
（这里就是文件内容，原样写入，不做任何转义）
```
```

| 参数 | 必填 | 默认 | 说明 |
|---|---|---|---|
| `path=` | 是 | — | 目标文件路径；推荐绝对路径。宿主 tf_write 会创建缺失的父目录 |
| `mode=` | 否 | `append` | `append` 追加到末尾；`overwrite` 覆盖整个文件 |

### 示例一：追加

```
```tf_write path="D:\proj\notes.txt"
第一行
第二行
```
```

### 示例二：覆盖

```
```tf_write path="D:\proj\app.py" mode=overwrite
def main():
    print("hello")

if __name__ == "__main__":
    main()
```
```

### 示例三：写 HTML（含各种危险字符也没事）

```
```tf_write path="D:\proj\page.html" mode=overwrite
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
| `& $TF mkdir <目录>` | 创建末级目录；需要创建多级父目录时加 `--parents` |
| `& $TF create -f <文件> --parents` | 建空文件（幂等；`--parents` 创建父目录） |
| `& $TF count -f <文件>` | 输出行数 |
| `& $TF read -f <文件> -n <行> -m <数>` | 读若干行 |
| `& $TF append -f <文件> --from <内容文件>` | 从文件追加；目标文件不存在时自动创建 |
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
│   ├── eagent_prompt.txt    EAgent 工具提示词骨架
│   ├── tf_prompt.txt        tf 1.5.1 唯一命令/策略规范
│   ├── tf.exe               构建生成的内嵌 tf 1.5.1
│   ├── tf.version           版本 / 二进制哈希 / 源码指纹（构建后生成）
│   └── skill_zip.zip        26 个技能的内嵌包
├── build.ps1                一键构建 EAgentX 与内嵌 tf
├── tools\build_tf.ps1      从 vendor\tf 构建并更新 tf.exe
├── vendor\tf\             tf 1.5.1 C++17/CMake 源码与上游测试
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
│   └── SelfTest.cs              自检（44 项）
├── tests\deep\                 反射式深度验证（人设随机性 + 随机间隔）
└── tools\
    ├── build_tf.ps1           构建并校验内嵌 tf 1.5.1
    ├── package_source.py      干净源码包生成器
    └── shoot\                   进程内截图（DrawToBitmap，无需真实桌面）
```

---

## 自检与回归

```powershell
# 全量自检（44 项）
.\dist\EAgentX-tf.exe --selftest

# 只看报告文件
Get-Content .\dist\selftest.log
```

tf 相关检查覆盖：版本校验、追加自动建文件、超大输出捕获、超 4000 字符写入、局部改写、非法模式不触碰原文件、覆盖写入和提示词协议同步。

---

## 深度验证：人设随机性与发送节奏

`--selftest` 是冒烟测试；随机性这类东西只能靠统计。仓库里附了一套反射式深度验证，直接调用 exe 里真实的
`LoadPersonas` / `PickPersonaForSession` / `NextIntervalMs`，不复制逻辑、不 mock：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\deep\run.ps1
```

报告写到 `tests\deep\report.txt`。v1.0.11 的历史结果：**通过 66 项，失败 0 项**；这不是当前版本的运行结果。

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

`assets/tf.exe` 的源代码来自 [jinbilianshao99/tf](https://github.com/jinbilianshao99/tf)，当前集成版本为 **tf 1.5.1**，许可证为 MIT。

上游 C++17 源码固定收录在 `vendor/tf/`；`tools/build_tf.ps1` 负责本机编译、执行 `--version` 校验并更新 `assets/tf.exe`，`build.ps1` 和 MSBuild 项目构建会自动调用它。`assets/tf.version` 记录版本、二进制 SHA-256 和源码指纹；即使版本号不变，只要上游源码变化也会触发重建。不要手动把旧版二进制覆盖回 `assets/tf.exe`。依赖 DLL、二进制体积和哈希均以本机实际构建产物为准，不沿用 1.2.0 时期的数据。

---

## License

本仓库基于 [YaoGaoChaoLe/EAgent](https://github.com/YaoGaoChaoLe/EAgent)（GPL-3.0）重写，
按 **GPL-3.0** 发布，仅供学习交流，不提供任何担保。完整条款见 [LICENSE](LICENSE)。

内置的 `tf.exe` 为 MIT 许可，见 [tf 仓库](https://github.com/jinbilianshao99/tf)。

原作声明同样适用：EAgent 不是反代、没有第三方中转、没有逆向 DeepSeek 网页，
但**基于 CDP 自动化操控网页，同样违反了 [DeepSeek 用户协议](https://cdn.deepseek.com/policies/zh-CN/deepseek-terms-of-use.html)**，
请自行评估账号风险。
