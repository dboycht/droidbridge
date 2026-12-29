using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class WebcamSessionRetryTests
{
    private const string Serial = "TESTSERIAL";

    private sealed class SequenceFakeAdb(IReadOnlyList<int> ports) : AdbClient("fake-adb")
    {
        private readonly List<int> _ports = ports.ToList();
        public List<string> RequestIds { get; } = [];
        public List<string> ForwardSpecs { get; } = [];
        public List<int> RemovedForwards { get; } = [];

        public override Task<AdbCommandResult> ExecuteAsync(
            IReadOnlyList<string> arguments,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            var args = arguments.ToArray();
            if (args.Length >= 6 && args[0] == "-s" && args[2] == "shell" && args[3] == "am")
            {
                var idx = Array.IndexOf(args, "request");
                RequestIds.Add(idx >= 0 ? args[idx + 1] : string.Empty);
                return Task.FromResult(new AdbCommandResult(0, "Starting: Intent\nStatus: ok\n", string.Empty, false));
            }

            if (args.Length >= 5 && args[0] == "-s" && args[2] == "forward" && args[3] == "tcp:0")
            {
                lock (_ports)
                {
                    ForwardSpecs.Add(args[4]);
                    if (_ports.Count == 0)
                    {
                        return Task.FromResult(new AdbCommandResult(1, string.Empty, "no more ports", false));
                    }

                    var p = _ports[0];
                    _ports.RemoveAt(0);
                    return Task.FromResult(new AdbCommandResult(0, p + "\n", string.Empty, false));
                }
            }

            if (args.Length >= 5 && args[0] == "-s" && args[2] == "forward" && args[3] == "--remove")
            {
                RemovedForwards.Add(int.Parse(args[4]["tcp:".Length..]));
                return Task.FromResult(new AdbCommandResult(0, string.Empty, string.Empty, false));
            }

            return Task.FromResult(new AdbCommandResult(1, string.Empty, "unexpected", false));
        }
    }

    private sealed class SingleShotServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<NetworkStream, Task> _handler;
        private readonly CancellationTokenSource _cts = new();
        private int _connections;

        public SingleShotServer(Func<NetworkStream, Task> handler)
        {
            _handler = handler;
            _listener.Start();
            _ = Task.Run(AcceptLoop);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref _connections);

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync();
                }
                catch
                {
                    break;
                }

                Interlocked.Increment(ref _connections);
                try
                {
                    await _handler(client.GetStream());
                }
                catch
                {
                    // test handler ending early is expected on close
                }
                finally
                {
                    client.Dispose();
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task WriteLineAsync(NetworkStream stream, string line)
    {
        var bytes = Encoding.ASCII.GetBytes(line + "\n");
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    private static WebcamClient NewClient(AdbClient adb) =>
        new(adb, new WebcamTiming
        {
            ReconnectWindow = TimeSpan.FromMilliseconds(600),
            ReconnectDelay = TimeSpan.FromMilliseconds(30),
            ConnectTimeout = TimeSpan.FromMilliseconds(500),
            FirstLineTimeout = TimeSpan.FromSeconds(2),
        });

    [Fact]
    public void Default_timing_matches_250ms_and_2_5s_window()
    {
        var t = new WebcamLensSwitchRetryTiming();
        Assert.Equal(TimeSpan.FromMilliseconds(250), t.RetryDelay);
        Assert.Equal(TimeSpan.FromSeconds(2.5), t.MaxWindow);
    }

    [Fact]
    public async Task LensSwitch_retries_first_line_error_session_with_new_ids_and_per_request_cleanup()
    {
        await using var s1 = new SingleShotServer(async s => { await WriteLineAsync(s, "ERROR session"); await Task.Delay(500); });
        await using var s2 = new SingleShotServer(async s => { await WriteLineAsync(s, "ERROR session"); await Task.Delay(500); });
        await using var s3 = new SingleShotServer(async s =>
        {
            await WriteLineAsync(s, "READY");
            await WriteLineAsync(s, "H264 1920 1080 30");
            await Task.Delay(5000);
        });
        var adb = new SequenceFakeAdb([s1.Port, s2.Port, s3.Port]);
        var client = NewClient(adb);
        var timing = new WebcamLensSwitchRetryTiming { RetryDelay = TimeSpan.FromMilliseconds(40), MaxWindow = TimeSpan.FromSeconds(2.5) };

        var conn = await WebcamSessionRetry.ConnectForLensSwitchAsync(
            ct => client.ConnectAsync(Serial, "front", WebcamProfile.Default, null, ct),
            shouldContinueRetry: () => true,
            timing,
            CancellationToken.None);

        await conn.StopAsync();

        Assert.Equal("1920x1080", $"{conn.Info.Width}x{conn.Info.Height}");
        Assert.Equal(1, s1.Connections);
        Assert.Equal(1, s2.Connections);
        Assert.Equal(1, s3.Connections);
        Assert.Equal(3, adb.RequestIds.Count);
        Assert.Equal(3, adb.RequestIds.Distinct().Count());
        Assert.All(adb.RequestIds, id => Assert.Matches("^[0-9a-f]{32}$", id));
        Assert.Equal(3, adb.ForwardSpecs.Distinct().Count());
        Assert.Equal(3, adb.RemovedForwards.Count);
        Assert.Equal(3, adb.RemovedForwards.Distinct().Count());
    }

    [Fact]
    public async Task LensSwitch_does_not_retry_permission_error()
    {
        await using var server = new SingleShotServer(async s => { await WriteLineAsync(s, "ERROR permission"); await Task.Delay(400); });
        var adb = new SequenceFakeAdb([server.Port, server.Port]);
        var client = NewClient(adb);

        var ex = await Assert.ThrowsAsync<WebcamException>(() => WebcamSessionRetry.ConnectForLensSwitchAsync(
            ct => client.ConnectAsync(Serial, "back", WebcamProfile.Default, null, ct),
            shouldContinueRetry: () => true,
            new WebcamLensSwitchRetryTiming { RetryDelay = TimeSpan.FromMilliseconds(20), MaxWindow = TimeSpan.FromSeconds(1) },
            CancellationToken.None));

        Assert.Equal("permission", ex.AndroidCode);
        Assert.True(ex.IsFirstLineError);
        Assert.Equal(1, server.Connections);
        Assert.Single(adb.RequestIds);
    }

    [Fact]
    public async Task LensSwitch_does_not_retry_second_line_session_error()
    {
        await using var server = new SingleShotServer(async s =>
        {
            await WriteLineAsync(s, "READY");
            await WriteLineAsync(s, "ERROR session");
            await Task.Delay(400);
        });
        var adb = new SequenceFakeAdb([server.Port, server.Port]);
        var client = NewClient(adb);

        var ex = await Assert.ThrowsAsync<WebcamException>(() => WebcamSessionRetry.ConnectForLensSwitchAsync(
            ct => client.ConnectAsync(Serial, "back", WebcamProfile.Default, null, ct),
            shouldContinueRetry: () => true,
            new WebcamLensSwitchRetryTiming { RetryDelay = TimeSpan.FromMilliseconds(20), MaxWindow = TimeSpan.FromSeconds(1) },
            CancellationToken.None));

        Assert.Equal("session", ex.AndroidCode);
        Assert.False(ex.IsFirstLineError);
        Assert.Equal(1, server.Connections);
        Assert.Single(adb.RequestIds);
    }

    [Fact]
    public async Task LensSwitch_cancels_immediately_when_intent_or_session_becomes_invalid()
    {
        await using var server = new SingleShotServer(async s => { await WriteLineAsync(s, "ERROR session"); await Task.Delay(400); });
        var adb = new SequenceFakeAdb([server.Port, server.Port, server.Port]);
        var client = NewClient(adb);
        using var cts = new CancellationTokenSource();
        var intentCurrent = true;

        // 在第二次尝试开始前模拟用户停止/切换意图变化：取消 token 与意图位同时失效
        var task = WebcamSessionRetry.ConnectForLensSwitchAsync(
            async ct =>
            {
                var conn = await client.ConnectAsync(Serial, "back", WebcamProfile.Default, null, ct);
                return conn;
            },
            shouldContinueRetry: () => intentCurrent,
            new WebcamLensSwitchRetryTiming { RetryDelay = TimeSpan.FromMilliseconds(80), MaxWindow = TimeSpan.FromSeconds(2) },
            cts.Token);

        await Task.Delay(60);
        intentCurrent = false;
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.True(adb.RequestIds.Count <= 2);
    }

    [Fact]
    public async Task LensSwitch_never_starts_new_attempt_beyond_max_window()
    {
        await using var server = new SingleShotServer(async s => { await WriteLineAsync(s, "ERROR session"); await Task.Delay(200); });
        // 提供足够多端口槽（同一 server 端口重复也可，客户端每次新 forward 映射到它）
        var ports = Enumerable.Repeat(server.Port, 30).ToArray();
        var adb = new SequenceFakeAdb(ports);
        var client = NewClient(adb);
        var window = TimeSpan.FromMilliseconds(450);
        var watch = Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<WebcamException>(() => WebcamSessionRetry.ConnectForLensSwitchAsync(
            ct => client.ConnectAsync(Serial, "back", WebcamProfile.Default, null, ct),
            shouldContinueRetry: () => true,
            new WebcamLensSwitchRetryTiming { RetryDelay = TimeSpan.FromMilliseconds(120), MaxWindow = window },
            CancellationToken.None));

        watch.Stop();
        Assert.Equal("session", ex.AndroidCode);
        Assert.True(ex.IsFirstLineError);
        // 窗口 450 ms / 间隔 120 ms：最多发起 4 次尝试（0/120/240/360 ms），第四次失败后剩余时间不足以再间隔重试
        Assert.InRange(adb.RequestIds.Count, 2, 4);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"elapsed {watch.Elapsed} exceeded bounded window");
    }
}
