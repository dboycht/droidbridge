# USB 摄像头 v1

Windows 仅在控制 v1 已连接时允许用户启动摄像头。与拍照互斥，保持控制心跳。SERIAL 取握手设备，ID 每次生成 32 位小写十六进制 GUID。镜头参数 lens 为 back 或 front，切换时先结束旧请求再重新启动。

```text
adb -s SERIAL shell am start -W -n io.github.dboycht.droidbridge/.WebcamActivity --es request ID --es lens back
adb -s SERIAL forward tcp:0 localabstract:droidbridge.webcam.v1.ID
```

启动命令可追加 `--es profile balanced`。档位独立于投屏，重新启动摄像头时生效。省略、未知值或旧手机端均沿用 balanced。以下是采集与编码目标，Windows 以 H264 行为准，虚拟摄像头仍输出 1280×720 NV12、30 fps。

| profile | 用途 | 目标尺寸 | 目标 fps | 目标 Mbps |
| --- | --- | --- | --- | --- |
| economy | 省带宽 | 1280×720 | 15 | 2 |
| smooth | 轻量流畅 | 1280×720 | 30 | 4 |
| balanced | 默认 | 1920×1080 | 30 | 8 |
| detail | 高清 | 1920×1080 | 30 | 12 |

设备可协商较小画幅。长边不足 1920 时 balanced 和 detail 分别取 4 和 6 Mbps。源帧率低于输出时允许复用最新解码帧。H264 行表示目标帧率，实测帧率单独统计。

启动及首行重连沿用 [照片协议](photo-v1.md)。Android 只接受 adbd 身份。Windows 连上后逐字节读取 ASCII 行（LF 结尾，每行最多 128 字节），不能预读丢失二进制数据。

1. 手机发 `READY`，Windows 提示在手机确认。手机保持前台，用户点击开启并授权相机。等待第二行最多 120 秒。
2. 手机发 `H264 1920 1080 30`，依次为编码格式、实际宽、高和目标帧率。H264 行之前可收到 `ERROR session`、`ERROR permission`、`ERROR camera` 或 EOF，结束本次请求。
3. 随后循环读取 16 字节大端头和紧随的 payload，无分隔符。头为 uint32 长度（1 至 8388608）、uint32 标记、int64 时间戳（微秒，相对首帧）。标记位 0 为关键帧，位 1 为解码配置，位 8–9 为顺时针旋转的 90° 次数。配置包时间戳为 0，包含 Annex B SPS/PPS，送解码器但不显示。其余包各含一帧 Annex B H.264，无音频。先发配置再发关键帧，后续可重复配置。
4. Windows 按帧顺序解码，旋转后等比缩放、补黑边，向 Media Foundation 虚拟摄像头提供固定画幅 NV12。以最新已解码帧供帧，不能任意丢弃压缩参考帧。首帧前或断开后清空旧画面。
5. Windows 停止时关闭双向 socket 并移除本请求转发，无需写数据。任意 EOF、非法长度、视频连续 10 秒无数据、控制断开、用户停止或手机页面不可见均终止本次传输，释放摄像头。控制会话继续时可再启动。
