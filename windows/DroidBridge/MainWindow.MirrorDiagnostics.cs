using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using DroidBridge.Core;

namespace DroidBridge.App;

public partial class MainWindow
{
    private MirrorDiagnosticsWindow? _mirrorDiagnosticsWindow;
    private ScrcpyProcess? _sampledMirror;
    private long _mirrorSampleAt;
    private long _mirrorVideoBytes;
    private long _mirrorControlBytes;

    private void MirrorDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (_mirrorDiagnosticsWindow is not null)
        {
            if (_mirrorDiagnosticsWindow.WindowState == WindowState.Minimized)
            {
                _mirrorDiagnosticsWindow.WindowState = WindowState.Normal;
            }

            _mirrorDiagnosticsWindow.Activate();
            return;
        }

        var window = new MirrorDiagnosticsWindow { Owner = this };
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => UpdateMirrorDiagnostics();
        window.Closed += (_, _) =>
        {
            timer.Stop();
            _mirrorDiagnosticsWindow = null;
            _sampledMirror = null;
        };
        _mirrorDiagnosticsWindow = window;
        UpdateMirrorDiagnostics();
        window.Show();
        timer.Start();
    }

    private void UpdateMirrorDiagnostics()
    {
        const string pending = "—";
        var window = _mirrorDiagnosticsWindow;
        if (window is null)
        {
            return;
        }

        var mirror = _mirror;
        if (mirror is null || mirror.HasExited)
        {
            _sampledMirror = null;
            var status = _mirrorStarting ? "正在启动" : _mirrorClosing ? "正在停止" : "投屏未开启";
            window.Update(_mirrorError ?? status, pending, pending, pending, pending, pending, pending, pending, []);
            return;
        }

        var sampledAt = Stopwatch.GetTimestamp();
        var videoBytes = mirror.InboundVideoBytes;
        var controlBytes = mirror.OutboundControlBytes;
        var videoRate = pending;
        var controlRate = pending;
        if (ReferenceEquals(mirror, _sampledMirror))
        {
            var seconds = Stopwatch.GetElapsedTime(_mirrorSampleAt, sampledAt).TotalSeconds;
            if (seconds > 0)
            {
                videoRate = $"{(videoBytes - _mirrorVideoBytes) * 8 / seconds / 1_000_000:F2} Mbps";
                controlRate = $"{(controlBytes - _mirrorControlBytes) * 8 / seconds / 1_000:F2} kbps";
            }
        }

        _sampledMirror = mirror;
        _mirrorSampleAt = sampledAt;
        _mirrorVideoBytes = videoBytes;
        _mirrorControlBytes = controlBytes;

        var sample = mirror.GetDiagnostics();
        var (viewport, perMonitorDpi) = GetMirrorViewport(mirror.WindowHandle);
        var profile = $"{mirror.Profile.DisplayName} · {(mirror.SmoothPlayback ? "40 ms 缓冲" : "零播放缓冲")}";
        var frames = sample.RenderFps is { } fps ? $"{fps} fps / 跳过 {sample.SkippedFrames} 帧" : pending;
        var size = $"{sample.AndroidSize?.ToString() ?? pending} / {sample.VideoSize?.ToString() ?? pending}";
        var statusText = sample.VideoSize is null ? "等待视频流" : "投屏中";
        if (!sample.OperationFormatKnown)
        {
            statusText += " · 当前控制格式无法识别";
        }

        window.Update(statusText, profile, videoRate, controlRate, frames, size, viewport?.ToString() ?? pending,
            DescribePixelMapping(mirror.Profile, sample, viewport, perMonitorDpi), sample.Operations);
    }

    private static string DescribePixelMapping(MirrorProfile profile, ScrcpyDiagnosticsSnapshot sample,
        MirrorPixelSize? viewport, bool perMonitorDpi)
    {
        if (sample.VideoSize is not { } video || sample.RenderSize is not { } render || viewport is not { } client)
        {
            return "等待视频尺寸与窗口";
        }

        var source = sample.AndroidSize is not { } android ? "待核对 Android 尺寸"
            : video == android || video == android.Transposed ? "原生采集"
            : "视频流尺寸与 Android 源不同";
        if (!perMonitorDpi)
        {
            return $"{source} · 当前窗口 DPI 无法验证 1:1";
        }

        if (profile.Unscaled)
        {
            return client.Width < render.Width || client.Height < render.Height
                ? $"{source} · 视频按 1:1 显示，超出窗口的部分被裁切"
                : $"{source} · 视频按 1:1 显示";
        }

        var scale = Math.Min((double)client.Width / render.Width, (double)client.Height / render.Height);
        return scale == 1 ? $"{source} · 1:1 显示" : $"{source} · 窗口缩放 {scale:P1}";
    }

    private static async Task ReadMirrorDisplaySizeAsync(
        ScrcpyProcess mirror, AdbClient adb, string serial, CancellationToken cancellationToken)
    {
        try
        {
            var result = await adb.ExecuteAsync(["-s", serial, "shell", "wm", "size"],
                TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            if (result.ExitCode == 0 && !result.TimedOut)
            {
                mirror.SetAndroidDisplaySize(result.StandardOutput);
            }
        }
        catch (AdbException)
        {
            // The stream diagnostics remain available if the Android size cannot be queried.
        }
        catch (OperationCanceledException)
        {
            // The device session ended during the query.
        }
    }

    private static (MirrorPixelSize? Size, bool PerMonitorDpi) GetMirrorViewport(nint window)
    {
        if (window == 0 || IsIconic(window))
        {
            return (null, false);
        }

        var previous = SetThreadDpiAwarenessContext(new nint(-4)); // Per-monitor aware v2.
        if (previous == 0)
        {
            return (null, false);
        }

        try
        {
            if (!GetClientRect(window, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            {
                return (null, false);
            }

            var perMonitorDpi = GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(window)) == 2;
            return (new(rect.Right - rect.Left, rect.Bottom - rect.Top), perMonitorDpi);
        }
        finally
        {
            SetThreadDpiAwarenessContext(previous);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out ClientRect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindowDpiAwarenessContext(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetAwarenessFromDpiAwarenessContext(nint context);
}
