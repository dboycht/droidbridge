using System.Net;
using System.Net.Sockets;
using System.Text;
using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class PhotoClientTests
{
    private const string Serial = "TESTSERIAL";

    private sealed class FakeAdbClient(int port) : AdbClient("fake-adb")
    {
        public List<string> Commands { get; } = [];
        public List<string> ForwardSpecs { get; } = [];
        public List<int> RemovedForwards { get; } = [];
        public string? LastRequestId { get; private set; }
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

    private sealed class PhotoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<int, NetworkStream, Task> _handler;
        private int _connections;

        private PhotoServer(TcpListener listener, Func<int, NetworkStream, Task> handler)
        {
            _listener = listener;
            _handler = handler;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref _connections);

        public static PhotoServer Start(Func<int, NetworkStream, Task> handler)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new PhotoServer(listener, handler);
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

    private static async Task WriteAsync(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text));
        await stream.FlushAsync();
    }

    private static async Task<string?> ReadLineAsync(Stream stream, int timeoutMs = 4000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        using var buffer = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1), cts.Token);
            if (read == 0)
            {
                return buffer.Length == 0 ? null : Encoding.ASCII.GetString(buffer.ToArray());
            }

            if (one[0] == (byte)'\n')
            {
                return Encoding.ASCII.GetString(buffer.ToArray());
            }

            buffer.WriteByte(one[0]);
        }
    }

    private static async Task ServeJpegAsync(NetworkStream stream, byte[] jpeg, TaskCompletionSource<string?> reply)
    {
        await WriteAsync(stream, "READY\n");
        await WriteAsync(stream, $"JPEG {jpeg.Length}\n");
        await stream.WriteAsync(jpeg);
        await stream.FlushAsync();
        reply.TrySetResult(await ReadLineAsync(stream));
    }

    [Fact]
    public async Task Capture_happy_path_receives_exact_jpeg_and_replies_ok()
    {
        byte[] jpeg = [0xFF, 0xD8, 0x00, 0x0A, 0x0D, 0x0A, 0xFF, 0xD9];
        var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var phone = PhotoServer.Start((_, stream) => ServeJpegAsync(stream, jpeg, reply));
        var adb = new FakeAdbClient(phone.Port);
        var client = new PhotoClient(adb);
        byte[]? received = null;
        var progress = new List<PhotoProgress>();

        var result = await client.CaptureAsync(Serial, (bytes, _) =>
        {
            received = bytes;
            return Task.CompletedTask;
        }, progress.Add);

        Assert.Equal(jpeg, received);
        Assert.Equal(jpeg.Length, result.ByteCount);
        Assert.Equal("OK", await reply.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Matches("^[a-f0-9]{32}$", adb.LastRequestId);
        Assert.Equal(["localabstract:droidbridge.photo.v1." + adb.LastRequestId], adb.ForwardSpecs);
        Assert.Contains(adb.Commands, c => c.Contains("am start -W -n io.github.dboycht.droidbridge/.PhotoActivity --es request " + adb.LastRequestId));
        Assert.Equal([phone.Port], adb.RemovedForwards);
        Assert.Equal(
            [
                PhotoProgress.Starting,
                PhotoProgress.WaitingForReady,
                PhotoProgress.WaitingForShutter,
                PhotoProgress.ReceivingJpeg,
                PhotoProgress.WritingClipboard,
                PhotoProgress.WritingReceipt,
            ],
            progress);
    }

    [Fact]
    public async Task Capture_replies_error_when_clipboard_store_fails()
    {
        byte[] jpeg = [1, 2, 3];
        var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var phone = PhotoServer.Start((_, stream) => ServeJpegAsync(stream, jpeg, reply));
        var client = new PhotoClient(new FakeAdbClient(phone.Port));
        var stored = false;

        var ex = await Assert.ThrowsAsync<PhotoException>(() => client.CaptureAsync(Serial, (_, _) =>
        {
            stored = true;
            throw new InvalidOperationException("clipboard busy");
        }));

        Assert.True(stored);
        Assert.Contains("写入剪贴板失败", ex.Message);
        Assert.Equal("ERROR", await reply.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Capture_throws_canceled_and_cleans_forward_on_cancel_line()
    {
        await using var phone = PhotoServer.Start(async (_, stream) =>
        {
            await WriteAsync(stream, "READY\nCANCEL\n");
            await Task.Delay(200);
        });
        var adb = new FakeAdbClient(phone.Port);
        var client = new PhotoClient(adb);
        var stored = false;

        await Assert.ThrowsAsync<PhotoCanceledException>(() => client.CaptureAsync(Serial, (_, _) =>
        {
            stored = true;
            return Task.CompletedTask;
        }));

        Assert.False(stored);
        Assert.Equal([phone.Port], adb.RemovedForwards);
    }

    [Theory]
    [InlineData("ERROR permission", "permission", "未获得相机权限")]
    [InlineData("ERROR camera", "camera", "相机不可用或拍照失败")]
    [InlineData("ERROR size", "size", "照片大小超出范围")]
    [InlineData("ERROR session", "session", "无法开始拍照会话")]
    public async Task Capture_maps_android_error_lines(string line, string code, string expectedMessage)
    {
        await using var phone = PhotoServer.Start(async (_, stream) =>
        {
            await WriteAsync(stream, "READY\n" + line + "\n");
            await Task.Delay(200);
        });
        var adb = new FakeAdbClient(phone.Port);
        var client = new PhotoClient(adb);

        var ex = await Assert.ThrowsAsync<PhotoException>(() => client.CaptureAsync(Serial, (_, _) => Task.CompletedTask));

        Assert.Equal(code, ex.AndroidCode);
        Assert.Contains(expectedMessage, ex.Message);
        Assert.Equal([phone.Port], adb.RemovedForwards);
    }

    [Fact]
    public async Task Capture_handles_error_session_as_first_line_without_retry()
    {
        await using var phone = PhotoServer.Start(async (_, stream) =>
        {
            await WriteAsync(stream, "ERROR session\n");
            await Task.Delay(200);
        });
        var adb = new FakeAdbClient(phone.Port);
        var client = new PhotoClient(adb);

        var ex = await Assert.ThrowsAsync<PhotoException>(() => client.CaptureAsync(Serial, (_, _) => Task.CompletedTask));

        Assert.Equal("session", ex.AndroidCode);
        Assert.Equal(1, phone.Connections);
        Assert.Single(adb.RemovedForwards);
    }

    [Fact]
    public async Task Capture_uses_distinct_request_id_and_forward_for_each_request()
    {
        await using var phone = PhotoServer.Start(async (_, stream) =>
        {
            await WriteAsync(stream, "ERROR session\n");
        });
        var adb = new FakeAdbClient(phone.Port);
        var client = new PhotoClient(adb);

        await Assert.ThrowsAsync<PhotoException>(() => client.CaptureAsync(Serial, (_, _) => Task.CompletedTask));
        await Assert.ThrowsAsync<PhotoException>(() => client.CaptureAsync(Serial, (_, _) => Task.CompletedTask));

        Assert.Equal(2, adb.ForwardSpecs.Count);
        Assert.NotEqual(adb.ForwardSpecs[0], adb.ForwardSpecs[1]);
        Assert.All(adb.ForwardSpecs, spec => Assert.Matches(@"^localabstract:droidbridge\.photo\.v1\.[0-9a-f]{32}$", spec));
    }

    [Fact]
    public async Task Capture_reconnects_same_port_when_first_line_eof()
    {
        byte[] jpeg = [9, 8, 7];
        var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var phone = PhotoServer.Start((index, stream) =>
        {
            if (index == 0)
            {
                return Task.CompletedTask;
            }

            return ServeJpegAsync(stream, jpeg, reply);
        });
        var adb = new FakeAdbClient(phone.Port);
        var timing = new PhotoTiming { ReconnectDelay = TimeSpan.FromMilliseconds(30), ReconnectWindow = TimeSpan.FromSeconds(2) };
        var client = new PhotoClient(adb, timing);

        var result = await client.CaptureAsync(Serial, (_, _) => Task.CompletedTask);

        Assert.Equal(3, result.ByteCount);
        Assert.Equal(2, phone.Connections);
        Assert.Single(adb.ForwardSpecs);
        Assert.Single(adb.RemovedForwards);
        Assert.Equal("OK", await reply.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Capture_times_out_waiting_first_line()
    {
        await using var phone = PhotoServer.Start(async (_, _) => await Task.Delay(500));
        var adb = new FakeAdbClient(phone.Port);
        var timing = new PhotoTiming
        {
            FirstLineTimeout = TimeSpan.FromMilliseconds(80),
            ReconnectWindow = TimeSpan.FromMilliseconds(400),
            ReconnectDelay = TimeSpan.FromMilliseconds(20),
        };
        var client = new PhotoClient(adb, timing);

        var ex = await Assert.ThrowsAsync<PhotoException>(() => client.CaptureAsync(Serial, (_, _) => Task.CompletedTask));

        Assert.Contains("首行超时", ex.Message);
        Assert.Equal(1, phone.Connections);
        Assert.Equal([phone.Port], adb.RemovedForwards);
    }

    [Fact]
    public async Task Capture_times_out_waiting_for_shutter()
    {
        await using var phone = PhotoServer.Start(async (_, stream) =>
        {
            await WriteAsync(stream, "READY\n");
            await Task.Delay(500);
        });
        var adb = new FakeAdbClient(phone.Port);
        var timing = new PhotoTiming { ShutterWaitTimeout = TimeSpan.FromMilliseconds(100) };
        var client = new PhotoClient(adb, timing);

        var ex = await Assert.ThrowsAsync<PhotoException>(() => client.CaptureAsync(Serial, (_, _) => Task.CompletedTask));

        Assert.Contains("等待手机拍照超时", ex.Message);
        Assert.Equal([phone.Port], adb.RemovedForwards);
    }

    [Fact]
    public async Task Capture_throws_when_jpeg_is_truncated()
    {
        await using var phone = PhotoServer.Start(async (_, stream) =>
        {
            await WriteAsync(stream, "READY\nJPEG 10\nabc");
            await Task.Delay(100);
        });
        var adb = new FakeAdbClient(phone.Port);
        var client = new PhotoClient(adb);

        var ex = await Assert.ThrowsAsync<PhotoException>(() => client.CaptureAsync(Serial, (_, _) => Task.CompletedTask));

        Assert.Contains("照片数据不完整", ex.Message);
        Assert.Equal([phone.Port], adb.RemovedForwards);
    }

    [Fact]
    public async Task Capture_rejects_jpeg_size_out_of_range_or_malformed_header()
    {
        await using var phone = PhotoServer.Start(async (_, stream) =>
        {
            await WriteAsync(stream, "READY\nJPEG 67108865\n");
            await Task.Delay(200);
        });
        var client = new PhotoClient(new FakeAdbClient(phone.Port));

        var ex = await Assert.ThrowsAsync<PhotoException>(() => client.CaptureAsync(Serial, (_, _) => Task.CompletedTask));
        Assert.Contains("照片大小超出范围", ex.Message);
    }

    [Fact]
    public async Task Capture_times_out_receiving_jpeg()
    {
        await using var phone = PhotoServer.Start(async (_, stream) =>
        {
            await WriteAsync(stream, "READY\nJPEG 100\n");
            await stream.WriteAsync(new byte[] { 1 });
            await stream.FlushAsync();
            await Task.Delay(500);
        });
        var adb = new FakeAdbClient(phone.Port);
        var timing = new PhotoTiming { JpegTimeout = TimeSpan.FromMilliseconds(120) };
        var client = new PhotoClient(adb, timing);

        var ex = await Assert.ThrowsAsync<PhotoException>(() => client.CaptureAsync(Serial, (_, _) => Task.CompletedTask));

        Assert.Contains("接收照片超时", ex.Message);
        Assert.Equal([phone.Port], adb.RemovedForwards);
    }

    [Fact]
    public async Task Capture_wraps_am_start_failure()
    {
        await using var phone = PhotoServer.Start((_, _) => Task.CompletedTask);
        var adb = new FakeAdbClient(phone.Port) { AmStartFails = true };
        var client = new PhotoClient(adb);

        var ex = await Assert.ThrowsAsync<PhotoException>(() => client.CaptureAsync(Serial, (_, _) => Task.CompletedTask));

        Assert.Contains("启动手机拍照页面失败", ex.Message);
        Assert.Empty(adb.ForwardSpecs);
        Assert.Equal(0, phone.Connections);
    }

    [Fact]
    public async Task Capture_respects_cancellation_and_cleans_up()
    {
        await using var phone = PhotoServer.Start(async (_, stream) =>
        {
            await WriteAsync(stream, "READY\n");
            await Task.Delay(1000);
        });
        var adb = new FakeAdbClient(phone.Port);
        var client = new PhotoClient(adb);
        using var cts = new CancellationTokenSource();

        var task = client.CaptureAsync(Serial, (_, _) => Task.CompletedTask, null, cts.Token);
        await Task.Delay(150);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal([phone.Port], adb.RemovedForwards);
    }
}
