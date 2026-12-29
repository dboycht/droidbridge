using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DroidBridge.Core;

/// <summary>
/// 按 protocol/photo-v1.md 执行一次拍照回传：启动 PhotoActivity、建立单次转发、
/// 接收 READY/JPEG 原图，交由回调写入剪贴板后回执 OK/ERROR，所有退出路径清理连接与转发。
/// </summary>
public sealed class PhotoClient
{
    private readonly AdbClient _adb;
    private readonly PhotoTiming _timing;

    public PhotoClient(AdbClient adb, PhotoTiming? timing = null)
    {
        _adb = adb;
        _timing = timing ?? new PhotoTiming();
    }

    public async Task<PhotoResult> CaptureAsync(
        string serial,
        Func<byte[], CancellationToken, Task> storeJpeg,
        Action<PhotoProgress>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            throw new ArgumentException("设备序列号不能为空。", nameof(serial));
        }

        var requestId = Guid.NewGuid().ToString("N");
        var forwardSpec = PhotoProtocol.ForwardSpec(requestId);
        var stopwatch = Stopwatch.StartNew();
        int? port = null;
        var launchRejected = false;
        var tcpConnected = false;

        TcpClient? client = null;
        onProgress?.Invoke(PhotoProgress.Starting);
        try
        {
            try
            {
                await _adb.StartActivityWithExtrasAsync(
                    serial,
                    PhotoProtocol.ActivityComponent,
                    ["--es", "request", requestId],
                    cancellationToken).ConfigureAwait(false);
            }
            catch (AdbException ex)
            {
                launchRejected = true;
                throw new PhotoException($"启动手机拍照页面失败：{ex.Message}", innerException: ex);
            }

            onProgress?.Invoke(PhotoProgress.WaitingForReady);
            try
            {
                port = await _adb.CreateForwardAsync(serial, forwardSpec, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AdbException ex)
            {
                throw new PhotoException($"创建照片转发失败：{ex.Message}", innerException: ex);
            }

            client = await ConnectReadyAsync(port.Value, () => tcpConnected = true, cancellationToken).ConfigureAwait(false);
            var stream = client.GetStream();

            onProgress?.Invoke(PhotoProgress.WaitingForShutter);
            var header = await ReadRequiredLineAsync(stream, _timing.ShutterWaitTimeout, "等待手机拍照超时", cancellationToken)
                .ConfigureAwait(false);
            ThrowIfTerminal(header);
            var size = ParseJpegHeader(header);

            onProgress?.Invoke(PhotoProgress.ReceivingJpeg);
            var jpeg = await ReadExactAsync(stream, size, _timing.JpegTimeout, cancellationToken).ConfigureAwait(false);

            onProgress?.Invoke(PhotoProgress.WritingClipboard);
            Exception? storeError = null;
            try
            {
                await storeJpeg(jpeg, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                storeError = ex;
            }

            if (storeError is not null)
            {
                await TrySendLineAsync(stream, "ERROR", CancellationToken.None).ConfigureAwait(false);
                throw new PhotoException($"写入剪贴板失败：{storeError.Message}", innerException: storeError);
            }

            onProgress?.Invoke(PhotoProgress.WritingReceipt);
            try
            {
                await WriteLineAsync(stream, "OK", _timing.ReplyTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is PhotoException or IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                throw new PhotoException("照片已写入剪贴板，但回执发送失败", innerException: ex);
            }

            return new PhotoResult(size, stopwatch.Elapsed);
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
        var window = Stopwatch.StartNew();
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
                    line = await ReadLineAsync(client.GetStream(), _timing.FirstLineTimeout, "等待照片通道首行超时", cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                {
                    line = null;
                }

                if (line is null)
                {
                    // 首行前 EOF：关闭后在窗口内重连同一端口。
                    client.Dispose();
                    lastError = new PhotoException("照片通道在首行前关闭");
                }
                else
                {
                    ThrowIfTerminal(line);
                    if (!string.Equals(line, "READY", StringComparison.Ordinal))
                    {
                        client.Dispose();
                        throw new PhotoException($"照片通道首行非法：{line}");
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
            catch (PhotoException)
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

        throw new PhotoException("连接照片通道超时", innerException: lastError);
    }

    private static void ThrowIfTerminal(string line)
    {
        if (string.Equals(line, "CANCEL", StringComparison.Ordinal))
        {
            throw new PhotoCanceledException();
        }

        if (string.Equals(line, "ERROR", StringComparison.Ordinal))
        {
            throw new PhotoException("手机端报告拍照错误");
        }

        if (line.StartsWith("ERROR ", StringComparison.Ordinal))
        {
            var code = line["ERROR ".Length..];
            var message = code switch
            {
                "permission" => "未获得相机权限",
                "camera" => "相机不可用或拍照失败",
                "size" => "照片大小超出范围",
                "session" => "无法开始拍照会话（请确认控制连接在线且没有其他拍照请求）",
                _ => $"手机端拍照错误：{code}",
            };
            throw new PhotoException(message, androidCode: code);
        }
    }

    private static int ParseJpegHeader(string line)
    {
        const string prefix = "JPEG ";
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new PhotoException($"照片通道消息非法：{line}");
        }

        var number = line[prefix.Length..];
        if (number.Length is 0 or > 8 || !number.All(char.IsAsciiDigit))
        {
            throw new PhotoException("照片大小字段非法");
        }

        if (!int.TryParse(number, out var size) || size < 1 || size > PhotoProtocol.MaxJpegBytes)
        {
            throw new PhotoException("照片大小超出范围");
        }

        return size;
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
            throw new PhotoException("照片通道连接已关闭", innerException: ex);
        }

        return line ?? throw new PhotoException("照片通道连接已关闭");
    }

    /// <summary>逐字节读到 LF，不预读 JPEG 二进制；超时/超长/非 ASCII 抛 PhotoException；EOF 返回 null。</summary>
    private async Task<string?> ReadLineAsync(Stream stream, TimeSpan timeout, string timeoutMessage, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var buffer = new byte[PhotoProtocol.MaxLineBytes + 2];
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

                    throw new PhotoException("照片通道消息不完整");
                }

                var value = one[0];
                if (value == (byte)'\n')
                {
                    var span = buffer.AsSpan(0, length);
                    if (length > 0 && buffer[length - 1] == (byte)'\r')
                    {
                        span = span[..^1];
                    }

                    if (span.Length > PhotoProtocol.MaxLineBytes)
                    {
                        throw new PhotoException("照片通道消息过长");
                    }

                    foreach (var b in span)
                    {
                        if (b < 0x20 || b > 0x7E)
                        {
                            throw new PhotoException("照片通道消息不是 ASCII 文本");
                        }
                    }

                    return Encoding.ASCII.GetString(span);
                }

                if (length >= PhotoProtocol.MaxLineBytes + 1)
                {
                    throw new PhotoException("照片通道消息过长");
                }

                buffer[length++] = value;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PhotoException(timeoutMessage);
        }
    }

    private async Task<byte[]> ReadExactAsync(Stream stream, int length, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var buffer = new byte[length];
        var offset = 0;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            while (offset < length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), timeoutCts.Token)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    throw new PhotoException("照片数据不完整");
                }

                offset += read;
            }

            return buffer;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PhotoException("接收照片超时");
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new PhotoException("照片通道连接已关闭", innerException: ex);
        }
    }

    private async Task WriteLineAsync(Stream stream, string line, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var bytes = Encoding.ASCII.GetBytes(line + "\n");
        try
        {
            await stream.WriteAsync(bytes, timeoutCts.Token).ConfigureAwait(false);
            await stream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PhotoException("发送照片回执超时");
        }
    }

    private async Task TrySendLineAsync(Stream stream, string line, CancellationToken cancellationToken)
    {
        try
        {
            await WriteLineAsync(stream, line, _timing.ReplyTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 回执失败不覆盖原始错误。
        }
    }
}
