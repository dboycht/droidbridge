using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using DirectN;

namespace DroidBridge.Media;

public static class VirtualCameraSmokeTest
{
    private const uint FirstVideoStream = 0xFFFFFFFC;

    public static int Run(TextWriter report)
    {
        var phase = "桌面端占用检查";
        var passed = false;
        var cleanupPassed = true;
        VirtualCameraFrameWriter? writer = null;
        using var host = new VirtualCameraHost();
        using var producerStop = new CancellationTokenSource();
        Task? producer = null;
        string? link = null;
        try
        {
            VirtualCameraSetup.CheckDesktopClosed();
            phase = "注册检查";
            VirtualCameraSetup.CheckPlatform();
            VirtualCameraHost.CheckSourceRegistration();
            phase = "共享帧独占写入";
            writer = VirtualCameraFrameWriter.CreateForSmokeTest();
            var frame = new byte[Nv12Canvas.FrameBytes];
            phase = "合成彩条与共享帧";
            VirtualCameraTestPattern.Fill(frame, 0);
            if (VirtualCameraTestPattern.Identify(frame) != 0)
            {
                throw new InvalidDataException("Synthetic pattern mismatch.");
            }
            writer.Publish(frame);
            var first = CheckSharedFrame(0);
            VirtualCameraTestPattern.Fill(frame, 1);
            writer.Publish(frame);
            if (CheckSharedFrame(1) <= first)
            {
                throw new InvalidDataException("Shared sequence did not advance.");
            }
            report.WriteLine("合成彩条与 IPC：通过，两次独立读取均匹配，提交序号递增。");

            phase = "临时虚拟摄像头启动";
            host.Start("DroidBridge Self-test " + Guid.NewGuid().ToString("N"));
            link = host.DeviceLink;
            if (string.IsNullOrEmpty(link))
            {
                throw new InvalidDataException("Missing test device identity.");
            }

            phase = "设备枚举";
            WaitForEnumeration(link, present: true);
            report.WriteLine("设备枚举：找到本次自检创建的虚拟设备。");
            producer = Task.Run(() => PublishPatternAsync(writer, frame, producerStop.Token));
            phase = "Media Foundation 取帧";
            report.WriteLine("正在通过 Media Foundation 读取测试样本…");
            report.Flush();
            var result = Capture(link, report, ref cleanupPassed);
            report.WriteLine($"取帧：{result.Samples} 个样本，{result.Fps:F1} 样本/秒，" +
                $"匹配合成彩条 {result.Matched} 个，匹配相位 {result.Phases} 种，采样行全黑 {result.Black} 个。");
            passed = result.Phases >= 2 && result.Matched >= 3 && result.Fps >= 10;
            if (!passed)
            {
                report.WriteLine("取帧未通过：动态彩条不足或样本率低于 10 fps。若画面全黑，请核对 Frame Server 对共享帧的读取权限。");
            }
        }
        catch (Exception ex)
        {
            var failureStage = ex is VirtualCameraActivationException activation ? activation.Stage : phase;
            ReportFailure(report, failureStage, ex);
        }
        finally
        {
            producerStop.Cancel();
            cleanupPassed &= Cleanup(report, "停止合成写端", () => producer?.GetAwaiter().GetResult());
            if (writer is not null)
            {
                cleanupPassed &= Cleanup(report, "清除共享帧", () =>
                {
                    writer.Clear();
                    CheckSharedFrame(-1);
                });
            }
            cleanupPassed &= Cleanup(report, "停止临时虚拟设备", host.StopAndCheck);
            if (link is not null)
            {
                cleanupPassed &= Cleanup(report, "复核设备消失", () => WaitForEnumeration(link, present: false));
            }
            writer?.Dispose();
        }

        report.WriteLine($"自检结果：{(passed && cleanupPassed ? "通过" : "失败")}。清理：{(cleanupPassed ? "已完成" : "需要复查")}。");
        return passed && cleanupPassed ? 0 : 1;
    }

