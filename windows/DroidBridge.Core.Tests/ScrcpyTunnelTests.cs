using System.Net;
using System.Net.Sockets;
using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class ScrcpyTunnelTests
{
    [Fact]
    public async Task Retries_before_handshake_then_counts_only_proper_directions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var observed = new List<byte>();
        var frames = new List<byte>();
        using var tunnel = ScrcpyTunnel.Create(bytes => observed.AddRange(bytes.ToArray()),
            bytes => frames.AddRange(bytes.ToArray()));
        Assert.NotEqual(tunnel.ListeningPort, tunnel.AdbPort);
        using var adb = new TcpListener(IPAddress.Loopback, tunnel.AdbPort);
        adb.Start();
        using (var retry = new TcpClient())
        {
            await retry.ConnectAsync(IPAddress.Loopback, tunnel.ListeningPort, token);
            (await adb.AcceptTcpClientAsync(token)).Dispose();
            await AssertClosedAsync(retry, token);
        }

        using var video = new TcpClient();
        await video.ConnectAsync(IPAddress.Loopback, tunnel.ListeningPort, token);
        using var adbVideo = await adb.AcceptTcpClientAsync(token);
        await TransferAsync(adbVideo, video, [0], token);
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, tunnel.ListeningPort, token);
        using var adbControl = await adb.AcceptTcpClientAsync(token);
        var payload = new byte[140000];
        Random.Shared.NextBytes(payload);
        await Task.WhenAll(
            TransferAsync(adbVideo, video, payload, token),
            TransferAsync(control, adbControl, [1, 2, 3], token),
            TransferAsync(adbControl, control, [4, 5], token),
            TransferAsync(video, adbVideo, [6], token));
        while (tunnel.InboundVideoBytes < payload.Length || tunnel.OutboundControlBytes < 3)
            await Task.Delay(5, token);
        Assert.Equal(payload.Length, tunnel.InboundVideoBytes);
        Assert.Equal(3, tunnel.OutboundControlBytes);
        Assert.Equal(new byte[] { 1, 2, 3 }, observed);
        Assert.Equal(payload, frames);
        tunnel.Dispose();
        await Task.WhenAll(AssertClosedAsync(video, token), AssertClosedAsync(adbVideo, token),
            AssertClosedAsync(control, token), AssertClosedAsync(adbControl, token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Video_disconnect_cancels_pending_control_accept_even_after_parser_error(bool fail)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var calls = 0;
        using var tunnel = ScrcpyTunnel.Create(onVideo: _ =>
        {
            Interlocked.Increment(ref calls);
            if (fail) throw new InvalidDataException();
        });
        using var adb = new TcpListener(IPAddress.Loopback, tunnel.AdbPort);
        adb.Start();
        using var video = new TcpClient();
        await video.ConnectAsync(IPAddress.Loopback, tunnel.ListeningPort, token);
        using var adbVideo = await adb.AcceptTcpClientAsync(token);
        await TransferAsync(adbVideo, video, [0], token);
        await TransferAsync(adbVideo, video, [1], token);
        await TransferAsync(adbVideo, video, [2], token);
        adbVideo.Dispose();
        await AssertClosedAsync(video, token);
        Assert.Equal(fail ? 1 : 2, calls);
    }

    private static async Task TransferAsync(TcpClient from, TcpClient to, byte[] data, CancellationToken token)
    {
        await from.GetStream().WriteAsync(data, token);
        var received = new byte[data.Length];
        await to.GetStream().ReadExactlyAsync(received, token);
        Assert.Equal(data, received);
    }

    private static async Task AssertClosedAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], token));
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset }) { }
    }
}
