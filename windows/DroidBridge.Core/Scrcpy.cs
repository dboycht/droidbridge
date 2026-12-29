using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace DroidBridge.Core;

/// <summary>按 protocol/mirror-v1.md 启动 scrcpy 投屏子进程。</summary>
public static class ScrcpyLauncher
{
    public static IReadOnlyList<string> BuildArguments(string serial, MirrorProfile? profile = null)
    {
        var selected = profile ?? MirrorProfile.Default;
        return
        [
            "--serial", serial,
            "--no-audio",
            "--video-codec=h264",
            $"--max-size={selected.MaxSize}",
            $"--max-fps={selected.MaxFps}",
            $"--video-bit-rate={selected.VideoBitRate}",
        ];
    }

    public static ScrcpyProcess Start(string scrcpyPath, string adbPath, string serial, MirrorProfile? profile = null)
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
        foreach (var argument in BuildArguments(serial, profile))
        {
            startInfo.ArgumentList.Add(argument);
        }

        // scrcpy 通过 ADB 环境变量使用与握手相同的 adb 客户端；服务端来自同一发行包目录。
        startInfo.Environment["ADB"] = adbPath;

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                throw new ControlException("无法启动 scrcpy 进程。");
            }
        }
        catch (Win32Exception ex)
        {
            process.Dispose();
            throw new ControlException($"无法启动 scrcpy：{ex.Message}", ex);
        }
        catch
        {
            process.Dispose();
            throw;
        }

        return new ScrcpyProcess(process);
    }
}

/// <summary>一个由本端启动并持有的 scrcpy 子进程句柄。</summary>
public sealed class ScrcpyProcess : IDisposable
{
    private readonly Process _process;
    private readonly Task<int> _exitTask;
    private readonly Task<string> _stdoutTask;
    private readonly Task<string> _stderrTask;
    private int _disposed;

    internal ScrcpyProcess(Process process)
    {
        _process = process;
        ProcessId = process.Id;
        _stdoutTask = process.StandardOutput.ReadToEndAsync();
        _stderrTask = process.StandardError.ReadToEndAsync();
        _exitTask = Task.Run(async () =>
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        });
    }

    public int ProcessId { get; }

    public bool HasExited => _exitTask.IsCompleted;

    public Task<int> ExitTask => _exitTask;

    /// <summary>读取 stderr 最后一行非空文本（仅用于失败提示）。</summary>
    public async Task<string> ReadErrorSummaryAsync()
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
