using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DroidBridge.Core;

/// <summary>
/// 按 protocol/webcam-v1.md 建立 USB 摄像头流：启动 WebcamActivity、单次转发、
/// READY + H264 协商行，之后按 16 字节大端头读取视频包。
/// </summary>
public sealed class WebcamClient
{
    private readonly AdbClient _adb;
    private readonly WebcamTiming _timing;

    public WebcamClient(AdbClient adb, WebcamTiming? timing = null)
    {
        _adb = adb;
        _timing = timing ?? new WebcamTiming();
    }

    public Task<WebcamConnection> ConnectAsync(
        string serial,
        string lens,
        Action<WebcamProgress>? onProgress = null,
        CancellationToken cancellationToken = default) =>
        ConnectAsync(serial, lens, WebcamProfile.Default, onProgress, cancellationToken);

    /// <summary>
    /// 建立摄像头流。<paramref name="profile"/> 非 null 时在启动命令追加 <c>--es profile ID</c>；
    /// 为 null 时不传 profile（用于验证旧客户端/手机端默认档位）。
    /// </summary>
    public async Task<WebcamConnection> ConnectAsync(
        string serial,
        string lens,
        WebcamProfile? profile,
        Action<WebcamProgress>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            throw new ArgumentException("设备序列号不能为空。", nameof(serial));
        }

        if (lens is not ("back" or "front"))
        {
            throw new ArgumentException("lens 只能是 back 或 front。", nameof(lens));
        }

        var requestId = Guid.NewGuid().ToString("N");
        var forwardSpec = WebcamProtocol.ForwardSpec(requestId);
        int? port = null;
        var launchRejected = false;
        var tcpConnected = false;
        TcpClient? client = null;
        onProgress?.Invoke(WebcamProgress.Starting);
        List<string> extras = ["--es", "request", requestId, "--es", "lens", lens];
        if (profile is not null)
        {
            extras.AddRange(["--es", "profile", profile.Id]);
        }

