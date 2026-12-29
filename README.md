# DroidBridge

通过一根 USB 数据线连接 Android 手机与 Windows 11 电脑。手机需开启 USB 调试并授权这台电脑。参阅[五阶段开发大纲](PLAN.md)和[控制协议 v1](protocol/control-v1.md)。

## 两端分工

| 目录 | 负责端 | 首阶段工作 |
| --- | --- | --- |
| `android/` | Mac | 用 Kotlin 建立手机端会话，响应握手 |
| `windows/` | Windows | 用 C# 和 WPF 建立桌面端，识别 ADB 设备、显示授权状态并发起握手 |
| `protocol/` | Mac 起草，双方确认 | 约定 USB 通道、握手消息和断线处理 |

两端开工前同步协作记录、拉取主分支和标签。协议变动先更新共享约定，再分别实现。提交后回报提交号及对端需要跟进的事项。

## Windows 端构建与运行

需要 .NET 9 SDK。`windows/` 下含 Core 类库、Media 媒体处理、VcamSource 虚拟摄像头源、WPF 桌面端与单元测试工程：

```powershell
dotnet build windows\DroidBridge.sln -c Debug
dotnet test windows\DroidBridge.Core.Tests\DroidBridge.Core.Tests.csproj -c Debug --no-build
windows\DroidBridge\bin\Debug\net9.0-windows\DroidBridge.exe
```

桌面端按 `ANDROID_HOME` → `ANDROID_SDK_ROOT` → `PATH` → `%LOCALAPPDATA%\Android\Sdk` 定位 `adb.exe`；`DroidBridge.exe --version` 输出版本号。选中已授权设备后点击「连接设备」，桌面端按[控制协议 v1](protocol/control-v1.md) 执行 `am start`、`adb forward tcp:0` 并完成 hello/welcome 与 ping/pong；「取消连接」「断开连接」会移除本次创建的转发。握手成功后点「投屏」按[投屏会话约定](protocol/mirror-v1.md) 启动 scrcpy：`scrcpy.exe` 可放在程序目录、加入 PATH，或设置环境变量 `DROIDBRIDGE_SCRCPY` 指向它；桌面端通过 `ADB` 环境变量传入同一 adb，控制会话结束时只关闭本会话启动的投屏进程。握手成功后还可点「拍照」按[照片协议 v1](protocol/photo-v1.md) 启动手机拍摄页，原图经 EXIF 方向校正后写入剪贴板并回执 `OK`/`ERROR`；取消、超时或会话断开时清理照片连接与转发。点「摄像头」（可选后置/前置，与拍照互斥）按[摄像头协议 v1](protocol/webcam-v1.md) 拉起手机拍摄页，桌面端用 ffmpeg 解码 H.264（默认 PATH 中的 `ffmpeg.exe`，可用 `DROIDBRIDGE_FFMPEG` 指定）并预览，同时经 Media Foundation 虚拟摄像头输出固定 1280×720 NV12 画面。压缩帧按序全部交给解码器；虚拟摄像头在解码线程直接发布，WPF 预览只异步显示最新帧且至多排队一个 UI 回调，不会因界面忙阻塞解码。

虚拟摄像头媒体源位于 `windows/DroidBridge.VcamSource`，需以管理员身份注册一次 COM 组件后才能被系统枚举（需要本机 .NET 9 运行时；输出目录须对本地服务可读）：

```powershell
regsvr32 windows\DroidBridge.VcamSource\bin\Release\net9.0-windows\win-x64\DroidBridge.VcamSource.comhost.dll
```

重新构建该 DLL 前需先停止虚拟摄像头并重启 `FrameServer` 服务，否则 DLL 被 Windows Camera Frame Server 占用。虚拟摄像头以会话生命周期注册，名称显示为 `DroidBridge (Windows 虚拟摄像头)`，摄像头停止或桌面端退出后自动消失。

## Android 端构建与运行

使用 JDK 21 和 Android SDK 36，设置 `JAVA_HOME`、`ANDROID_HOME`。在仓库根目录用 PowerShell 执行以下命令，将 SERIAL 换成已授权的 USB 设备序列号。macOS 将启动器换为 `./android/gradlew`。

```powershell
./android/gradlew.bat -p android :app:assembleDebug
adb -s SERIAL install -r android/app/build/outputs/apk/debug/app-debug.apk
adb -s SERIAL shell am start -W -n io.github.dboycht.droidbridge/.MainActivity
```

支持 Android 10 及以上。手机显示“已连接 Windows”后可切换应用。可从手机页面、连接通知或 Windows 端断开。Android 13 及以上可选择允许通知。应用声明 CHANGE_NETWORK_STATE 以满足 connectedDevice 前台服务的启动条件，不修改网络配置。

## USB 投屏与反控

两端保持握手后，可用 [scrcpy 官方发行包](https://github.com/Genymobile/scrcpy/releases)在独立窗口投屏。将 SERIAL 替换为握手使用的同一台 USB 设备序列号。

```powershell
scrcpy.exe --serial SERIAL --no-audio --video-codec=h264 --max-size=1920 --max-fps=60 --video-bit-rate=12M
```

左键点击或按住拖动。手动启动时请单独关闭投屏窗口，断开 DroidBridge 控制通道不会终止手动启动的进程。桌面端集成遵循[投屏会话约定](protocol/mirror-v1.md)。

## USB 拍照回传

桌面端按[照片协议 v1](protocol/photo-v1.md)发起请求。手机首次进入拍摄页需允许相机权限，预览后点“拍照并复制到电脑”。手机仅在收到电脑的成功回执后提示已复制。取消请求不会触发自动重拍。照片通过独立的 ADB 通道发送，不保存到手机相册。

## USB 摄像头

Android 发送端按[摄像头协议 v1](protocol/webcam-v1.md)接收 Windows 请求。确认镜头后在手机上点“开启前置摄像头”或“开启后置摄像头”。保持页面可见，离开页面或点“停止并退出”会释放相机。摄像头与拍照互斥，仅传输视频。目标为 1080p、30 fps，实际规格由设备协商。

Windows 应用要在摄像头列表中选择 DroidBridge，还需桌面端完成视频解码和 Media Foundation 虚拟摄像头注册。

## 发布分工

在 macOS 上使用 JDK 21、Android SDK 36 和 Build Tools 36.0.0。维护者在仓库根目录运行 `bash android/package-apk.sh /绝对路径/签名库.jks 密钥别名`，按提示输入密码。签名库保存在仓库外，升级时沿用原签名，核对输出的证书 SHA-256 指纹。调试版与正式版签名不同时无法直接覆盖，安装前请先备份应用数据。

脚本运行单测、构建 Release、签名并检查包名、版本和调试标志。APK 和同名的 `.sha256` 文件写入 `dist/android-<版本>/`。同版本目录已存在时停止，重新打包前先移走旧目录。在 Windows 上可用 `Get-FileHash -Algorithm SHA256 <APK路径>` 与校验文件比对。

两端共用根目录的 `version.txt`。仅在维护者明确要求时，由 Mac 端升号、创建不带 v 前缀的标签并管理 GitHub Release。Mac 提供 APK，Windows 提供桌面端和虚拟摄像头安装包。两端从同一提交构建，附件齐备并经维护者确认后由 Mac 发布。
