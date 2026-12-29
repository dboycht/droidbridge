using System.Net.Sockets;
using System.Text;

namespace DroidBridge.Core;

/// <summary>一条控制通道会话：JSON 行握手、ping/pong 心跳与超时控制。</summary>
public sealed class ControlSession(Stream stream, string appVersion)
{
    private readonly JsonLineReader _reader = new(stream);
    private readonly Stream _stream = stream;

    public string AppVersion { get; } = appVersion;

    public TimeSpan WelcomeTimeout { get; init; } = ControlProtocol.WelcomeTimeout;

    public TimeSpan HeartbeatInterval { get; init; } = ControlProtocol.HeartbeatInterval;

    public TimeSpan PongTimeout { get; init; } = ControlProtocol.PongTimeout;

    /// <summary>发送 hello 并等待 welcome；显式 error 抛 ControlRemoteErrorException。</summary>
    public async Task<WelcomeMessage> HandshakeAsync(CancellationToken cancellationToken)
    {
        await SendAsync(ControlMessages.Hello(AppVersion), cancellationToken).ConfigureAwait(false);

        var line = await ReadLineWithTimeoutAsync(WelcomeTimeout, cancellationToken, "等待 welcome 超时")
            .ConfigureAwait(false);
        var message = ControlMessages.Parse(line);
        return message switch
        {
            ErrorMessage error => throw new ControlRemoteErrorException(error.Code, $"对端返回错误：{error.Code}"),
            WelcomeMessage welcome when welcome.Version == ControlProtocol.Version => welcome,
            WelcomeMessage welcome => throw new ControlProtocolException($"welcome 协议版本不符：{welcome.Version}"),
            _ => throw new ControlProtocolException("握手时期望收到 welcome"),
        };
    }

    /// <summary>
    /// 每 HeartbeatInterval 发送一次 ping，并须在 PongTimeout 内收到同 id 的 pong；
    /// 直到取消或连接异常。
    /// </summary>
    public async Task HeartbeatLoopAsync(Action<long>? onPong, CancellationToken cancellationToken)
    {
        long id = 1;
        while (true)
        {
            await Task.Delay(HeartbeatInterval, cancellationToken).ConfigureAwait(false);
            await SendAsync(ControlMessages.Ping(id), cancellationToken).ConfigureAwait(false);

            var line = await ReadLineWithTimeoutAsync(PongTimeout, cancellationToken, "等待 pong 超时")
                .ConfigureAwait(false);
            var message = ControlMessages.Parse(line);
            if (message is ErrorMessage error)
            {
                throw new ControlRemoteErrorException(error.Code, $"心跳期间对端返回错误：{error.Code}");
            }

            if (message is not PongMessage pong)
            {
                throw new ControlProtocolException("心跳时期望收到 pong");
            }

            if (pong.Id != id)
            {
                throw new ControlProtocolException($"pong id 不匹配：期望 {id}，收到 {pong.Id}");
            }

            onPong?.Invoke(id);
            id++;
        }
    }

    private async Task SendAsync(string message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(message + "\n");
        try
        {
            await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new ControlConnectionClosedException("发送消息失败，连接已关闭", ex);
        }
    }

    private async Task<string> ReadLineWithTimeoutAsync(TimeSpan timeout, CancellationToken cancellationToken, string timeoutMessage)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        string? line;
        try
        {
            line = await _reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ControlTimeoutException(timeoutMessage);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new ControlConnectionClosedException("连接已关闭", ex);
        }

        if (line is null)
        {
            throw new ControlConnectionClosedException("对端关闭连接");
        }

        return line;
    }
}
