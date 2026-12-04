# EAgentX-tf 内置 tf 更新记录

## 当前集成版本：tf 1.5.1（EAgentX-tf 1.0.14）

EAgentX-tf 当前内置 tf 与上游 `jinbilianshao99/tf` 的 **1.5.1** 源码保持同步，完整源码位于 `vendor/tf/`。本仓库不再把手工复制的旧 `tf.exe` 作为唯一来源；构建会从源码生成 Windows 可执行文件、执行 `tf --version` 校验，并更新 `assets/tf.exe`。

### tf 1.5.1 能力同步

- 文件与目录：`mkdir`、`create`、`count`、`stat`、`read`、`append`、`insert`、`replace`、`delete`。
- 编码和换行：UTF-8 / GBK、严格编码转换、BOM keep/add/strip、EOL keep/CRLF/LF。
- 安全控制：文件锁、原子重写、备份、dry-run、锁等待超时、同文件追加保护。
- 边界保护：整数溢出检查、BOM 短读取、单行长度限制、管道分片、CRLF/EOF 语义。
- 输出控制：quiet、verbose、行数/字节数统计、稳定退出码。

详细参数与性能策略以 `assets/tf_prompt.txt` 为唯一提示词来源，以 `vendor/tf/使用手册.md` 为完整命令手册。提示词不再维护另一份独立命令表。

### EAgentX 集成改进

1. `TfRunner` 按内嵌资源 SHA-256 校验释放文件；更新采用随机临时文件、校验和原子替换，不再只比较文件大小。
2. 子进程启动后先并行排空 stdout/stderr，再异步写 stdin，降低大输入/大输出时的管道死锁风险。
3. stdout/stderr 分别限额捕获，保留输出头尾，避免大文件读取把宿主内存无限撑大；超出部分仍会完整排空但不全部缓存。
4. `tf_write mode=overwrite` 复用 tf 原生侧车锁，在锁内探测 UTF-8 BOM/CRLF/LF 格式，再于同目录写临时文件并原子替换；失败不会先清空原文件。
5. `mode` 只接受 `append` / `overwrite`；未知模式在审批和写入前被拒绝。
6. 内置与自定义系统提示词都注入同一份 tf 1.5.1 规范；扩展 GUI 工具关闭时，PowerShell 和 tf_write 仍然可用。
7. `CountTfLines` 与 tf 的 LF 行计数规则一致，孤立 CR 不再被误当作换行符丢弃。
8. `tf_write` 内容契约明确为 UTF-8；已知 GBK 文件需走原始 tf 命令并显式给出 `--encoding gbk`。
9. 新增覆盖格式保留与侧车锁互操作回归测试。
10. 重构 EAgent 系统提示词：不再要求压制安全拒绝、不再默认访问全盘、不再强制等待用户选择方案；改为按授权范围自主执行并在关键歧义时提问。

### 构建和更新

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\build_tf.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
.\dist\EAgentX-tf.exe --selftest
```

需要 CMake 3.21+、Ninja 和 Windows C++17 工具链（MSVC 或 MinGW-w64）。构建脚本会校验生成文件必须输出 `tf 1.5.1`，否则停止发布。

## 历史版本：tf 1.2.0

以下是早期集成记录，保留作历史参考；其中体积、SHA-256 和依赖信息仅对应当时的 1.2.0 二进制，不代表当前版本。

- 新增 `stat` 命令。
- `append` 目标不存在时自动创建。
- 修复 `--parents` 在目标目录不存在时的锁文件创建顺序。
