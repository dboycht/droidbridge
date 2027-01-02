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

### Windows x64 安装与虚拟摄像头复测

桌面端「虚拟摄像头」卡片中的「安装与诊断」提供脱敏报告和管理员命令。首次安装、修复、切回上一包及卸载均需确认复制，之后从对应目录手动执行。诊断分别显示本地预览、Media Foundation 设备枚举和第三方应用实际取帧。枚举检查仅读取设备元数据。请在目标应用中确认连续非黑画面。

需要 Windows 11 x64 和系统级安装的 .NET 9 Desktop Runtime x64。投屏另需 scrcpy，手机摄像头解码另需 ffmpeg。首次安装时，把可信 ZIP 完整解压到 Program Files 下新的独立目录，例如 `$env:ProgramFiles\DroidBridge-1.0.2`。保留继承的访问权限。关闭使用摄像头的应用和 DroidBridge，再从解压目录中的 64 位管理员 PowerShell 执行所需操作。

| 操作 | 管理员命令 |
| --- | --- |
| 首次安装 | `(Start-Process .\DroidBridge.exe '--install-virtual-camera' -NoNewWindow -Wait -PassThru).ExitCode` |
| 升级、移动目录或修复 | `(Start-Process .\DroidBridge.exe '--repair-virtual-camera' -NoNewWindow -Wait -PassThru).ExitCode` |
| 从当前注册目录卸载 | `(Start-Process .\DroidBridge.exe '--uninstall-virtual-camera' -NoNewWindow -Wait -PassThru).ExitCode` |

退出码 0 表示注册变更已核对。升级时先把新包解压到不同目录，保留上一套文件，再从新目录执行修复。若要切回，关闭摄像头使用方，在旧包目录运行修复。若旧包只有媒体源且没有修复入口，可从原受保护目录按旧版说明使用系统 x64 `regsvr32.exe` 注册旧宿主。每次只运行一个注册工具。写入失败时，入口会尝试恢复原注册键值并报告结果。卸载成功后可以移走包目录。Frame Server 仍占用旧 DLL 时，等下次正常重启后再清理。

1. 在普通 PowerShell 执行 `(Start-Process .\DroidBridge.exe '--diagnose-virtual-camera' -NoNewWindow -Wait -PassThru).ExitCode`。它读取注册来源、冲突视图、x64 运行时、媒体源校验值、Frame Server 状态及共享帧头。退出码 0 表示注册、运行时和包的静态检查通过。共享帧通常只在打开摄像头后有新序号。
2. 双击 `DroidBridge.exe`，连接已授权手机，点「摄像头」，再在手机上确认开启。先确认 DroidBridge 内的预览出画。若显示「仅预览」，记录横幅的具体失败步骤和 HRESULT。
3. 保持会话开启，在 Windows 摄像头列表中选择 `DroidBridge (Windows 虚拟摄像头)`。分别用 WinRT 采集工具和要使用的应用确认有连续画面。若能枚举但画面全黑，运行诊断以确认共享帧序号在推进，再从 ETW Provider `964d4572-adb9-4f3a-8170-fcbecec27467` 查看媒体源的 `AccessDenied`、`InvalidHeader`、`NegotiatedType` 或 `SampleFailed` 事件。普通账户的 ACL 检查仅提供线索，以 Frame Server 实际读取结果为准。
4. 在 DroidBridge 停止摄像头，再刷新第三方应用的摄像头列表，确认虚拟设备消失。重开并切换前后镜头，确认设备重新可选并恢复画面。

#### 无手机的 Windows 自检

先完成媒体源安装，退出 DroidBridge。在完整解压目录的普通 PowerShell 运行下列命令。自检只采集这次创建的、名称以 `DroidBridge Self-test` 开头的会话型虚拟设备，帧由程序生成。共享帧被占用时，自检停止。自检沿用现有共享帧权限，管理员安装与实际手机链路应分别验收。

```powershell
.\Test-VirtualCamera.ps1
.\Test-VirtualCamera.ps1 | Tee-Object -FilePath .\DroidBridge-self-test.txt
```

任选一条。报告包含合成帧、IPC 序号、枚举、协商格式、实测样本率、匹配彩条和清理结果。通过要求 NV12 1280×720@30、至少两种彩条相位、三个匹配样本，以及至少 10 个样本/秒。退出码 0 表示通过，1 表示某阶段失败，2 表示超过 25 秒并进入强制结束路径。超时后刷新摄像头列表，确认临时设备消失。分享报告时无需附带图像、设备 ID 或本机路径。

## Android 端构建与运行

