# EAgentX-tf 内置文件工具集成说明

当前目标组合：EAgentX-tf 1.0.15 + 上游 tf 1.5.1。

## 1. 资源与版本策略

- `vendor/tf/` 是 tf 1.5.1 的完整 CMake/C++17 源码。
- `assets/tf_prompt.txt` 是内置文件工具的唯一提示词规范。
- `assets/eagent_prompt.txt` 只保留 EAgent 工具协议和行为规范，通过 `{{TF_GUIDE}}` 注入 tf 说明。
- `assets/tf.exe` 是构建生成物，不随源码包分发，避免把旧版 PE 误当作当前版本。
- `tools/build_tf.ps1` 从 `vendor/tf/` 构建 Windows 可执行文件，校验 `tf --version` 必须严格等于 `tf 1.5.1`，然后原子安装到 `assets/tf.exe` 并记录 SHA-256。
- `build.ps1` 与 `EAgentX-tf.csproj` 均会在嵌入资源前调用该脚本；MSBuild 在 AssignTargetPaths 前动态加入生成的资源，DesignTimeBuild 不触发本机 C++ 构建。缺少 CMake、Ninja 或 Windows C++17 工具链时构建会明确失败，不回退到旧版工具。

## 2. 运行时资源释放

`TfRunner.EnsureExe()` 将内嵌 `tf.exe` 释放到 `%APPDATA%\\EAgentX-tf\\bin\\tf.exe`。

- 以嵌入资源 SHA-256 判断是否需要更新，不使用文件大小作为版本依据。
- 新资源先写入随机 GUID 临时文件并复验 SHA-256，再原子替换。
- 目标文件正被占用时保留旧文件并报告失败，不截断已有可执行文件。
- `Available` 和自检会检查 `--version`，要求版本为 1.5.1。

## 3. tf_write 协议

标准格式：

````text
```tf_write path="绝对路径" mode=append|overwrite
文件正文
```
````

- `append`：调用 `tf append`，正文通过 stdin 发送，目标和缺失父目录由 `--parents` 创建。
- `overwrite`：宿主先创建目标父目录，取得与 tf C++ 实现相同的 `.<filename>.tf.lock` 独占侧车锁；在锁内探测目标格式、向同目录 GUID 临时文件写入完整正文，成功后通过 `ReplaceFileW`/`MoveFileExW` 原子提交。
- 覆盖时保留已有 UTF-8 BOM；换行风格按文件开头 64 KiB 样本内首个 LF 判断。样本内未发现 LF 时默认 CRLF。
- `tf_write` 的正文契约是 UTF-8。覆盖时遇到 UTF-16/UTF-32 BOM 会明确拒绝，不会静默转换；无 BOM 的 GBK 文件无法靠简单字节探测可靠识别，明确为 GBK 时使用原始 tf 命令并传入 `--encoding gbk`。二进制文件不应使用 `tf_write`。
- 只允许 `append` 与 `overwrite`，未知模式在审批和文件操作之前拒绝。

## 4. 进程与内存控制

- 启动子进程后，stdout/stderr 读取任务先并发启动，然后再发送 stdin，降低管道缓冲区互相等待形成死锁的风险。
- 每路 stdout/stderr 最多保留 256 KiB，采用头尾保留；剩余数据继续排空但不进入内存缓存。
- 回喂模型前再将最终文本限制到 12,000 字符，避免超长 `read` 输出占用会话上下文。
- 进程超时限制在 5–3,600 秒；超时后终止子进程并收集可用诊断信息。

## 5. 提示词原则

- tf 命令列表、参数范围、退出码、性能建议只维护在 `assets/tf_prompt.txt`。
- 内置和用户自定义系统提示词都注入当前 tf 规范，避免自定义提示词遗留旧版命令假设。
- 按任务选择最轻的操作：局部读取用 `read -n/-m`，小范围编辑合并成一次 `insert/replace/delete`，整文件生成用一次 `tf_write overwrite`，追加用 `append`。
- 不做重复 `stat/count`；只有成功状态或统计不明确时再验证。
- 写入失败先检查状态，禁止不判断结果就重复 append。
- 项目工作目录是默认范围；项目外访问、批量删除、系统配置变更等继续受宿主审批约束。
- 提示词不得要求模型压制安全拒绝、隐瞒能力限制或把一个项目任务扩大解释为全盘操作授权。

## 6. 验证

Windows 10/11：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\build_tf.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
.\dist\EAgentX-tf.exe --selftest
```

当前自检 44 项（包含旧自定义中文提示词的授权/清理规则回归），新增覆盖：

- tf 内嵌版本必须为 1.5.1。
- 覆盖写入保留 UTF-8 BOM 与 LF 换行。
- 覆盖写入等待并遵循 tf 侧车锁。
- stdout/stderr 输出捕获有界且保留头尾。
- 非法 `tf_write` 模式不会触碰目标文件；UTF-16 BOM 文件拒绝隐式覆盖。
- 内置与自定义提示词都包含当前 tf 协议和安全边界。

源码编辑环境若没有 Windows SDK/编译器，可进行文本、XML、资源和静态检查，但不能据此宣称 Windows PE 构建或运行时自检通过。


## 7. M4 宿主执行引擎增强（EAgentX-tf 1.0.15）

- `AgentSession` 使用 `SemaphoreSlim` 串行化任务入口；并发提交会明确失败，不会并行写入同一个对话历史。
- `PowerShellRunner` 支持取消令牌；停止按钮可触发 taskkill `/T /F` 结束 PowerShell 进程树，并与命令超时区分。
- `PowerShellRunner` 对 stdout/stderr 分别设置 128 KiB 头尾捕获窗口；其余输出继续排空但不缓存，最终回喂仍限制为 12,000 字符。
- `TfRunner.Run` 和 `TfRunner.WriteFile` 支持取消；覆盖写入在取消时清理暂存文件，不提交目标文件。
- API 模式以消息数和字符数双预算裁剪历史，保留 system、最初任务与最近对话；失败/超时/取消的未完成 user 消息会回滚。
- 发送间隔改用 `Stopwatch` 单调时钟，避免系统时间跳变造成等待不准确。
- 提示词新增项目范围扫描、上下文复用、差异化测试和验证证据要求。

新增离线自检：API 历史裁剪、会话并发保护、PowerShell 输出有界捕获、PowerShell 主动取消、tf_write 等待目标锁时取消并保持原文件。Windows 环境需通过 `--selftest` 实际运行这些子进程测试。
