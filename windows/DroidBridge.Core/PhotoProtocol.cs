namespace DroidBridge.Core;

/// <summary>照片协议 v1（protocol/photo-v1.md）常量。</summary>
public static class PhotoProtocol
{
    public const string ActivityComponent = "io.github.dboycht.droidbridge/.PhotoActivity";
    public const string SocketPrefix = "droidbridge.photo.v1.";
    public const int MaxLineBytes = 128;
    public const int MaxJpegBytes = 67108864;

    public static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ReconnectDelay = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan FirstLineTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ShutterWaitTimeout = TimeSpan.FromSeconds(125);
    public static readonly TimeSpan JpegTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

    public static string SocketName(string requestId) => SocketPrefix + requestId;

    public static string ForwardSpec(string requestId) => "localabstract:" + SocketName(requestId);
}

public sealed record PhotoTiming
{
    public TimeSpan ReconnectWindow { get; init; } = PhotoProtocol.ReconnectWindow;
    public TimeSpan ReconnectDelay { get; init; } = PhotoProtocol.ReconnectDelay;
    public TimeSpan ConnectTimeout { get; init; } = PhotoProtocol.ConnectTimeout;
    public TimeSpan FirstLineTimeout { get; init; } = PhotoProtocol.FirstLineTimeout;
    public TimeSpan ShutterWaitTimeout { get; init; } = PhotoProtocol.ShutterWaitTimeout;
    public TimeSpan JpegTimeout { get; init; } = PhotoProtocol.JpegTimeout;
    public TimeSpan ReplyTimeout { get; init; } = PhotoProtocol.ReplyTimeout;
}

public enum PhotoProgress
{
    Starting,
    WaitingForReady,
    WaitingForShutter,
    ReceivingJpeg,
    WritingClipboard,
    WritingReceipt,
}

public sealed record PhotoResult(int ByteCount, TimeSpan Elapsed);

public class PhotoException(string message, string? androidCode = null, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string? AndroidCode { get; } = androidCode;
}

/// <summary>手机端取消或本端取消拍照请求。</summary>
public sealed class PhotoCanceledException(string message = "已取消拍照")
    : PhotoException(message);
