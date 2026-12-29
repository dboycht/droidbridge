using System.Net.Sockets;

namespace DroidBridge.Core;

/// <summary>一次已建立的控制通道会话，负责心跳与断开清理。</summary>
public sealed class ControlConnection : IDisposable
{
    private readonly AdbClient _adb;
    private readonly TcpClient _tcpClient;
    private readonly ControlSession _session;
    private int _disposed;

    internal ControlConnection(
        AdbClient adb,
        string serial,
        int localPort,
        TcpClient tcpClient,
        ControlSession session,
        WelcomeMessage welcome)
    {
        _adb = adb;
        _tcpClient = tcpClient;
        _session = session;
        Serial = serial;
        LocalPort = localPort;
        Welcome = welcome;
    }

    public string Serial { get; }

    public int LocalPort { get; }

    public WelcomeMessage Welcome { get; }

    /// <summary>按周期发送 ping 并校验 pong，直到取消或连接异常。</summary>
    public Task HeartbeatLoopAsync(Action<long>? onPong, CancellationToken cancellationToken) =>
        _session.HeartbeatLoopAsync(onPong, cancellationToken);

    /// <summary>关闭套接字并清理本次创建的端口转发（幂等）。</summary>
    public async Task DisconnectAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _tcpClient.Dispose();
        await _adb.RemoveForwardQuietlyAsync(Serial, LocalPort, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>进程退出兜底：关闭套接字并尽力异步清理转发。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _tcpClient.Dispose();
        _ = _adb.RemoveForwardQuietlyAsync(Serial, LocalPort, CancellationToken.None);
    }
}
