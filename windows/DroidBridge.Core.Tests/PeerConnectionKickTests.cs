using System.Net;
using System.Net.Sockets;
using System.Text;
using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class PeerConnectionKickTests
{
    private const string Serial = "TESTSERIAL";

    private sealed class SlowAmFakeAdb(int localPort) : AdbClient("fake-adb")
    {
        public HashSet<string> ActiveForwards { get; } = new();
        public List<int> RemovedPorts { get; } = [];
        public List<string> ForwardSpecs { get; } = [];

        public override async Task<AdbCommandResult> ExecuteAsync(
            IReadOnlyList<string> arguments,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            var args = arguments.ToArray();
            if (args.Length >= 4 && args[0] == "-s" && args[2] == "shell" && args[3] == "am")
            {
                // Simulate slow am start -W: Activity starts on device, local command still waiting
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                return new AdbCommandResult(0, "Status: ok\n", string.Empty, false);
            }

            if (args.Length >= 5 && args[0] == "-s" && args[2] == "forward" && args[3] == "tcp:0")
            {
                lock (ActiveForwards)
                {
                    ForwardSpecs.Add(args[4]);
                    ActiveForwards.Add("tcp:" + localPort);
                }

                return new AdbCommandResult(0, localPort + "\n", string.Empty, false);
            }

            if (args.Length >= 5 && args[0] == "-s" && args[2] == "forward" && args[3] == "--remove")
            {
                var port = args[4];
                lock (ActiveForwards)
                {
                    ActiveForwards.Remove(port);
                }

                RemovedPorts.Add(int.Parse(port["tcp:".Length..]));
                return new AdbCommandResult(0, string.Empty, string.Empty, false);
            }

            return new AdbCommandResult(1, string.Empty, "unexpected", false);
        }
    }

    /// <summary>模拟 Android WebcamStream/PhotoChannel：accept 一个客户端 -> 写 READY -> 阻塞 read 等 EOF。</summary>
    private sealed class MockAndroidListener : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public TaskCompletionSource<bool> PeerEofObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AcceptCount;

        public MockAndroidListener()
        {
            _listener.Start();
            _ = Task.Run(RunAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        private async Task RunAsync()
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync();
                Interlocked.Increment(ref AcceptCount);
                using (client)
                {
                    var stream = client.GetStream();
                    try
                    {
                        var ready = Encoding.ASCII.GetBytes("READY\n");
                        await stream.WriteAsync(ready);
                    }
                    catch
                    {
                        // 对端若先复位也代表已断开
                        PeerEofObserved.TrySetResult(true);
                        return;
                    }

                    var buf = new byte[16];
                    try
                    {
                        while (true)
                        {
                            var n = await stream.ReadAsync(buf);
                            if (n == 0)
                            {
                                break;
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // 连接关闭同样代表 EOF/断开
                    }

                    PeerEofObserved.TrySetResult(true);
                }
            }
            catch
            {
                PeerEofObserved.TrySetResult(false);
            }
        }

        public void Dispose() => _listener.Stop();
    }

    [Fact]
    public async Task Webcam_cancel_during_am_start_kicks_listener_eof_and_cleans_all_forwards()
    {
        using var mock = new MockAndroidListener();
        var adb = new SlowAmFakeAdb(mock.Port);
        var client = new WebcamClient(adb, new WebcamTiming
        {
            ReconnectWindow = TimeSpan.FromSeconds(2),
            FirstLineTimeout = TimeSpan.FromSeconds(2),
        });
        using var cts = new CancellationTokenSource(150);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ConnectAsync(Serial, "front", cancellationToken: cts.Token));

        await mock.PeerEofObserved.Task.WaitAsync(TimeSpan.FromSeconds(2.5));
        Assert.True(mock.PeerEofObserved.Task.Result);
        Assert.Equal(1, mock.AcceptCount);
        Assert.Single(adb.ForwardSpecs);
        Assert.Contains("droidbridge.webcam.v1.", adb.ForwardSpecs[0]);
        lock (adb.ActiveForwards)
        {
            Assert.Empty(adb.ActiveForwards);
        }
    }

    [Fact]
    public async Task Photo_cancel_during_am_start_kicks_listener_eof_and_cleans_all_forwards()
    {
        using var mock = new MockAndroidListener();
        var adb = new SlowAmFakeAdb(mock.Port);
        var client = new PhotoClient(adb);

        using var cts = new CancellationTokenSource(150);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CaptureAsync(Serial, (_, _) => Task.CompletedTask, null, cts.Token));

        await mock.PeerEofObserved.Task.WaitAsync(TimeSpan.FromSeconds(2.5));
        Assert.True(mock.PeerEofObserved.Task.Result);
        Assert.Equal(1, mock.AcceptCount);
        Assert.Single(adb.ForwardSpecs);
        Assert.Contains("droidbridge.photo.v1.", adb.ForwardSpecs[0]);
        lock (adb.ActiveForwards)
        {
            Assert.Empty(adb.ActiveForwards);
        }
    }
}
