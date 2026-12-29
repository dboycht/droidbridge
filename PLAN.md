# DroidBridge 开发大纲

1. **连接与协议**：建立 Android 与 Windows 11 之间基于 USB 调试 ADB 的连接，定义设备发现、会话管理及双端通信协议。
2. **投屏与反控**：实现 scrcpy 投屏链路，将 Android 画面传至 Windows，并支持从 Windows 向 Android 发送触控与按键操作。
3. **拍照与剪贴板**：通过 CameraX 唤起 Android 相机拍照，取得原图并传输至 Windows，写入系统剪贴板供后续使用。
4. **虚拟摄像头**：基于 Media Foundation 在 Windows 注册虚拟摄像头，将 Android 摄像头画面接入 Windows 应用可选的视频源。
5. **集成与传输优化**：整合连接、投屏反控、拍照剪贴板和虚拟摄像头能力，并参考 InkBridge 取最新帧的思路优化画面传输路径。
