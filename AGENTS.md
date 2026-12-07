---
description: SeewoInkBoard WPF & PhoneCast 核心架构约束与防坑护栏
---

# SeewoInkBoard 开发防坑护栏

## 1. WPF 视觉树与布局
- **严禁对非 Visual 调用 `VisualTreeHelper`**：遍历 `LogicalTreeHelper.GetChildren` 时可能遇到 `Run`、`LineBreak` 等 `ContentElement`，调用 `VisualTreeHelper.GetChildrenCount` 前必须先判断 `parent is Visual or System.Windows.Media.Media3D.Visual3D`。
- **画布缩放严格零原点对齐**：媒体层（`CameraViewportRoot`、`PdfSingleViewportRoot`）的 `ScaleTransform` / `TranslateTransform` 必须挂在零边距全尺寸容器上且 `RenderTransformOrigin="0,0"`，并与 `InkCanvas.ZoomFactor`、`InkCanvas.CurrentPage.PanOffset` 保持同步，严禁直接挂在 `Stretch="Uniform"` 的 `Image` 上。
- **实时视频帧不得抢占画笔输入优先级**：展台/扫码实时画面帧更新严禁使用 `DispatcherPriority.Render`（高于 `Input` 会饿死画笔移动事件），必须使用 `DispatcherPriority.Background` 并在书写期间（`InkCanvas.IsDrawing`）节流帧率，确保实时画面下书写流畅不卡顿。
- **ControlTemplate Trigger**：禁止在 `ControlTemplate.Triggers` 中直接以 `ScaleTransform` 等 `Freezable` 作为 `TargetName`，应直接替换元素的 `RenderTransform` 属性。

## 2. 手机扫码投屏（PhoneCastServer.cs）
- **保留点击手势**：首次点击开启摄像头必须在点击回调内同步调用 `getUserMedia`（仅切换已有流时才延迟释放硬件）。
- **禁止阻塞开流**：严禁在 `video.play()` 前同步等待 `track.applyConstraints`，严禁开流后自动杀流探测未知副摄 `deviceId`。
- **完整重组 WebSocket 分片**：RFC 6455 大图（如 1920px 高清 JPEG）会被浏览器拆分为多帧（`FIN=0` + `opcode=0x0` 续帧），必须按 `FIN` 位完整重组并校验 JPEG EOI，绝不可把首片半截 JPEG 直接解码导致底部灰条。
- **原生无裁切 4:3 视野**：`openCameraStream` 必须使用横屏 `width > height` 约束并优先附加 `resizeMode: 'none'`，高清模式长边上限为 `1920`。
- **修改内嵌 JS 后必须校验**：提取 `<script>` 用 UTF-8 写入临时文件并运行 `node --check` 确认 0 语法错误。

## 3. 构建、发版与故障排查
- 每次修改完成后自动遵循 `.agents/skills/seewo-release-verify/SKILL.md` 流程：JS 语法校验 → 停进程 → Release 编译（0 警告 0 错误）→ 同步 `net10.0-windows` → 启动验证 → 检查 `%LOCALAPPDATA%\SeewoInkBoard\crash.log` → 提交 Git。
