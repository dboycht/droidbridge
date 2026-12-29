using System.Diagnostics;
using System.ComponentModel;
using System.Text;

namespace DroidBridge.Core;

/// <summary>对 adb 命令行的一层薄封装，只暴露当前阶段需要的查询。</summary>
public class AdbClient
{
    private static readonly TimeSpan FallbackTimeout = TimeSpan.FromSeconds(15);

    public AdbClient(string adbPath, TimeSpan? defaultTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(adbPath))
        {
            throw new ArgumentException("adb 路径不能为空。", nameof(adbPath));
        }

        AdbPath = adbPath;
        DefaultTimeout = defaultTimeout ?? FallbackTimeout;
    }

    public string AdbPath { get; }

    public TimeSpan DefaultTimeout { get; }

    public async Task<IReadOnlyList<AdbDevice>> ListDevicesAsync(CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync(["devices", "-l"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.TimedOut)
        {
            throw new AdbException("adb devices 超时。");
        }

        if (result.ExitCode != 0 &&
            !result.StandardOutput.Contains("List of devices attached", StringComparison.OrdinalIgnoreCase))
        {
            throw new AdbException(FormatFailure("adb devices 执行失败", result));
        }

        return AdbDeviceParser.ParseDevices(result.StandardOutput);
    }

    public async Task<AdbVersionInfo> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync(["version"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.TimedOut)
        {
            throw new AdbException("adb version 超时。");
        }

        if (result.ExitCode != 0)
        {
            throw new AdbException(FormatFailure("adb version 执行失败", result));
        }

        var number = ParseVersionNumber(result.StandardOutput);
        return new AdbVersionInfo(number, result.StandardOutput.Trim());
    }

    public static string ParseVersionNumber(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return string.Empty;
        }

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            const string marker = "version ";
            var index = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
            {
                var tokens = line[(index + marker.Length)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length > 0)
                {
                    return tokens[0];
                }
            }
        }

        return string.Empty;
    }

    public virtual async Task<AdbCommandResult> ExecuteAsync(
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = AdbPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                throw new AdbException($"无法启动 adb：{AdbPath}");
            }
        }
        catch (Win32Exception ex)
        {
            throw new AdbException($"无法启动 adb（{AdbPath}）：{ex.Message}", ex);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var effectiveTimeout = timeout ?? DefaultTimeout;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return new AdbCommandResult(
                process.ExitCode,
                await stdoutTask.ConfigureAwait(false),
                await stderrTask.ConfigureAwait(false),
                false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            return new AdbCommandResult(-1, string.Empty, string.Empty, true);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // 进程可能已经退出，忽略清理失败。
        }
    }

    private static string FormatFailure(string prefix, AdbCommandResult result)
    {
        var detail = result.StandardError.Trim();
        if (detail.Length == 0)
        {
            detail = result.StandardOutput.Trim();
        }

        return detail.Length == 0 ? $"{prefix}（退出码 {result.ExitCode}）。" : $"{prefix}：{detail}";
    }
}
