using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace DroidBridge.Core;

/// <summary>按 protocol/mirror-v1.md 启动 scrcpy 投屏子进程。</summary>
public static class ScrcpyLauncher
{
    public static IReadOnlyList<string> BuildArguments(
        string serial, MirrorProfile? profile = null, bool smoothPlayback = false)
    {
        var selected = profile ?? MirrorProfile.Default;
        List<string> arguments =
        [
            "--serial", serial,
            "--no-audio",
            "--video-codec=h264",
            $"--max-fps={selected.MaxFps}",
            $"--video-bit-rate={selected.VideoBitRate}",
            "--print-fps",
            "--verbosity=info",
            "--window-title=DroidBridge 投屏",
            $"--video-buffer={(smoothPlayback ? 40 : 0)}",
        ];
        if (selected.Unscaled)
        {
            arguments.AddRange(
                ["--min-size-alignment=1", "--ignore-video-encoder-constraints", "--no-downsize-on-error", "--render-fit=unscaled"]);
        }
        else
        {
            arguments.Add($"--max-size={selected.MaxSize}");
        }

        return arguments;
    }

    public static ScrcpyProcess Start(
        string scrcpyPath, string adbPath, string serial, MirrorProfile? profile = null, bool smoothPlayback = false)
    {
        if (string.IsNullOrWhiteSpace(scrcpyPath))
        {
            throw new ArgumentException("scrcpy 路径不能为空。", nameof(scrcpyPath));
        }

        if (string.IsNullOrWhiteSpace(adbPath))
        {
            throw new ArgumentException("adb 路径不能为空。", nameof(adbPath));
        }

        if (string.IsNullOrWhiteSpace(serial))
        {
            throw new ArgumentException("设备序列号不能为空。", nameof(serial));
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = scrcpyPath,
            WorkingDirectory = Path.GetDirectoryName(scrcpyPath) ?? string.Empty,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in BuildArguments(serial, profile, smoothPlayback))
        {
            startInfo.ArgumentList.Add(argument);
        }

        // scrcpy 通过 ADB 环境变量使用与握手相同的 adb 客户端；服务端来自同一发行包目录。
        startInfo.Environment["ADB"] = adbPath;

        var diagnostics = new ScrcpyDiagnostics();
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        ScrcpyTunnel? tunnel = null;
        try
        {
            tunnel = ScrcpyTunnel.Create(diagnostics.ObserveControl, diagnostics.ObserveVideo);
            startInfo.ArgumentList.Add($"--port={tunnel.AdbPort}");
            startInfo.ArgumentList.Add("--tunnel-host=127.0.0.1");
            startInfo.ArgumentList.Add($"--tunnel-port={tunnel.ListeningPort}");
            if (!process.Start())
            {
                throw new ControlException("无法启动 scrcpy 进程。");
            }

            return new ScrcpyProcess(process, tunnel, diagnostics, profile ?? MirrorProfile.Default, smoothPlayback);
        }
        catch (Win32Exception ex)
        {
            tunnel?.Dispose();
            process.Dispose();
            throw new ControlException($"无法启动 scrcpy：{ex.Message}", ex);
        }
        catch
        {
            tunnel?.Dispose();
            process.Dispose();
            throw;
        }
    }
}

/// <summary>一个由本端启动并持有的 scrcpy 子进程句柄。</summary>
public sealed class ScrcpyProcess : IDisposable
{
    private readonly Process _process;
    private readonly ScrcpyTunnel _tunnel;
    private readonly ScrcpyDiagnostics _diagnostics;
    private readonly Task<int> _exitTask;
    private readonly Task _stdoutTask;
    private readonly Task<string> _stderrTask;
    private int _disposed;

    internal ScrcpyProcess(Process process, ScrcpyTunnel tunnel, ScrcpyDiagnostics diagnostics, MirrorProfile profile, bool smoothPlayback)
    {
        _process = process;
        _tunnel = tunnel;
        _diagnostics = diagnostics;
        Profile = profile;
        SmoothPlayback = smoothPlayback;
        ProcessId = process.Id;
        _stdoutTask = ReadOutputAsync(process.StandardOutput);
        _stderrTask = ReadOutputAsync(process.StandardError);
        _exitTask = WaitForExitAsync();
    }

    public int ProcessId { get; }

    public MirrorProfile Profile { get; }

    public bool SmoothPlayback { get; }

    public long InboundVideoBytes => _tunnel.InboundVideoBytes;

    public long OutboundControlBytes => _tunnel.OutboundControlBytes;

    public ScrcpyDiagnosticsSnapshot GetDiagnostics() => _diagnostics.GetSnapshot();

    public void SetAndroidDisplaySize(string output) => _diagnostics.SetAndroidDisplaySize(output);

    public nint WindowHandle
    {
        get
        {
            try
            {
                _process.Refresh();
                return _process.MainWindowHandle;
            }
            catch (InvalidOperationException)
            {
                return 0;
            }
        }
    }

    public bool HasExited => _exitTask.IsCompleted;

    public Task<int> ExitTask => _exitTask;

    /// <summary>读取 stderr 最后一行非空文本（仅用于失败提示）。</summary>
    public async Task<string> ReadErrorSummaryAsync()
    {
        try
        {
            return await _stderrTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private async Task<int> WaitForExitAsync()
    {
        try
        {
            await _process.WaitForExitAsync().ConfigureAwait(false);
            return _process.ExitCode;
        }
        finally
        {
            _tunnel.Dispose();
        }
    }

    private async Task<string> ReadOutputAsync(StreamReader reader)
    {
        var lastLine = string.Empty;
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                _diagnostics.ObserveLog(line);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    lastLine = line.Trim();
                }
            }
        }
        catch (IOException)
        {
            // Pipes can close while scrcpy is being stopped.
        }
        catch (ObjectDisposedException)
        {
            // Process disposal can race with pipe completion.
        }

        return lastLine;
    }

    /// <summary>
    /// 关闭本次启动的投屏：先尝试关闭窗口，超时后只结束该 scrcpy 进程本身
    /// （不杀其他进程，也不停 adb 服务）。可重复调用。
    /// </summary>
    public async Task CloseAsync(TimeSpan? gracefulTimeout = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            if (!_exitTask.IsCompleted)
            {
                try
                {
                    _process.CloseMainWindow();
                }
                catch (Exception)
                {
                    // 进程可能已退出。
                }

                var timeout = gracefulTimeout ?? TimeSpan.FromMilliseconds(1200);
                var completed = await Task.WhenAny(_exitTask, Task.Delay(timeout)).ConfigureAwait(false);
                if (!ReferenceEquals(completed, _exitTask))
                {
                    Terminate();
                    await Task.WhenAny(_exitTask, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                }
            }

            await Task.WhenAny(_exitTask, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
            await Task.WhenAny(Task.WhenAll(_stdoutTask, _stderrTask), Task.Delay(300)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 关闭阶段不因单个进程状态抛错。
        }
        finally
        {
            Dispose();
        }
    }

    /// <summary>强制结束本进程（仅在启动未完成或退出兜底时使用）。</summary>
    public void Terminate()
    {
        try
        {
            if (!_exitTask.IsCompleted)
            {
                _process.Kill();
            }
        }
        catch (Exception)
        {
            // 进程已退出或句柄已释放。
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _tunnel.Dispose();
        try
        {
            _process.Dispose();
        }
        catch (Exception)
        {
            // 忽略句柄释放异常。
        }
    }
}