        try
        {
            try
            {
                await _adb.StartActivityWithExtrasAsync(
                    serial,
                    WebcamProtocol.ActivityComponent,
                    extras,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (AdbException ex)
            {
                launchRejected = true;
                throw new WebcamException($"启动手机摄像头页面失败：{ex.Message}", innerException: ex);
            }

            onProgress?.Invoke(WebcamProgress.WaitingForReady);
            try
            {
                port = await _adb.CreateForwardAsync(serial, forwardSpec, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AdbException ex)
            {
                throw new WebcamException($"创建摄像头转发失败：{ex.Message}", innerException: ex);
            }

            client = await ConnectReadyAsync(port.Value, () => tcpConnected = true, cancellationToken).ConfigureAwait(false);
            var stream = client.GetStream();

            onProgress?.Invoke(WebcamProgress.WaitingForStart);
            var line = await ReadRequiredLineAsync(
                stream,
                _timing.NegotiationTimeout,
                "等待手机开启摄像头超时",
                cancellationToken).ConfigureAwait(false);
            ThrowIfTerminal(line);
            var info = ParseH264Line(line);

            onProgress?.Invoke(WebcamProgress.Streaming);
            var connection = new WebcamConnection(
                _adb,
                serial,
                requestId,
                port.Value,
                client,
                info,
                _timing);
            client = null;
            port = null;
            return connection;
        }
        finally
        {
            client?.Dispose();
            if (!tcpConnected && !launchRejected)
            {
                await PeerConnectionKick.TryKickAsync(_adb, serial, forwardSpec, port).ConfigureAwait(false);
            }

            if (port is int createdPort)
            {
                await _adb.RemoveForwardQuietlyAsync(serial, createdPort, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task<TcpClient> ConnectReadyAsync(
        int port,
        Action onTcpConnected,
        CancellationToken cancellationToken)
    {
        var window = System.Diagnostics.Stopwatch.StartNew();
        Exception? lastError = null;

        while (window.Elapsed < _timing.ReconnectWindow)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var client = new TcpClient { NoDelay = true };
            try
            {
                var remaining = _timing.ReconnectWindow - window.Elapsed;
                var connectTimeout = remaining < _timing.ConnectTimeout ? remaining : _timing.ConnectTimeout;
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    connectCts.CancelAfter(connectTimeout);
                    try
                    {
                        await client.ConnectAsync(IPAddress.Loopback, port, connectCts.Token).ConfigureAwait(false);
                        onTcpConnected();
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new SocketException((int)SocketError.TimedOut);
                    }
                }

                string? line;
                try
                {
                    line = await ReadLineAsync(client.GetStream(), _timing.FirstLineTimeout, "等待摄像头通道首行超时", cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                {
                    line = null;
                }

                if (line is null)
                {
                    client.Dispose();
                    lastError = new WebcamException("摄像头通道在首行前关闭");
                }
                else
                {
                    try
                    {
                        ThrowIfTerminal(line);
                    }
                    catch (WebcamException ex)
                    {
                        ex.IsFirstLineError = true;
                        throw;
                    }

                    if (!string.Equals(line, "READY", StringComparison.Ordinal))
                    {
                        client.Dispose();
                        throw new WebcamException($"摄像头通道首行非法：{line}");
                    }

                    return client;
                }
            }
            catch (SocketException ex)
            {
                client.Dispose();
                lastError = ex;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                client.Dispose();
                throw;
            }
            catch (WebcamException)
            {
                client.Dispose();
                throw;
            }

            var remainingAfter = _timing.ReconnectWindow - window.Elapsed;
            if (remainingAfter <= TimeSpan.Zero)
            {
                break;
            }

            var delay = remainingAfter < _timing.ReconnectDelay ? remainingAfter : _timing.ReconnectDelay;
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        throw new WebcamException("连接摄像头通道超时", innerException: lastError);
    }

    private static void ThrowIfTerminal(string line)
    {
        if (string.Equals(line, "ERROR", StringComparison.Ordinal))
        {
            throw new WebcamException("手机端报告摄像头错误");
        }

        if (!line.StartsWith("ERROR ", StringComparison.Ordinal))
        {
            return;
        }

        var code = line["ERROR ".Length..];
        var message = code switch
        {
            "session" => "无法开始摄像头会话（请确认控制连接在线且没有其他拍照/摄像头请求）",
            "permission" => "未获得相机权限",
            "camera" => "所选摄像头不可用",
            _ => $"手机端摄像头错误：{code}",
        };
        throw new WebcamException(message, code);
    }

    private static WebcamInfo ParseH264Line(string line)
    {
        var tokens = line.Split(' ');
        if (tokens.Length != 4 ||
            !string.Equals(tokens[0], "H264", StringComparison.Ordinal) ||
            !int.TryParse(tokens[1], out var width) ||
            !int.TryParse(tokens[2], out var height) ||
            !int.TryParse(tokens[3], out var fps) ||
            width is < 2 or > 8192 || height is < 2 or > 8192 || fps is < 1 or > 240 ||
            width % 2 != 0 || height % 2 != 0)
        {
            throw new WebcamException($"摄像头规格行非法：{line}");
        }

        return new WebcamInfo(width, height, fps);
    }

    private async Task<string> ReadRequiredLineAsync(Stream stream, TimeSpan timeout, string timeoutMessage, CancellationToken cancellationToken)
    {
        string? line;
        try
        {
            line = await ReadLineAsync(stream, timeout, timeoutMessage, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new WebcamException("摄像头通道连接已关闭", innerException: ex);
        }

        return line ?? throw new WebcamException("摄像头通道连接已关闭");
    }

    private static async Task<string?> ReadLineAsync(Stream stream, TimeSpan timeout, string timeoutMessage, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var buffer = new byte[WebcamProtocol.MaxLineBytes + 2];
        var length = 0;
        var one = new byte[1];

        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(one.AsMemory(0, 1), timeoutCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    if (length == 0)
                    {
                        return null;
                    }

                    throw new WebcamException("摄像头通道消息不完整");
                }

                var value = one[0];
                if (value == (byte)'\n')
                {
                    var span = buffer.AsSpan(0, length);
                    if (length > 0 && buffer[length - 1] == (byte)'\r')
                    {
                        span = span[..^1];
                    }

                    if (span.Length > WebcamProtocol.MaxLineBytes)
                    {
                        throw new WebcamException("摄像头通道消息过长");
                    }

                    foreach (var b in span)
                    {
                        if (b < 0x20 || b > 0x7E)
                        {
                            throw new WebcamException("摄像头通道消息不是 ASCII 文本");
                        }
                    }

                    return Encoding.ASCII.GetString(span);
                }

                if (length >= WebcamProtocol.MaxLineBytes + 1)
                {
                    throw new WebcamException("摄像头通道消息过长");
                }

                buffer[length++] = value;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new WebcamException(timeoutMessage);
        }
    }
}

/// <summary>一条已建立的摄像头视频流，读取视频包并在停止时清理本次转发。</summary>
public sealed class WebcamConnection
{
    private readonly AdbClient _adb;
    private readonly string _serial;
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly WebcamTiming _timing;
    private int _disposed;

    internal WebcamConnection(
        AdbClient adb,
        string serial,
        string requestId,
        int localPort,
        TcpClient client,
        WebcamInfo info,
        WebcamTiming timing)
    {
        _adb = adb;
        _serial = serial;
        _client = client;
        _stream = client.GetStream();
        _timing = timing;
        RequestId = requestId;
        LocalPort = localPort;
        Info = info;
    }

    public string RequestId { get; }

    public int LocalPort { get; }

    public WebcamInfo Info { get; }

    /// <summary>
    /// 读取下一个视频包；在包边界遇到 EOF 返回 null。
    /// 非法长度/数据不完整/10 秒无数据抛出 WebcamException。
    /// </summary>
    public async Task<WebcamPacket?> ReadPacketAsync(CancellationToken cancellationToken = default)
    {
        var header = new byte[WebcamProtocol.HeaderBytes];
        if (!await ReadExactAsync(header, cleanEofAtStart: true, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
        var flags = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4));
        var timestamp = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8, 8));
        if (length < WebcamProtocol.MinPacketBytes || length > WebcamProtocol.MaxPacketBytes)
        {
            throw new WebcamException($"非法视频包长度：{length}");
        }

        var payload = new byte[length];
        await ReadExactAsync(payload, cleanEofAtStart: false, cancellationToken).ConfigureAwait(false);
        return new WebcamPacket(payload, flags, timestamp);
    }

    /// <summary>关闭双向套接字并移除本次创建的转发（幂等）。</summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _client.Dispose();
        }
        catch (Exception)
        {
            // 套接字已关闭。
        }

        await _adb.RemoveForwardQuietlyAsync(_serial, LocalPort, CancellationToken.None).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task<bool> ReadExactAsync(Memory<byte> buffer, bool cleanEofAtStart, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_timing.IdleTimeout);
            int read;
            try
            {
                read = await _stream.ReadAsync(buffer[offset..], timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new WebcamException("视频连续 10 秒无数据");
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                throw new WebcamException("摄像头连接已关闭", innerException: ex);
            }

            if (read == 0)
            {
                if (offset == 0 && cleanEofAtStart)
                {
                    return false;
                }

                throw new WebcamException("摄像头数据不完整");
            }

            offset += read;
        }

        return true;
    }
}
