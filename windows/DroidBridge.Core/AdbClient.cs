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

        if (result.ExitCode == 5 && string.IsNullOrWhiteSpace(result.StandardOutput) &&
            string.IsNullOrWhiteSpace(result.StandardError))
        {
            throw new AdbException("adb devices 执行失败（退出码 5，未返回输出）。若从受限工具会话启动，请从资源管理器重新打开 DroidBridge 后刷新。");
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

    /// <summary>启动手机端页面（am start -W），失败或返回 Error 时抛 AdbException。</summary>
    public Task StartActivityAsync(string serial, string component, CancellationToken cancellationToken = default) =>
        StartActivityWithExtrasAsync(serial, component, null, cancellationToken);

    /// <summary>启动手机端页面并追加 am start 参数（如 --es request ID）。</summary>
    public async Task StartActivityWithExtrasAsync(
        string serial,
        string component,
        IReadOnlyList<string>? extraArguments,
        CancellationToken cancellationToken = default)
    {
        List<string> arguments = ["-s", serial, "shell", "am", "start", "-W", "-n", component];
        if (extraArguments is not null)
        {
            arguments.AddRange(extraArguments);
        }

        var result = await ExecuteAsync(
            arguments,
            TimeSpan.FromSeconds(30),
            cancellationToken).ConfigureAwait(false);
        if (result.TimedOut)
        {
            throw new AdbException("启动手机端页面超时。");
        }

        var output = result.StandardOutput;
        if (result.ExitCode != 0 ||
            output.Contains("Error", StringComparison.Ordinal) ||
            !output.Contains("Status: ok", StringComparison.Ordinal))
        {
            throw new AdbException(FormatFailure("启动手机端页面失败", result));
        }
    }

    /// <summary>创建 tcp:0 到手机端本地套接字的转发，返回 adb 分配的本地端口。</summary>
    public async Task<int> CreateForwardAsync(string serial, string forwardSpec, CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync(
            ["-s", serial, "forward", "tcp:0", forwardSpec],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.TimedOut)
        {
            throw new AdbException("创建端口转发超时。");
        }

        if (result.ExitCode != 0)
        {
            throw new AdbException(FormatFailure("创建端口转发失败", result));
        }

        var lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var text = lines.Length > 0 ? lines[^1] : string.Empty;
        if (!int.TryParse(text, out var port) || port <= 0 || port > 65535)
        {
            throw new AdbException($"创建端口转发失败：无法解析端口（{text}）");
        }

        return port;
    }

    /// <summary>移除指定本地端口的转发。</summary>
    public async Task RemoveForwardAsync(string serial, int port, CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync(
            ["-s", serial, "forward", "--remove", $"tcp:{port}"],
            TimeSpan.FromSeconds(5),
            cancellationToken).ConfigureAwait(false);
        if (result.TimedOut)
        {
            throw new AdbException("移除端口转发超时。");
        }

        if (result.ExitCode != 0)
        {
            throw new AdbException(FormatFailure("移除端口转发失败", result));
        }
    }

    /// <summary>清理转发：失败不抛出（例如设备已离线）。</summary>
    public async Task RemoveForwardQuietlyAsync(string serial, int port, CancellationToken cancellationToken = default)
    {
        try
        {
            await RemoveForwardAsync(serial, port, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 转发可能已随设备断开被移除，清理失败不阻塞流程。
        }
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
