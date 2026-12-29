namespace DroidBridge.Core;

/// <summary>摄像头协议 v1（protocol/webcam-v1.md）常量与数据类型。</summary>
public static class WebcamProtocol
{
    public const string ActivityComponent = "io.github.dboycht.droidbridge/.WebcamActivity";
    public const string SocketPrefix = "droidbridge.webcam.v1.";
    public const int MaxLineBytes = 128;
    public const int HeaderBytes = 16;
    public const int MinPacketBytes = 1;
    public const int MaxPacketBytes = 8388608;
    public const int CanvasWidth = 1280;
    public const int CanvasHeight = 720;

    public static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ReconnectDelay = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan FirstLineTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan NegotiationTimeout = TimeSpan.FromSeconds(125);
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(10);

    public static string SocketName(string requestId) => SocketPrefix + requestId;

    public static string ForwardSpec(string requestId) => "localabstract:" + SocketName(requestId);
}

public sealed record WebcamTiming
{
    public TimeSpan ReconnectWindow { get; init; } = WebcamProtocol.ReconnectWindow;
    public TimeSpan ReconnectDelay { get; init; } = WebcamProtocol.ReconnectDelay;
    public TimeSpan ConnectTimeout { get; init; } = WebcamProtocol.ConnectTimeout;
    public TimeSpan FirstLineTimeout { get; init; } = WebcamProtocol.FirstLineTimeout;
    public TimeSpan NegotiationTimeout { get; init; } = WebcamProtocol.NegotiationTimeout;
    public TimeSpan IdleTimeout { get; init; } = WebcamProtocol.IdleTimeout;
}

public enum WebcamProgress
{
    Starting,
    WaitingForReady,
    WaitingForStart,
    Streaming,
}

public sealed record WebcamInfo(int Width, int Height, int Fps);

/// <summary>一个视频包：16 字节大端头之后的 Annex B H.264 数据。</summary>
public readonly record struct WebcamPacket(byte[] Payload, uint Flags, long Timestamp)
{
    public bool IsKeyFrame => (Flags & 1) != 0;

    public bool IsConfig => (Flags & 2) != 0;

    /// <summary>顺时针 90° 次数（0..3）。</summary>
    public int RotationTurns => (int)((Flags >> 8) & 3);

    public int RotationDegrees => RotationTurns * 90;
}

public sealed class WebcamException(string message, string? androidCode = null, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string? AndroidCode { get; } = androidCode;

    /// <summary>是否为通道首行返回的协议错误（用于区分仅允许镜头切换重试的首行 ERROR session）。</summary>
    public bool IsFirstLineError { get; internal set; }
}