    private static async Task PublishPatternAsync(VirtualCameraFrameWriter writer, byte[] frame, CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000.0 / 30));
        var index = 6;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
            {
                VirtualCameraTestPattern.Fill(frame, index++ / 6 % 8);
                writer.Publish(frame);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private static long CheckSharedFrame(int pattern)
    {
        using var file = new FileStream(VirtualCameraFrameWriter.FrameFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Span<byte> header = stackalloc byte[24];
        file.ReadExactly(header);
        var before = VirtualCameraDiagnostics.ParseSequence(header, file.Length);
        var row = new byte[Nv12Canvas.Width];
        file.Position = VirtualCameraFrameWriter.HeaderBytes;
        file.ReadExactly(row);
        file.Position = VirtualCameraFrameWriter.HeaderBytes + Nv12Canvas.Width * Nv12Canvas.Height;
        var uv = file.ReadByte();
        file.Position = 0;
        file.ReadExactly(header);
        if (before <= 0 || before % 2 != 0 || before != VirtualCameraDiagnostics.ParseSequence(header, file.Length) ||
            (pattern < 0 ? !Array.TrueForAll(row, value => value == 16) || uv != 128
                : VirtualCameraTestPattern.Identify(row) != pattern))
        {
            throw new InvalidDataException("Shared frame mismatch.");
        }
        return before;
    }

    private static void WaitForEnumeration(string link, bool present)
    {
        var deadline = Stopwatch.StartNew();
        do
        {
            if (VirtualCameraHost.CheckSystemEnumeration(link) == present)
            {
                return;
            }
            Thread.Sleep(150);
        }
        while (deadline.Elapsed < TimeSpan.FromSeconds(3));
        throw new TimeoutException();
    }

    private static unsafe (int Samples, int Matched, int Phases, int Black, double Fps) Capture(
        string link, TextWriter report, ref bool cleanupPassed)
    {
        MFFunctions.MFStartup();
        try
        {
            using var attributes = MFFunctions.MFCreateAttributes(2);
            attributes.Object.SetGUID(MFConstants.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE,
                MFConstants.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID).ThrowOnError();
            attributes.Object.SetString(MFConstants.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK, link).ThrowOnError();
            Functions.MFCreateDeviceSource(attributes.Object, out var source).ThrowOnError();
            using var sourceHandle = new ComObject<IMFMediaSource>(source);
            try
            {
                using var options = MFFunctions.MFCreateAttributes(2);
                options.Object.SetUINT32(MFConstants.MF_READWRITE_DISABLE_CONVERTERS, 1).ThrowOnError();
                options.Object.SetUINT32(MFConstants.MF_SOURCE_READER_DISCONNECT_MEDIASOURCE_ON_SHUTDOWN, 1).ThrowOnError();
                Functions.MFCreateSourceReaderFromMediaSource(source, options.Object, out var reader).ThrowOnError();
                using var readerHandle = new ComObject<IMFSourceReader>(reader);
                reader.GetNativeMediaType(FirstVideoStream, 0, out var native).ThrowOnError();
                using var nativeHandle = new ComObject<IMFMediaType>(native);
                reader.SetCurrentMediaType(FirstVideoStream, 0, native).ThrowOnError();
                var rate = CheckFormat(reader);
                report.WriteLine($"协商格式：NV12 1280×720，标称 {rate}。");

                var elapsed = Stopwatch.StartNew();
                var measureFrom = TimeSpan.Zero;
                var samples = 0;
                var matched = 0;
                var black = 0;
                var phases = new HashSet<int>();
                var row = new byte[Nv12Canvas.Width];
                while (elapsed.Elapsed - measureFrom < TimeSpan.FromSeconds(2))
                {
                    uint flags = 0;
                    reader.ReadSample(FirstVideoStream, 0, 0, (nint)(&flags), 0, out var sample).ThrowOnError();
                    using var sampleHandle = sample is null ? null : new ComObject<IMFSample>(sample);
                    if ((flags & 3) != 0)
                    {
                        throw new InvalidDataException($"Unexpected sample flags {flags}.");
                    }
                    if ((flags & 0x20) != 0)
                    {
                        CheckFormat(reader);
                    }
                    if (sample is not null)
                    {
                        if (samples++ == 0)
                        {
                            measureFrom = elapsed.Elapsed;
                        }
                        sample.ConvertToContiguousBuffer(out var buffer).ThrowOnError();
                        using var bufferHandle = new ComObject<IMFMediaBuffer>(buffer);
                        bufferHandle.WithLock((pointer, _, length) =>
                        {
                            if (length < Nv12Canvas.FrameBytes)
                            {
                                throw new InvalidDataException("Sample buffer too short.");
                            }
                            Marshal.Copy(pointer, row, 0, row.Length);
                        });
                        var pattern = VirtualCameraTestPattern.Identify(row);
                        if (pattern >= 0)
                        {
                            matched++;
                            phases.Add(pattern);
                        }
                        if (Array.TrueForAll(row, value => value <= 20))
                        {
                            black++;
                        }
                    }
                    Thread.Sleep(16);
                }
                return (samples, matched, phases.Count, black, samples / (elapsed.Elapsed - measureFrom).TotalSeconds);
            }
            finally
            {
                cleanupPassed &= Cleanup(report, "关闭 Media Foundation 媒体源", () => source.Shutdown().ThrowOnError());
            }
        }
        finally { MFFunctions.MFShutdown(); }
    }

    private static string CheckFormat(IMFSourceReader reader)
    {
        reader.GetCurrentMediaType(FirstVideoStream, out var current).ThrowOnError();
        using var currentHandle = new ComObject<IMFMediaType>(current);
        current.GetGUID(MFConstants.MF_MT_SUBTYPE, out var subtype).ThrowOnError();
        current.GetUINT64(MFConstants.MF_MT_FRAME_SIZE, out var size).ThrowOnError();
        current.GetUINT64(MFConstants.MF_MT_FRAME_RATE, out var rate).ThrowOnError();
        if (subtype != MFConstants.MFVideoFormat_NV12 || size >> 32 != Nv12Canvas.Width ||
            (uint)size != Nv12Canvas.Height || (uint)rate == 0 || rate >> 32 != 30UL * (uint)rate)
        {
            throw new InvalidDataException("Unexpected media type.");
        }
        return $"{rate >> 32}/{(uint)rate} fps";
    }

    private static bool Cleanup(TextWriter report, string phase, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex)
        {
            ReportFailure(report, phase, ex);
            return false;
        }
    }

    private static void ReportFailure(TextWriter report, string stage, Exception error)
    {
        var hr = error.GetBaseException().HResult;
        var hint = unchecked((uint)hr) switch
        {
            0x80070020 or 0x80070021 => "请先停止并退出正在使用共享帧的 DroidBridge，再重试。",
            0x80070005 => "请核对 Windows 相机隐私设置与共享帧读取权限。",
            0x80040154 => "请先使用安装与诊断检查媒体源 COM 注册。",
            _ when error is TimeoutException => "等待设备枚举状态超时。",
            _ when stage == "桌面端占用检查" => "请先退出其他 DroidBridge 实例。",
            _ when stage == "注册检查" => "请先使用安装与诊断检查媒体源 COM 注册。",
            _ => string.Empty,
        };
        report.WriteLine($"{stage}失败（HRESULT 0x{hr:X8}）。{hint}");
    }
}
