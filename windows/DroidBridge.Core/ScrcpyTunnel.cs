using System.Net;
using System.Net.Sockets;

namespace DroidBridge.Core;

/// <summary>Loopback relay for one scrcpy forward session with audio disabled.</summary>
public sealed class ScrcpyTunnel : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Action<ReadOnlyMemory<byte>>? _onControl;
    private readonly Action<ReadOnlyMemory<byte>>? _onVideo;
    private long _videoBytes;
    private long _controlBytes;
    private int _disposed;

    public int ListeningPort { get; }
    public int AdbPort { get; }
    public long InboundVideoBytes => Interlocked.Read(ref _videoBytes);
    public long OutboundControlBytes => Interlocked.Read(ref _controlBytes);

    private ScrcpyTunnel(Action<ReadOnlyMemory<byte>>? onControl, Action<ReadOnlyMemory<byte>>? onVideo)
    {
        _onControl = onControl;
        _onVideo = onVideo;
        try
        {
            _listener.Start();
            ListeningPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            // adb must bind this port itself. Keep the relay bound while selecting it.
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            AdbPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        catch
        {
            _listener.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    /// <param name="onControl">Synchronous observer. The buffer is valid only during the callback.</param>
    /// <param name="onVideo">Synchronous observer after handshake. Do not retain the buffer.</param>
    public static ScrcpyTunnel Create(Action<ReadOnlyMemory<byte>>? onControl = null,
        Action<ReadOnlyMemory<byte>>? onVideo = null)
    {
        var tunnel = new ScrcpyTunnel(onControl, onVideo);
        _ = tunnel.RunAsync(tunnel._stop.Token);
        return tunnel;
    }

    private static bool IsDisconnect(Exception ex) =>
        ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException;

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var video = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                using var adbVideo = new TcpClient(AddressFamily.InterNetwork);
                try
                {
                    await adbVideo.ConnectAsync(IPAddress.Loopback, AdbPort, token).ConfigureAwait(false);
                    // adb may accept then close until the device server is ready.
                    // Only the first successful socket carries this handshake byte.
                    var dummy = new byte[1];
                    await adbVideo.GetStream().ReadExactlyAsync(dummy, token).ConfigureAwait(false);
                    await video.GetStream().WriteAsync(dummy, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsDisconnect(ex))
                {
                    continue;
                }

                using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
                var frames = RelayAsync(video, adbVideo, true, session);
                var commands = AcceptControlAsync(session);
                await Task.WhenAll(frames, commands).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception ex) when (IsDisconnect(ex)) { }
        finally
        {
            _listener.Stop();
        }
    }

    private async Task AcceptControlAsync(CancellationTokenSource session)
    {
        try
        {
            using var control = await _listener.AcceptTcpClientAsync(session.Token).ConfigureAwait(false);
            using var adbControl = new TcpClient(AddressFamily.InterNetwork);
            await adbControl.ConnectAsync(IPAddress.Loopback, AdbPort, session.Token).ConfigureAwait(false);
            _listener.Stop();
            await RelayAsync(control, adbControl, false, session).ConfigureAwait(false);
        }
        finally
        {
            session.Cancel();
        }
    }

    private Task RelayAsync(TcpClient client, TcpClient adb, bool video, CancellationTokenSource session)
    {
        client.NoDelay = adb.NoDelay = true;
        var local = client.GetStream();
        var remote = adb.GetStream();
        return Task.WhenAll(
            PumpAsync(remote, local, video ? Counter.Video : Counter.None, session),
            PumpAsync(local, remote, video ? Counter.None : Counter.Control, session)
        );
    }

    private enum Counter { None, Video, Control }

    private async Task PumpAsync(NetworkStream source, NetworkStream destination, Counter counter,
        CancellationTokenSource session)
    {
        var buffer = new byte[counter == Counter.Video ? 65536 : 8192];
        var observer = counter switch
        {
            Counter.Video => _onVideo,
            Counter.Control => _onControl,
            _ => null,
        };
        try
        {
            while (true)
            {
                int count = await source.ReadAsync(buffer, session.Token).ConfigureAwait(false);
                if (count == 0) return;
                await destination.WriteAsync(buffer.AsMemory(0, count), session.Token).ConfigureAwait(false);
                if (observer is not null)
                {
                    // Disable a failing diagnostic parser without interrupting mirroring.
                    try { observer(buffer.AsMemory(0, count)); }
                    catch (Exception) { observer = null; }
                }
                if (counter == Counter.Video) Interlocked.Add(ref _videoBytes, count);
                if (counter == Counter.Control) Interlocked.Add(ref _controlBytes, count);
            }
        }
        finally
        {
            session.Cancel();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _stop.Dispose();
    }
}
