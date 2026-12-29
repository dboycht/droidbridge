# 第三方组件与许可

本项目 Windows 端使用或改编了以下第三方组件；各组件的许可与版权归原作者所有。

## DroidBridge.VcamSource（改编自 VCamNetSample）

- 来源：https://github.com/smourier/VCamNetSample （`VCamNetSampleSource`）
- 许可：MIT License
- Copyright (c) 2024-2026 Simon Mourier
- 用途：Media Foundation 虚拟摄像头媒体源框架；本项目改为从共享帧文件读取固定 1280×720 NV12 帧。

MIT License 摘要：

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED.

## DirectN / DirectNCore

- 来源：https://github.com/smourier/DirectN
- 许可：MIT License
- Copyright (c) Simon Mourier
- 用途：Windows 端通过 NuGet 包 `DirectNCore` 调用 Media Foundation 与虚拟摄像头 API。

## scrcpy（运行时使用，不随仓库分发）

- 来源：https://github.com/Genymobile/scrcpy
- 许可：Apache License 2.0
- 用途：投屏；由用户另装官方发行包，桌面端仅按 `protocol/mirror-v1.md` 启动本机 `scrcpy.exe`。

## FFmpeg（运行时使用，不随仓库分发）

- 来源：https://ffmpeg.org/
- 许可：依发行版而定（LGPL/GPL）
- 用途：桌面端通过 `ffmpeg.exe` 子进程解码 H.264 为 NV12；由用户另装，可用 `DROIDBRIDGE_FFMPEG` 指定路径。
