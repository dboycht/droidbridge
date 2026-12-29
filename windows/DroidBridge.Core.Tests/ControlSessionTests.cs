using System.Net;
using System.Net.Sockets;
using System.Text;
using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class ControlSessionTests
{
    private sealed class Loopback : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly TcpClient _client;
        private readonly TcpClient _server;

        private Loopback(TcpListener listener, TcpClient client, TcpClient server)
        {
            _listener = listener;
            _client = client;
            _server = server;
        }

        public NetworkStream ClientStream => _client.GetStream();

        public NetworkStream ServerStream => _server.GetStream();

        public static async Task<Loopback> CreateAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            var connectTask = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var server = await listener.AcceptTcpClientAsync();
            await connectTask;
            return new Loopback(listener, client, server);
        }

        public void CloseServer()
        {
            _server.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            _listener.Stop();
            _client.Dispose();
            _server.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task WriteLineAsync(Stream stream, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    [Fact]
    public async Task Handshake_sends_hello_and_returns_welcome()
    {
        await using var pair = await Loopback.CreateAsync();
        var session = new ControlSession(pair.ClientStream, "1.0.1") { WelcomeTimeout = TimeSpan.FromSeconds(2) };
        var serverReader = new JsonLineReader(pair.ServerStream);

        var serverTask = Task.Run(async () =>
        {
            var hello = await serverReader.ReadLineAsync(CancellationToken.None);
            Assert.Equal("{\"type\":\"hello\",\"v\":1,\"app\":\"1.0.1\"}", hello);
            await WriteLineAsync(pair.ServerStream, "{\"type\":\"welcome\",\"v\":1,\"app\":\"2.0.0\"}\r");
        });

        var welcome = await session.HandshakeAsync(CancellationToken.None);

        await serverTask;
        Assert.Equal(1, welcome.Version);
        Assert.Equal("2.0.0", welcome.App);
    }

    [Fact]
    public async Task Handshake_throws_remote_error_on_busy()
    {
        await using var pair = await Loopback.CreateAsync();
        var session = new ControlSession(pair.ClientStream, "1.0.1") { WelcomeTimeout = TimeSpan.FromSeconds(2) };

        var serverTask = Task.Run(async () =>
        {
            await new JsonLineReader(pair.ServerStream).ReadLineAsync(CancellationToken.None);
            await WriteLineAsync(pair.ServerStream, "{\"type\":\"error\",\"code\":\"busy\"}");
        });

        var ex = await Assert.ThrowsAsync<ControlRemoteErrorException>(() => session.HandshakeAsync(CancellationToken.None));

        await serverTask;
        Assert.Equal("busy", ex.Code);
    }

    [Fact]
    public async Task Handshake_times_out_when_no_welcome_arrives()
    {
        await using var pair = await Loopback.CreateAsync();
        var session = new ControlSession(pair.ClientStream, "1.0.1") { WelcomeTimeout = TimeSpan.FromMilliseconds(150) };

        var ex = await Assert.ThrowsAsync<ControlTimeoutException>(() => session.HandshakeAsync(CancellationToken.None));
        Assert.Contains("welcome", ex.Message);
    }

    [Fact]
    public async Task Handshake_throws_closed_when_peer_closes_early()
    {
        await using var pair = await Loopback.CreateAsync();
        pair.CloseServer();
        var session = new ControlSession(pair.ClientStream, "1.0.1") { WelcomeTimeout = TimeSpan.FromSeconds(1) };

        await Assert.ThrowsAsync<ControlConnectionClosedException>(() => session.HandshakeAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Heartbeat_exchanges_ping_and_pong_with_incrementing_ids()
    {
        await using var pair = await Loopback.CreateAsync();
        var session = new ControlSession(pair.ClientStream, "1.0.1")
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(40),
            PongTimeout = TimeSpan.FromSeconds(1),
        };
        using var cts = new CancellationTokenSource();
        var received = new List<long>();

        var serverTask = Task.Run(async () =>
        {
            var reader = new JsonLineReader(pair.ServerStream);
            for (long id = 1; id <= 2; id++)
            {
                Assert.Equal($"{{\"type\":\"ping\",\"id\":{id}}}", await reader.ReadLineAsync(CancellationToken.None));
                await WriteLineAsync(pair.ServerStream, $"{{\"type\":\"pong\",\"id\":{id}}}");
            }
        });

        var loopTask = session.HeartbeatLoopAsync(id =>
        {
            received.Add(id);
            if (id == 2)
            {
                cts.Cancel();
            }
        }, cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loopTask);
        await serverTask;
        Assert.Equal([1L, 2L], received);
    }

    [Fact]
    public async Task Heartbeat_times_out_when_no_pong_arrives()
    {
        await using var pair = await Loopback.CreateAsync();
        var session = new ControlSession(pair.ClientStream, "1.0.1")
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(30),
            PongTimeout = TimeSpan.FromMilliseconds(150),
        };

        var ex = await Assert.ThrowsAsync<ControlTimeoutException>(() => session.HeartbeatLoopAsync(null, CancellationToken.None));
        Assert.Contains("pong", ex.Message);
    }

    [Fact]
    public async Task Heartbeat_rejects_mismatched_pong_id()
    {
        await using var pair = await Loopback.CreateAsync();
        var session = new ControlSession(pair.ClientStream, "1.0.1")
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(30),
            PongTimeout = TimeSpan.FromSeconds(1),
        };

        var serverTask = Task.Run(async () =>
        {
            await new JsonLineReader(pair.ServerStream).ReadLineAsync(CancellationToken.None);
            await WriteLineAsync(pair.ServerStream, "{\"type\":\"pong\",\"id\":99}");
        });

        var ex = await Assert.ThrowsAsync<ControlProtocolException>(() => session.HeartbeatLoopAsync(null, CancellationToken.None));
        await serverTask;
        Assert.Contains("pong id", ex.Message);
    }

    [Fact]
    public async Task Heartbeat_throws_remote_error_on_error_frame()
    {
        await using var pair = await Loopback.CreateAsync();
        var session = new ControlSession(pair.ClientStream, "1.0.1")
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(30),
            PongTimeout = TimeSpan.FromSeconds(1),
        };

        var serverTask = Task.Run(async () =>
        {
            await new JsonLineReader(pair.ServerStream).ReadLineAsync(CancellationToken.None);
            await WriteLineAsync(pair.ServerStream, "{\"type\":\"error\",\"code\":\"bad_message\"}");
        });

        var ex = await Assert.ThrowsAsync<ControlRemoteErrorException>(() => session.HeartbeatLoopAsync(null, CancellationToken.None));
        await serverTask;
        Assert.Equal("bad_message", ex.Code);
    }
}
