using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class WebcamClientTests
{
    private const string Serial = "TESTSERIAL";

    private sealed class FakeAdbClient(int port) : AdbClient("fake-adb")
    {
        public List<string> Commands { get; } = [];
        public List<string> ForwardSpecs { get; } = [];
        public List<int> RemovedForwards { get; } = [];
        public string? LastRequestId { get; private set; }
        public string? LastLens { get; private set; }
        public string? LastProfile { get; private set; }
        public bool AmStartFails { get; set; }

        public override Task<AdbCommandResult> ExecuteAsync(
            IReadOnlyList<string> arguments,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            var args = arguments.ToArray();
            lock (Commands)
            {
                Commands.Add(string.Join(' ', args));
            }

            if (args.Length >= 6 && args[0] == "-s" && args[1] == Serial && args[2] == "shell" && args[3] == "am")
            {
                if (AmStartFails)
                {
                    return Task.FromResult(new AdbCommandResult(1, string.Empty, "Error: Activity class does not exist", false));
                }

                var requestIndex = Array.IndexOf(args, "request");
                if (requestIndex >= 0 && requestIndex + 1 < args.Length)
                {
                    LastRequestId = args[requestIndex + 1];
                }

                var lensIndex = Array.IndexOf(args, "lens");
                if (lensIndex >= 0 && lensIndex + 1 < args.Length)
                {
                    LastLens = args[lensIndex + 1];
                }

                var profileIndex = Array.IndexOf(args, "profile");
                if (profileIndex >= 0 && profileIndex + 1 < args.Length)
                {
                    LastProfile = args[profileIndex + 1];
                }

                return Task.FromResult(new AdbCommandResult(0, "Starting: Intent\nStatus: ok\n", string.Empty, false));
            }

            if (args.Length >= 5 && args[0] == "-s" && args[1] == Serial && args[2] == "forward" && args[3] == "tcp:0")
            {
                lock (Commands)
                {
                    ForwardSpecs.Add(args[4]);
                }

                return Task.FromResult(new AdbCommandResult(0, port + "\n", string.Empty, false));
            }

            if (args.Length >= 5 && args[0] == "-s" && args[1] == Serial && args[2] == "forward" && args[3] == "--remove")
            {
                lock (Commands)
                {
                    RemovedForwards.Add(int.Parse(args[4]["tcp:".Length..]));
                }

                return Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty, false));
            }

            return Task.FromResult(new AdbCommandResult(1, string.Empty, "unexpected command", false));
        }
    }

    private sealed class StreamServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<int, NetworkStream, Task> _handler;
        private int _connections;

        private StreamServer(TcpListener listener, Func<int, NetworkStream, Task> handler)
        {
            _listener = listener;
            _handler = handler;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref _connections);

        public static StreamServer Start(Func<int, NetworkStream, Task> handler)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new StreamServer(listener, handler);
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
                            // 对端关闭是预期路径。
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

    private static async Task WriteAsciiAsync(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text));
        await stream.FlushAsync();
    }

    private static async Task WritePacketAsync(Stream stream, byte[] payload, uint flags, long timestamp)
    {
        var header = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), flags);
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(8, 8), timestamp);
        await stream.WriteAsync(header);
        await stream.WriteAsync(payload);
        await stream.FlushAsync();
    }

    private static WebcamTiming FastTiming => new()
    {
        ReconnectWindow = TimeSpan.FromMilliseconds(800),
        ReconnectDelay = TimeSpan.FromMilliseconds(20),
        FirstLineTimeout = TimeSpan.FromMilliseconds(300),
        NegotiationTimeout = TimeSpan.FromMilliseconds(500),
        IdleTimeout = TimeSpan.FromMilliseconds(400),
    };

    [Fact]
    public async Task Connect_then_read_packets_and_stop_cleans_forward()
    {
        byte[] config = [0, 0, 0, 1, 0x67, 0x42];
        byte[] frame = [0, 0, 0, 1, 0x65, 0x88, 0x84];
        await using var server = StreamServer.Start(async (_, stream) =>
        {
            await WriteAsciiAsync(stream, "READY\n");
            await WriteAsciiAsync(stream, "H264 1920 1080 30\n");
            await WritePacketAsync(stream, config, 2, 0);
            await WritePacketAsync(stream, frame, 1 | (1u << 8), 33333);
            await Task.Delay(150);
        });
        var adb = new FakeAdbClient(server.Port);
        var client = new WebcamClient(adb, FastTiming);
        var progress = new List<WebcamProgress>();

        var connection = await client.ConnectAsync(Serial, "front", progress.Add);

        Assert.Equal(new WebcamInfo(1920, 1080, 30), connection.Info);
        Assert.Equal("front", adb.LastLens);
        Assert.Equal("balanced", adb.LastProfile);
        Assert.Matches("^[a-f0-9]{32}$", adb.LastRequestId);
        Assert.Equal(["localabstract:droidbridge.webcam.v1." + adb.LastRequestId], adb.ForwardSpecs);
        Assert.Contains(adb.Commands, c => c.Contains("WebcamActivity --es request " + adb.LastRequestId + " --es lens front"));
        Assert.Equal(
            [WebcamProgress.Starting, WebcamProgress.WaitingForReady, WebcamProgress.WaitingForStart, WebcamProgress.Streaming],
            progress);

        var first = await connection.ReadPacketAsync();
        Assert.NotNull(first);
        Assert.True(first!.Value.IsConfig);
        Assert.False(first.Value.IsKeyFrame);
        Assert.Equal(0, first.Value.Timestamp);
        Assert.Equal(config, first.Value.Payload);

        var second = await connection.ReadPacketAsync();
        Assert.NotNull(second);
        Assert.True(second!.Value.IsKeyFrame);
        Assert.False(second.Value.IsConfig);
        Assert.Equal(1, second.Value.RotationTurns);
        Assert.Equal(90, second.Value.RotationDegrees);
        Assert.Equal(33333, second.Value.Timestamp);
        Assert.Equal(frame, second.Value.Payload);

        Assert.Null(await connection.ReadPacketAsync());

        await connection.StopAsync();
        await connection.StopAsync();
        Assert.Equal([server.Port], adb.RemovedForwards);
    }

    [Fact]
    public async Task Connect_passes_selected_profile_extra()
    {
        await using var server = StreamServer.Start(async (_, stream) =>
        {
            await WriteAsciiAsync(stream, "READY\n");
            await WriteAsciiAsync(stream, "H264 1280 720 15\n");
            await Task.Delay(150);
        });
        var adb = new FakeAdbClient(server.Port);
        var client = new WebcamClient(adb, FastTiming);

        var connection = await client.ConnectAsync(Serial, "back", WebcamProfile.Economy);

        Assert.Equal("economy", adb.LastProfile);
        Assert.Contains(
            adb.Commands,
            c => c.Contains("WebcamActivity --es request " + adb.LastRequestId + " --es lens back --es profile economy"));
        Assert.Equal(new WebcamInfo(1280, 720, 15), connection.Info);
        await connection.StopAsync();
    }

    [Fact]
    public async Task Connect_without_profile_omits_profile_extra()
    {
        await using var server = StreamServer.Start(async (_, stream) =>
        {
            await WriteAsciiAsync(stream, "READY\n");
            await WriteAsciiAsync(stream, "H264 1920 1080 30\n");
            await Task.Delay(150);
        });
        var adb = new FakeAdbClient(server.Port);
        var client = new WebcamClient(adb, FastTiming);

        var connection = await client.ConnectAsync(Serial, "back", (WebcamProfile?)null);

        Assert.Null(adb.LastProfile);
        Assert.DoesNotContain(adb.Commands, c => c.Contains("--es profile"));
        Assert.Equal(new WebcamInfo(1920, 1080, 30), connection.Info);
        await connection.StopAsync();
    }

    [Theory]
    [InlineData("ERROR session", "session", "无法开始摄像头会话")]
    [InlineData("ERROR permission", "permission", "未获得相机权限")]
    [InlineData("ERROR camera", "camera", "所选摄像头不可用")]
    public async Task Connect_maps_android_error_after_ready(string line, string code, string expected)
    {
        await using var server = StreamServer.Start(async (_, stream) =>
        {
            await WriteAsciiAsync(stream, "READY\n" + line + "\n");
            await Task.Delay(150);
        });
        var adb = new FakeAdbClient(server.Port);
        var client = new WebcamClient(adb, FastTiming);

        var ex = await Assert.ThrowsAsync<WebcamException>(() => client.ConnectAsync(Serial, "back"));

        Assert.Equal(code, ex.AndroidCode);
        Assert.Contains(expected, ex.Message);
        Assert.Equal([server.Port], adb.RemovedForwards);
    }

    [Fact]
    public async Task Connect_maps_error_session_on_first_line_without_retry()
    {
        await using var server = StreamServer.Start(async (_, stream) =>
        {
            await WriteAsciiAsync(stream, "ERROR session\n");
            await Task.Delay(150);
        });
        var adb = new FakeAdbClient(server.Port);
        var client = new WebcamClient(adb, FastTiming);

        var ex = await Assert.ThrowsAsync<WebcamException>(() => client.ConnectAsync(Serial, "back"));

        Assert.Equal("session", ex.AndroidCode);
        Assert.Equal(1, server.Connections);
        Assert.Single(adb.RemovedForwards);
    }

    [Fact]
    public async Task Connect_uses_distinct_request_id_and_forward_for_each_request()
    {
        await using var server = StreamServer.Start(async (_, stream) =>
        {
            await WriteAsciiAsync(stream, "ERROR session\n");
        });
        var adb = new FakeAdbClient(server.Port);
        var client = new WebcamClient(adb, FastTiming);

        await Assert.ThrowsAsync<WebcamException>(() => client.ConnectAsync(Serial, "back"));
        await Assert.ThrowsAsync<WebcamException>(() => client.ConnectAsync(Serial, "front"));

        Assert.Equal(2, adb.ForwardSpecs.Count);
        Assert.NotEqual(adb.ForwardSpecs[0], adb.ForwardSpecs[1]);
        Assert.All(adb.ForwardSpecs, spec => Assert.Matches(@"^localabstract:droidbridge\.webcam\.v1\.[0-9a-f]{32}$", spec));
    }

    [Fact]
    public async Task Connect_reconnects_same_port_when_first_line_eof()
    {
        await using var server = StreamServer.Start(async (index, stream) =>
        {
            if (index == 0)
            {
                return;
            }

            await WriteAsciiAsync(stream, "READY\nH264 1280 720 30\n");
            await Task.Delay(200);
        });
        var adb = new FakeAdbClient(server.Port);
        var client = new WebcamClient(adb, FastTiming);

        var connection = await client.ConnectAsync(Serial, "back");

        Assert.Equal(new WebcamInfo(1280, 720, 30), connection.Info);
        Assert.Equal(2, server.Connections);
        Assert.Single(adb.ForwardSpecs);
        await connection.StopAsync();
        Assert.Single(adb.RemovedForwards);
    }

    [Fact]
    public async Task Connect_times_out_waiting_first_line()
    {
        await using var server = StreamServer.Start(async (_, _) => await Task.Delay(400));
        var adb = new FakeAdbClient(server.Port);
        var timing = FastTiming with { FirstLineTimeout = TimeSpan.FromMilliseconds(80) };
        var client = new WebcamClient(adb, timing);

        var ex = await Assert.ThrowsAsync<WebcamException>(() => client.ConnectAsync(Serial, "back"));

        Assert.Contains("首行超时", ex.Message);
        Assert.Equal(1, server.Connections);
        Assert.Equal([server.Port], adb.RemovedForwards);
    }

    [Fact]
    public async Task Connect_times_out_waiting_for_h264_line()
    {
        await using var server = StreamServer.Start(async (_, stream) =>
        {
            await WriteAsciiAsync(stream, "READY\n");
            await Task.Delay(400);
        });
        var adb = new FakeAdbClient(server.Port);
        var timing = FastTiming with { NegotiationTimeout = TimeSpan.FromMilliseconds(100) };
        var client = new WebcamClient(adb, timing);

        var ex = await Assert.ThrowsAsync<WebcamException>(() => client.ConnectAsync(Serial, "back"));

        Assert.Contains("等待手机开启摄像头超时", ex.Message);
        Assert.Equal([server.Port], adb.RemovedForwards);
    }

    [Theory]
    [InlineData("H264 1920 1080")]
    [InlineData("H264 1920 1080 0")]
    [InlineData("H264 1921 1080 30")]
    [InlineData("H265 1920 1080 30")]
    [InlineData("H264 a b c")]
    public async Task Connect_rejects_malformed_h264_line(string line)
    {
        await using var server = StreamServer.Start(async (_, stream) =>
        {
            await WriteAsciiAsync(stream, "READY\n" + line + "\n");
            await Task.Delay(150);
        });
        var adb = new FakeAdbClient(server.Port);
        var client = new WebcamClient(adb, FastTiming);

        var ex = await Assert.ThrowsAsync<WebcamException>(() => client.ConnectAsync(Serial, "back"));

        Assert.Contains("摄像头规格行非法", ex.Message);
        Assert.Single(adb.RemovedForwards);
    }

    [Fact]
    public async Task Read_packet_rejects_invalid_length()
    {
        await using var server = StreamServer.Start(async (_, stream) =>
        {
            await WriteAsciiAsync(stream, "READY\nH264 640 480 30\n");
            var header = new byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), 0);
            await stream.WriteAsync(header);
            await stream.FlushAsync();
            await Task.Delay(200);
        });
        var adb = new FakeAdbClient(server.Port);
        var client = new WebcamClient(adb, FastTiming);
        var connection = await client.ConnectAsync(Serial, "back");

        var ex = await Assert.ThrowsAsync<WebcamException>(() => connection.ReadPacketAsync());

        Assert.Contains("非法视频包长度", ex.Message);
        await connection.StopAsync();
    }

    [Fact]
    public async Task Read_packet_rejects_truncated_payload()
    {
        await using var server = StreamServer.Start(async (_, stream) =>
        {
            await WriteAsciiAsync(stream, "READY\nH264 640 480 30\n");
            var header = new byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), 10);
            await stream.WriteAsync(header);
            await stream.WriteAsync(new byte[] { 1, 2, 3 });
            await stream.FlushAsync();
            await Task.Delay(150);
        });
        var adb = new FakeAdbClient(server.Port);
        var client = new WebcamClient(adb, FastTiming);
        var connection = await client.ConnectAsync(Serial, "back");

        var ex = await Assert.ThrowsAsync<WebcamException>(() => connection.ReadPacketAsync());

        Assert.Contains("摄像头数据不完整", ex.Message);
        await connection.StopAsync();
    }

    [Fact]
    public async Task Read_packet_times_out_after_idle_seconds()
    {
        await using var server = StreamServer.Start(async (_, stream) =>
        {
            await WriteAsciiAsync(stream, "READY\nH264 640 480 30\n");
            await Task.Delay(400);
        });
        var adb = new FakeAdbClient(server.Port);
        var timing = FastTiming with { IdleTimeout = TimeSpan.FromMilliseconds(100) };
        var client = new WebcamClient(adb, timing);
        var connection = await client.ConnectAsync(Serial, "back");

        var ex = await Assert.ThrowsAsync<WebcamException>(() => connection.ReadPacketAsync());

        Assert.Contains("视频连续 10 秒无数据", ex.Message);
        await connection.StopAsync();
    }

    [Fact]
    public async Task Connect_wraps_am_start_failure()
    {
        await using var server = StreamServer.Start((_, _) => Task.CompletedTask);
        var adb = new FakeAdbClient(server.Port) { AmStartFails = true };
        var client = new WebcamClient(adb, FastTiming);

        var ex = await Assert.ThrowsAsync<WebcamException>(() => client.ConnectAsync(Serial, "back"));

        Assert.Contains("启动手机摄像头页面失败", ex.Message);
        Assert.Empty(adb.ForwardSpecs);
        Assert.Equal(0, server.Connections);
    }

    [Fact]
    public async Task Connect_rejects_invalid_lens()
    {
        var adb = new FakeAdbClient(1);
        var client = new WebcamClient(adb, FastTiming);
        await Assert.ThrowsAsync<ArgumentException>(() => client.ConnectAsync(Serial, "rear"));
    }
}
