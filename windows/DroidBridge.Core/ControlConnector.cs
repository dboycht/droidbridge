using System.Net;
using System.Net.Sockets;

namespace DroidBridge.Core;

public enum ControlConnectStage
{
    LaunchingActivity,
    CreatingForward,
    ConnectingSocket,
    Handshaking,
    WaitingRetry,
}

public sealed record ControlConnectProgress(int Attempt, int MaxAttempts, ControlConnectStage Stage);

/// <summary>
/// 按 protocol/control-v1.md 建立会话：检查设备 → am start 一次 → 建转发 → TCP 连接 → hello/welcome；
/// 首次连接失败按 500/1000/2000 ms 重试最多三次，且不重复拉起页面。
/// </summary>
public sealed class ControlConnector
{
    private readonly AdbClient _adb;
    private readonly ControlTiming _timing;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public ControlConnector(
        AdbClient adb,
        ControlTiming? timing = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _adb = adb;
        _timing = timing ?? new ControlTiming();
        _delay = delay ?? Task.Delay;
    }

    public async Task<ControlConnection> ConnectAsync(
        string serial,
        string appVersion,
        Action<ControlConnectProgress>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var maxAttempts = _timing.RetryDelays.Count + 1;
        onProgress?.Invoke(new ControlConnectProgress(0, maxAttempts, ControlConnectStage.LaunchingActivity));

        await EnsureDeviceAuthorizedAsync(serial, cancellationToken).ConfigureAwait(false);
        await _adb.StartActivityAsync(serial, ControlProtocol.ActivityComponent, cancellationToken).ConfigureAwait(false);

        Exception? lastError = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await EnsureDeviceAuthorizedAsync(serial, cancellationToken).ConfigureAwait(false);
            int? port = null;
            TcpClient? tcpClient = null;
            try
            {
                onProgress?.Invoke(new ControlConnectProgress(attempt, maxAttempts, ControlConnectStage.CreatingForward));
                port = await _adb.CreateForwardAsync(serial, ControlProtocol.ForwardSpec, cancellationToken)
                    .ConfigureAwait(false);

                onProgress?.Invoke(new ControlConnectProgress(attempt, maxAttempts, ControlConnectStage.ConnectingSocket));
                tcpClient = new TcpClient { NoDelay = true };
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    connectCts.CancelAfter(_timing.ConnectTimeout);
                    try
                    {
                        await tcpClient.ConnectAsync(IPAddress.Loopback, port.Value, connectCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new ControlTimeoutException("连接本机转发端口超时");
                    }
                    catch (SocketException ex)
                    {
                        throw new ControlConnectionClosedException("连接本机转发端口失败", ex);
                    }
                }

                onProgress?.Invoke(new ControlConnectProgress(attempt, maxAttempts, ControlConnectStage.Handshaking));
                var session = new ControlSession(tcpClient.GetStream(), appVersion)
                {
                    WelcomeTimeout = _timing.WelcomeTimeout,
                    HeartbeatInterval = _timing.HeartbeatInterval,
                    PongTimeout = _timing.PongTimeout,
                };
                var welcome = await session.HandshakeAsync(cancellationToken).ConfigureAwait(false);
                return new ControlConnection(_adb, serial, port.Value, tcpClient, session, welcome);
            }
            catch (OperationCanceledException)
            {
                tcpClient?.Dispose();
                if (port is int cancelledPort)
                {
                    await _adb.RemoveForwardQuietlyAsync(serial, cancelledPort, CancellationToken.None).ConfigureAwait(false);
                }

                throw;
            }
            catch (Exception ex)
            {
                tcpClient?.Dispose();
                if (port is int failedPort)
                {
                    await _adb.RemoveForwardQuietlyAsync(serial, failedPort, CancellationToken.None).ConfigureAwait(false);
                }

                lastError = ex;
                if (!IsRetryable(ex) || attempt == maxAttempts)
                {
                    break;
                }

                await EnsureDeviceAuthorizedAsync(serial, cancellationToken).ConfigureAwait(false);
                onProgress?.Invoke(new ControlConnectProgress(attempt, maxAttempts, ControlConnectStage.WaitingRetry));
                await _delay(_timing.RetryDelays[attempt - 1], cancellationToken).ConfigureAwait(false);
            }
        }

        throw lastError ?? new ControlException("连接失败");
    }

    private async Task EnsureDeviceAuthorizedAsync(string serial, CancellationToken cancellationToken)
    {
        var devices = await _adb.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
        var device = devices.FirstOrDefault(item => string.Equals(item.Serial, serial, StringComparison.Ordinal));
        if (device is null)
        {
            throw new ControlDeviceUnavailableException("设备已断开");
        }

        if (!device.IsAuthorized)
        {
            throw new ControlDeviceUnavailableException($"设备状态为 {device.RawState}，无法握手");
        }
    }

    /// <summary>welcome 前的连接失败、EOF、超时可重试；显式 error 与协议错误不重试。</summary>
    public static bool IsRetryable(Exception exception) => exception switch
    {
        ControlRemoteErrorException => false,
        ControlProtocolException => false,
        ControlDeviceUnavailableException => false,
        ControlTimeoutException => true,
        ControlConnectionClosedException => true,
        AdbException => true,
        SocketException => true,
        IOException => true,
        _ => false,
    };
}
