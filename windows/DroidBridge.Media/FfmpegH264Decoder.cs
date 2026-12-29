using System.Diagnostics;
using DroidBridge.Core;

namespace DroidBridge.Media;

/// <summary>
/// 用 ffmpeg 子进程把 Annex B H.264 帧序解码为 NV12 rawvideo 帧。
/// 只保留最新解码帧供预览/虚拟摄像头，所有压缩帧按顺序写入解码器。
/// </summary>
public sealed class FfmpegH264Decoder : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Stream _stdin;
    private readonly Stream _stdout;
    private readonly CancellationTokenSource _stopReading = new();
    private readonly Task _readTask;
    private readonly Task<string> _stderrTask;
    private readonly int _width;
    private readonly int _height;
    private int _disposed;

    public FfmpegH264Decoder(int width, int height, int fps = 30)
    {
        _width = width;
        _height = height;
        var psi = new ProcessStartInfo
        {
            FileName = ResolveFfmpegPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "error",
            "-f", "h264", "-flags", "low_delay",
            "-probesize", "32", "-analyzeduration", "0",
            "-i", "pipe:0",
            "-fps_mode", "passthrough",
            "-f", "rawvideo", "-pix_fmt", "nv12",
            "pipe:1",
        })
        {
            psi.ArgumentList.Add(argument);
        }

        _process = new Process { StartInfo = psi };
        try
        {
            if (!_process.Start())
            {
                throw new WebcamException("无法启动 ffmpeg 解码器。");
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new WebcamException($"未找到 ffmpeg 解码器：{ex.Message}（可设置 DROIDBRIDGE_FFMPEG 指定 ffmpeg.exe）", innerException: ex);
        }

        _stdin = _process.StandardInput.BaseStream;
        _stdout = _process.StandardOutput.BaseStream;
        _stderrTask = _process.StandardError.ReadToEndAsync();
        _readTask = Task.Run(ReadLoopAsync);
    }

    public int Width => _width;

    public int Height => _height;

    /// <summary>每解出一帧 NV12 触发一次（在解码读取线程上同步调用，缓冲复用）。</summary>
    public event Action<byte[], int, int>? FrameDecoded;

    /// <summary>解码进程退出或读取失败时触发。</summary>
    public event Action<string>? Faulted;

    /// <summary>写入一个 Annex B 包（配置包或单帧）。</summary>
    public async Task WritePacketAsync(byte[] payload, CancellationToken cancellationToken)
    {
        try
        {
            await _stdin.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await _stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            throw new WebcamException("写入视频解码器失败", innerException: ex);
        }
    }

    private async Task ReadLoopAsync()
    {
        var frameSize = _width * _height * 3 / 2;
        var buffer = new byte[frameSize];
        try
        {
            while (true)
            {
                var read = 0;
                while (read < frameSize)
                {
                    var n = await _stdout.ReadAsync(buffer.AsMemory(read, frameSize - read), _stopReading.Token).ConfigureAwait(false);
                    if (n == 0)
                    {
                        var error = await ReadErrorAsync().ConfigureAwait(false);
                        if (!_stopReading.IsCancellationRequested)
                        {
                            Faulted?.Invoke(string.IsNullOrEmpty(error) ? "视频解码器已退出" : $"视频解码器已退出：{error}");
                        }
                        return;
                    }

                    read += n;
                }

                _stopReading.Token.ThrowIfCancellationRequested();
                FrameDecoded?.Invoke(buffer, _width, _height);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 停止时关闭进程导致读取中断。
        }
        catch (OperationCanceledException) when (_stopReading.IsCancellationRequested) { }
    }

    private async Task<string> ReadErrorAsync()
    {
        try
        {
            var text = await _stderrTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length == 0 ? string.Empty : lines[^1];
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stopReading.Cancel();
        try
        {
            _stdin.Dispose();
        }
        catch (Exception)
        {
            // 已关闭。
        }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // 已退出。
        }

        try
        {
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 忽略等待超时。
        }

        try { _stdout.Dispose(); } catch (Exception) { }
        try
        {
            await _readTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A faulted reader has already stopped invoking frame callbacks.
        }

        try
        {
            _process.Dispose();
        }
        catch (Exception)
        {
            // 忽略句柄释放异常。
        }
        _stopReading.Dispose();
    }

    private static string ResolveFfmpegPath()
    {
        var configured = Environment.GetEnvironmentVariable("DROIDBRIDGE_FFMPEG");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim().Trim('"');
        }

        return OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
    }
}
