# USB 拍照回传 v1

Windows 仅在控制 v1 已连接时允许拍照，每台设备一次一个请求。保持原心跳和投屏。每次生成新的 ID（GUID 的 N 格式，32 位小写十六进制），替换下面两处 ID。SERIAL 与握手相同。

```text
adb -s SERIAL shell am start -W -n io.github.dboycht.droidbridge/.PhotoActivity --es request ID
adb -s SERIAL forward tcp:0 localabstract:droidbridge.photo.v1.ID
```

启动判定同控制协议。连接 127.0.0.1 上刚分配的端口，首行前遇到连接失败或 EOF 可每 300 ms 重连同一端口，最长 5 秒，不重复拉起。首行超时 5 秒。所有文本为 ASCII，以单个 LF 结束，每行最多 128 字节。一次连接只传一张照片。

1. Android 发送 `READY` 行，手机请求相机权限并显示预览。等待用户按快门，最长 120 秒。
2. Android 发送 `JPEG 123456` 行（数字替换为十进制字节数，1 至 67108864），紧跟指定长度的 JPEG 原始字节，无结束符。Windows 必须精确读取，避免文本读取器预读丢失二进制数据。传输超时 30 秒。
3. Windows 解码并按 EXIF 校正方向，在 STA 线程写入可粘贴的图片。仅成功后回写 `OK` 行，失败回写 `ERROR` 行。手机等待回执最多 10 秒，提示结果并关闭。无需自动粘贴或永久保存。
4. JPEG 头之前 Android 可用 `CANCEL` 或 `ERROR permission`、`ERROR camera`、`ERROR size`、`ERROR session` 行结束。取消、超时、控制断开、帧错误或 EOF 均终止本次请求，保留原剪贴板（若尚未写入）。不得自动重拍。

Windows 在所有退出路径关闭照片连接并移除本次照片转发，不影响控制或投屏。Android 仅接受 adbd 身份，拍摄须用户点按，照片不写入相册。
