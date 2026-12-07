---
name: seewo-release-verify
description: >-
  Use when building, deploying, smoke-testing, or troubleshooting SeewoInkBoard
  after code changes to ensure zero warnings, synced Release binaries, valid
  embedded PhoneCast JS, and clean runtime launch without crash.log errors.
---

# SeewoInkBoard 打包发版与回归检查

## 执行步骤

1. **内嵌 JS 语法检查（若修改了 `Services/PhoneCastServer.cs`）**：
   以 UTF-8 读取 `Services/PhoneCastServer.cs`，提取 `<script>...</script>` 写入临时文件并执行 `node --check`，确保退出码为 `0` 后删除临时文件。
2. **停止旧进程并构建 Release**：
   ```powershell
   Stop-Process -Name SeewoInkBoard -Force -ErrorAction SilentlyContinue
   Start-Sleep -Milliseconds 300
   dotnet build -c Release --nologo
   ```
   必须确认输出为 **0 个警告、0 个错误**。
3. **同步双输出目录并启动校验**：
   将 `bin\Release\net10.0-windows10.0.19041.0\*` 覆盖复制到 `bin\Release\net10.0-windows\`，启动 `bin\Release\net10.0-windows\SeewoInkBoard.exe`，等待 2 秒后校验 `HasExited=False`。
4. **崩溃日志核查**：
   若出现功能点不开或静默异常，第一时间检查 `%LOCALAPPDATA%\SeewoInkBoard\crash.log` 末尾堆栈，严禁盲猜。
5. **提交 Git**：
   确认 `git status -s` 仅包含本次预期改动文件后提交。
