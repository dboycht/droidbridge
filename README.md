# DroidBridge

通过一根 USB 数据线连接 Android 手机与 Windows 11 电脑。手机需开启 USB 调试并授权这台电脑。目标功能见[五阶段开发大纲](PLAN.md)。当前阶段：Windows 端已有可运行桌面端骨架（ADB 设备发现与授权状态），握手协议与其余功能待开发。

## 两端分工

| 目录 | 负责端 | 首阶段工作 |
| --- | --- | --- |
| `android/` | Mac | 用 Kotlin 建立手机端会话，响应握手 |
| `windows/` | Windows | 用 C# 和 WPF 建立桌面端，识别 ADB 设备、显示授权状态并发起握手 |
| `protocol/` | Mac 起草，双方确认 | 约定 USB 通道、握手消息和断线处理 |

两端开工前同步协作记录、拉取主分支和标签。协议变动先更新共享约定，再分别实现。提交后回报提交号及对端需要跟进的事项。

## Windows 端构建与运行

需要 .NET 9 SDK。`windows/` 下含 Core 类库、WPF 桌面端与单元测试三个工程：

```powershell
dotnet build windows\DroidBridge.sln -c Debug
dotnet test windows\DroidBridge.Core.Tests\DroidBridge.Core.Tests.csproj -c Debug --no-build
windows\DroidBridge\bin\Debug\net9.0-windows\DroidBridge.exe
```

桌面端按 `ANDROID_HOME` → `ANDROID_SDK_ROOT` → `PATH` → `%LOCALAPPDATA%\Android\Sdk` 定位 `adb.exe`；`DroidBridge.exe --version` 输出版本号。握手协议落地前，界面「发起握手」按钮保持禁用。

## 发布分工

两端共用根目录的 `version.txt`。仅在维护者明确要求时，由 Mac 端升号、创建不带 v 前缀的标签并管理 GitHub Release。Mac 提供 APK，Windows 提供桌面端和虚拟摄像头安装包。两端从同一提交构建，附件齐备并经维护者确认后由 Mac 发布。
