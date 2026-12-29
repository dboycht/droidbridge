# DroidBridge 控制协议 v1

仅用于 USB ADB 授权设备。应用版本取自 `version.txt`，协议版本独立。兼容扩展只加可选字段，破坏性变更另建 `control-v2.md` 并更换套接字名。

## 建立连接

Windows 每台手机只维护一个会话。选定 USB 设备，确认状态为 device，按序执行（SERIAL 替换为该设备序列号，PORT 为第二条命令输出的十进制端口）。

```text
adb -s SERIAL shell am start -W -n io.github.dboycht.droidbridge/.MainActivity
adb -s SERIAL forward tcp:0 localabstract:droidbridge.control.v1
```

手机需已解锁并已安装应用。启动命令退出码须为 0，输出含 `Status: ok` 且不含 `Error`。Android 页面可见时开始监听同名 LocalServerSocket，只接受 adbd 的 shell 或 root 身份。Windows 连接 127.0.0.1:PORT。转发成功只表示本地端口已分配。

## 消息

双向 UTF-8 无 BOM，每行一个 JSON 对象，以 LF 结束，接收方容许 CRLF。每行含可选 CR 最多 4096 字节，不计 LF。按字节累积到 LF 后解析，允许拆包和连续多行。字段名和字符串区分大小写，忽略未知字段。每次只允许一个未完成请求。

以下四行依次为首个请求、应答、心跳请求、应答。所有示例字段必填。v 为整数 1，app 为发送方应用版本字符串，id 为本连接内从 1 递增的正整数，响应原样回显。

```jsonl
{"type":"hello","v":1,"app":"1.0.1"}
{"type":"welcome","v":1,"app":"1.0.1"}
{"type":"ping","id":1}
{"type":"pong","id":1}
```

Windows 发送 hello 后须在 3 秒内收到合法 welcome 才显示已连接。Windows 每 5 秒发一次 ping，3 秒内未收到匹配应答即断开。Android 接入后 3 秒内须收到完整 hello，之后每 15 秒内须收到完整 ping。所有计时使用单调时钟。

## 异常与关闭

Android 尽力发送一行错误后关闭。版本不符返回 `{"type":"error","code":"unsupported_version"}`，已有会话返回 `busy`，消息过长、缺字段、类型或顺序错误返回 `bad_message`（同一格式）。显式错误停止自动重试。超时、EOF 或用户断开时直接关闭，不发送结束帧。握手成功后切换手机应用保留会话，连接终止后不在后台等待新连接。

Windows 每次退出会话或建连失败都关闭套接字，并仅清理本次创建的转发：

```text
adb -s SERIAL forward --remove tcp:PORT
```

首次启动时若连接失败或 welcome 前遇到 EOF、超时，设备仍在线时分别等待 500、1000、2000 毫秒后重新建转发并握手，含首次共最多四次尝试，不重复拉起页面。已连接后断线回到待连接，重新握手须由用户发起。设备离线、撤销授权或用户取消立即停止。视频与照片不在此通道传输。