使用 JDK 21 和 Android SDK 36，设置 `JAVA_HOME`、`ANDROID_HOME`。在仓库根目录用 PowerShell 执行以下命令，将 SERIAL 换成已授权的 USB 设备序列号。macOS 将启动器换为 `./android/gradlew`。

```powershell
./android/gradlew.bat -p android :app:assembleDebug
adb -s SERIAL install -r android/app/build/outputs/apk/debug/app-debug.apk
adb -s SERIAL shell am start -W -n io.github.dboycht.droidbridge/.MainActivity
```

支持 Android 10 及以上。手机显示“已连接 Windows”后可切换应用。可从手机页面、连接通知或 Windows 端断开。Android 13 及以上可选择允许通知。应用声明 CHANGE_NETWORK_STATE 以满足 connectedDevice 前台服务的启动条件，不修改网络配置。

## USB 投屏与反控

两端保持握手后，可用 [scrcpy 5.2 官方发行包](https://github.com/Genymobile/scrcpy/releases/tag/v5.2)在独立窗口投屏。将 SERIAL 替换为握手使用的同一台 USB 设备序列号。

```powershell
scrcpy.exe --serial SERIAL --no-audio --video-codec=h264 --max-size=1920 --max-fps=60 --video-bit-rate=12M
```

左键点击或按住拖动。手动启动时请单独关闭投屏窗口，断开 DroidBridge 控制通道不会终止手动启动的进程。桌面端集成遵循[投屏会话约定](protocol/mirror-v1.md)。

- 要按显示器物理像素查看手机画面，在屏幕投屏一栏选「原生 1:1」再开启。视频以 Android 原生分辨率为目标，Windows 按视频帧的像素直接显示。窗口容不下的部分会被裁切。若手机编码器无法以原生尺寸启动，或需要在较小窗口看全屏，可改选「均衡」。
- 如果播放时有间歇性抖动，可以勾选「平滑播放」再重开投屏。它增加 40 ms 的播放缓冲。持续负载较高时可用「省带宽」降低分辨率、帧率和编码码率。
- 点击「调试窗口」查看每秒实际视频吞吐、控制发送速率、渲染帧率、跳帧、Android 与视频流尺寸、Windows 视口和像素映射。最近操作显示时间和类型，例如鼠标拖动、滚轮和键盘按下。静止画面可能降至 0 fps 和接近 0 Mbps。

## USB 拍照回传

桌面端按[照片协议 v1](protocol/photo-v1.md)发起请求。手机首次进入拍摄页需允许相机权限，预览后点“拍照并复制到电脑”。手机仅在收到电脑的成功回执后提示已复制。取消请求不会触发自动重拍。照片通过独立的 ADB 通道发送，不保存到手机相册。

## USB 摄像头

Android 发送端按[摄像头协议 v1](protocol/webcam-v1.md)接收 Windows 请求。确认镜头后在手机上点“开启前置摄像头”或“开启后置摄像头”。保持页面可见，离开页面或点“停止并退出”会释放相机。摄像头与拍照互斥，仅传输视频。目标为 1080p、30 fps，实际规格由设备协商。

Windows 应用要在摄像头列表中选择 DroidBridge，还需桌面端完成视频解码和 Media Foundation 虚拟摄像头注册。

## 发布分工

使用 .NET 9 SDK 从仓库根目录执行 `dotnet msbuild windows/Package.proj`，同时发布 WPF 和 x64 COM 媒体源。输出 `dist/DroidBridge-<版本>-win-x64.zip`。同名 ZIP 已存在时停止。用 `tar -tf <ZIP路径>` 核对包中有 `DroidBridge.exe`、完整的 `VcamSource/` 和该目录的五项 `SHA256SUMS` 校验清单。

在 macOS 上使用 JDK 21、Android SDK 36 和 Build Tools 36.0.0。维护者在仓库根目录运行 `bash android/package-apk.sh /绝对路径/签名库.jks 密钥别名`，按提示输入密码。签名库保存在仓库外，升级时沿用原签名，核对输出的证书 SHA-256 指纹。调试版与正式版签名不同时无法直接覆盖，安装前请先备份应用数据。

脚本运行单测、构建 Release、签名并检查包名、版本和调试标志。APK 和同名的 `.sha256` 文件写入 `dist/android-<版本>/`。同版本目录已存在时停止，重新打包前先移走旧目录。在 Windows 上可用 `Get-FileHash -Algorithm SHA256 <APK路径>` 与校验文件比对。

两端共用根目录的 `version.txt`。仅在维护者明确要求时，由 Mac 端升号、创建不带 v 前缀的标签并管理 GitHub Release。Mac 提供 APK，Windows 提供桌面端和虚拟摄像头安装包。两端从同一提交构建，附件齐备并经维护者确认后由 Mac 发布。
