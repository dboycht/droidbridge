using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class ControlConnectorTests
{
    private const string Serial = "TESTSERIAL";

    private sealed class FakeAdbClient(int port) : AdbClient("fake-adb")
    {
        private readonly object _gate = new();

        public int AmStartCount;
        public List<int> CreatedForwards { get; } = [];
        public List<int> RemovedForwards { get; } = [];
        public List<string> Commands { get; } = [];
        public string DeviceState { get; set; } = "device";

        public override Task<AdbCommandResult> ExecuteAsync(
            IReadOnlyList<string> arguments,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            var args = arguments.ToArray();
            lock (_gate)
            {
                Commands.Add(string.Join(' ', args));
            }

            if (args.Length == 2 && args[0] == "devices" && args[1] == "-l")
            {
                var line = DeviceState == "absent"
                    ? "List of devices attached\n"
                    : $"List of devices attached\n{Serial} {DeviceState} model:Pixel_9 transport_id:1\n";
                return Task.FromResult(new AdbCommandResult(0, line, string.Empty, false));
            }

            if (args.Length >= 5 && args[0] == "-s" && args[1] == Serial && args[2] == "shell" &&
                args[3] == "am" && args[4] == "start")
            {
                Interlocked.Increment(ref AmStartCount);
                return Task.FromResult(new AdbCommandResult(0, "Starting: Intent\nStatus: ok\n", string.Empty, false));
            }

            if (args.Length >= 5 && args[0] == "-s" && args[1] == Serial && args[2] == "forward" && args[3] == "tcp:0")
            {
                lock (_gate)
                {
                    CreatedForwards.Add(port);
                }

                return Task.FromResult(new AdbCommandResult(0, port + "\n", string.Empty, false));
            }

            if (args.Length >= 5 && args[0] == "-s" && args[1] == Serial && args[2] == "forward" && args[3] == "--remove")
            {
                lock (_gate)
                {
                    RemovedForwards.Add(int.Parse(args[4]["tcp:".Length..]));
                }

                return Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty, false));
            }

            return Task.FromResult(new AdbCommandResult(1, string.Empty, "unexpected command", false));
        }
    }

    private sealed class PhoneSimulator : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<int, NetworkStream, Task> _handler;
        private int _connections;

        private PhoneSimulator(TcpListener listener, Func<int, NetworkStream, Task> handler)
        {
            _listener = listener;
            _handler = handler;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref _connections);

        public static PhoneSimulator Start(Func<int, NetworkStream, Task> handler)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new PhoneSimulator(listener, handler);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (Exception)
                {
                    break;
                }

                var index = Interlocked.Increment(ref _connections) - 1;
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            await _handler(index, client.GetStream());
                        }
                        catch (Exception)
                        {
                            // 连接被对端关闭是预期路径。
                        }
                    }
                });
            }
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task WriteLineAsync(Stream stream, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    private static ControlTiming FastTiming => new()
    {
        ConnectTimeout = TimeSpan.FromMilliseconds(500),
        WelcomeTimeout = TimeSpan.FromMilliseconds(500),
        HeartbeatInterval = TimeSpan.FromMilliseconds(40),
        PongTimeout = TimeSpan.FromMilliseconds(500),
        RetryDelays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(30)],
    };

    /// <summary>成功握手后循环应答 ping，直到对端关闭。</summary>
    private static async Task ServeEchoAsync(NetworkStream stream, ConcurrentQueue<string> hellos)
    {
        var reader = new JsonLineReader(stream);
        var hello = await reader.ReadLineAsync(CancellationToken.None);
        if (hello is not null)
        {
            hellos.Enqueue(hello);
        }

        await WriteLineAsync(stream, "{\"type\":\"welcome\",\"v\":1,\"app\":\"1.0.1\"}");
        while (true)
        {
            var line = await reader.ReadLineAsync(CancellationToken.None);
            if (line is null)
            {
                break;
            }

            var marker = line.IndexOf("\"id\":", StringComparison.Ordinal);
            if (marker >= 0)
            {
                var id = line[(marker + 5)..].TrimEnd('}');
                await WriteLineAsync(stream, $"{{\"type\":\"pong\",\"id\":{id}}}");
            }
        }
    }

    private sealed record ConnectorHarness(
        FakeAdbClient Adb,
        PhoneSimulator Phone,
        List<TimeSpan> Delays,
        List<ControlConnectProgress> Progress,
        ControlConnector Connector);

    private static ConnectorHarness CreateHarness(Func<int, NetworkStream, Task> handler, ControlTiming? timing = null)
    {
        var phone = PhoneSimulator.Start(handler);
        var adb = new FakeAdbClient(phone.Port);
        var delays = new List<TimeSpan>();
        var progress = new List<ControlConnectProgress>();
        var connector = new ControlConnector(
            adb,
            timing ?? FastTiming,
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });
        return new ConnectorHarness(adb, phone, delays, progress, connector);
    }

    [Fact]
    public async Task Connect_success_handshakes_and_cleans_forward_on_disconnect()
    {
        var hellos = new ConcurrentQueue<string>();
        var harness = CreateHarness((_, stream) => ServeEchoAsync(stream, hellos));
        await using var phone = harness.Phone;

        var connection = await harness.Connector.ConnectAsync(
            Serial,
            "1.0.1",
            harness.Progress.Add);

        Assert.Equal("1.0.1", connection.Welcome.App);
        Assert.Equal(1, connection.Welcome.Version);
        Assert.Equal(1, harness.Adb.AmStartCount);
        Assert.Equal([phone.Port], harness.Adb.CreatedForwards);
        Assert.Empty(harness.Adb.RemovedForwards);
        Assert.Equal(["{\"type\":\"hello\",\"v\":1,\"app\":\"1.0.1\"}"], hellos.ToArray());
        Assert.Contains(harness.Progress, p => p.Stage == ControlConnectStage.LaunchingActivity);
        Assert.Contains(harness.Progress, p => p.Stage == ControlConnectStage.Handshaking);
        Assert.Empty(harness.Delays);

        await connection.DisconnectAsync();
        Assert.Equal([phone.Port], harness.Adb.RemovedForwards);
        await connection.DisconnectAsync();
        Assert.Single(harness.Adb.RemovedForwards);
    }

    [Fact]
    public async Task Connect_then_heartbeat_receives_pong()
    {
        var hellos = new ConcurrentQueue<string>();
        var harness = CreateHarness((_, stream) => ServeEchoAsync(stream, hellos));
        await using var phone = harness.Phone;

        var connection = await harness.Connector.ConnectAsync(Serial, "1.0.1");
        using var cts = new CancellationTokenSource();
        var pongReceived = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        var loop = connection.HeartbeatLoopAsync(id =>
        {
            pongReceived.TrySetResult(id);
            cts.Cancel();
        }, cts.Token);

        var id = await pongReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
        Assert.Equal(1, id);

        await connection.DisconnectAsync();
        Assert.Equal([phone.Port], harness.Adb.RemovedForwards);
    }

    [Fact]
    public async Task Connect_retries_after_early_close_without_relaunching_activity()
    {
        var hellos = new ConcurrentQueue<string>();
        var harness = CreateHarness((index, stream) =>
        {
            if (index < 2)
            {
                return Task.CompletedTask;
            }

            return ServeEchoAsync(stream, hellos);
        });
        await using var phone = harness.Phone;

        var connection = await harness.Connector.ConnectAsync(Serial, "1.0.1", harness.Progress.Add);

        Assert.Equal("1.0.1", connection.Welcome.App);
        Assert.Equal(1, harness.Adb.AmStartCount);
        Assert.Equal(3, phone.Connections);
        Assert.Equal(3, harness.Adb.CreatedForwards.Count);
        Assert.Equal(2, harness.Adb.RemovedForwards.Count);
        Assert.Equal([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20)], harness.Delays);
        Assert.Equal(2, harness.Progress.Count(p => p.Stage == ControlConnectStage.WaitingRetry));

        await connection.DisconnectAsync();
    }

    [Fact]
    public async Task Connect_exhausts_three_retries_and_cleans_each_forward()
    {
        var harness = CreateHarness((_, _) => Task.CompletedTask);
        await using var phone = harness.Phone;

        await Assert.ThrowsAsync<ControlConnectionClosedException>(
            () => harness.Connector.ConnectAsync(Serial, "1.0.1"));

        Assert.Equal(1, harness.Adb.AmStartCount);
        Assert.Equal(4, phone.Connections);
        Assert.Equal(4, harness.Adb.CreatedForwards.Count);
        Assert.Equal(4, harness.Adb.RemovedForwards.Count);
        Assert.Equal(FastTiming.RetryDelays, harness.Delays);
    }

    [Fact]
    public async Task Connect_explicit_error_stops_without_retry()
    {
        var harness = CreateHarness(async (_, stream) =>
        {
            await new JsonLineReader(stream).ReadLineAsync(CancellationToken.None);
            await WriteLineAsync(stream, "{\"type\":\"error\",\"code\":\"busy\"}");
            await Task.Delay(200);
        });
        await using var phone = harness.Phone;

        var ex = await Assert.ThrowsAsync<ControlRemoteErrorException>(
            () => harness.Connector.ConnectAsync(Serial, "1.0.1"));

        Assert.Equal("busy", ex.Code);
        Assert.Equal(1, phone.Connections);
        Assert.Equal(1, harness.Adb.AmStartCount);
        Assert.Single(harness.Adb.CreatedForwards);
        Assert.Single(harness.Adb.RemovedForwards);
        Assert.Empty(harness.Delays);
    }

    [Fact]
    public async Task Connect_welcome_timeout_is_retried()
    {
        var hellos = new ConcurrentQueue<string>();
        var timing = FastTiming with { WelcomeTimeout = TimeSpan.FromMilliseconds(120) };
        var harness = CreateHarness(async (index, stream) =>
        {
            if (index == 0)
            {
                await new JsonLineReader(stream).ReadLineAsync(CancellationToken.None);
                await Task.Delay(300);
                return;
            }

            await ServeEchoAsync(stream, hellos);
        }, timing);
        await using var phone = harness.Phone;

        var connection = await harness.Connector.ConnectAsync(Serial, "1.0.1");

        Assert.Equal("1.0.1", connection.Welcome.App);
        Assert.Equal(2, phone.Connections);
        Assert.Single(harness.Delays);
        Assert.Equal(1, harness.Adb.AmStartCount);
        await connection.DisconnectAsync();
    }

    [Fact]
    public async Task Connect_protocol_error_is_not_retried()
    {
        var harness = CreateHarness(async (_, stream) =>
        {
            await new JsonLineReader(stream).ReadLineAsync(CancellationToken.None);
            await WriteLineAsync(stream, "{\"type\":\"welcome\",\"v\":2,\"app\":\"1.0.1\"}");
            await Task.Delay(100);
        });
        await using var phone = harness.Phone;

        await Assert.ThrowsAsync<ControlProtocolException>(() => harness.Connector.ConnectAsync(Serial, "1.0.1"));

        Assert.Equal(1, phone.Connections);
        Assert.Empty(harness.Delays);
        Assert.Single(harness.Adb.RemovedForwards);
    }

    [Fact]
    public async Task Connect_does_not_launch_or_forward_when_device_unauthorized()
    {
        var harness = CreateHarness((_, _) => Task.CompletedTask);
        await using var phone = harness.Phone;
        harness.Adb.DeviceState = "unauthorized";

        await Assert.ThrowsAsync<ControlDeviceUnavailableException>(
            () => harness.Connector.ConnectAsync(Serial, "1.0.1"));

        Assert.Equal(0, harness.Adb.AmStartCount);
        Assert.Empty(harness.Adb.CreatedForwards);
        Assert.Equal(0, phone.Connections);
    }

    [Fact]
    public async Task Connect_stops_retry_when_device_goes_offline()
    {
        var harness = CreateHarness((_, _) => Task.CompletedTask);
        await using var phone = harness.Phone;
        var adb = harness.Adb;

        // 首次连接失败后、等待重试前设备离线：下一次尝试开头检查设备时停止。
        var task = harness.Connector.ConnectAsync(Serial, "1.0.1", progress =>
        {
            harness.Progress.Add(progress);
            if (progress.Stage == ControlConnectStage.WaitingRetry)
            {
                adb.DeviceState = "offline";
            }
        });

        await Assert.ThrowsAsync<ControlDeviceUnavailableException>(() => task);
        Assert.Equal(1, phone.Connections);
        Assert.Equal(1, adb.AmStartCount);
        Assert.Single(adb.CreatedForwards);
        Assert.Single(adb.RemovedForwards);
    }
}
