namespace DroidBridge.Core;

/// <summary>控制协议 v1 常量（见 protocol/control-v1.md）。</summary>
public static class ControlProtocol
{
    public const int Version = 1;
    public const string ActivityComponent = "io.github.dboycht.droidbridge/.MainActivity";
    public const string LocalSocketName = "droidbridge.control.v1";
    public const string ForwardSpec = "localabstract:" + LocalSocketName;
    public const int MaxLineBytes = 4096;

    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan WelcomeTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan PongTimeout = TimeSpan.FromSeconds(3);
    public static readonly IReadOnlyList<TimeSpan> RetryDelays =
    [
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromMilliseconds(1000),
        TimeSpan.FromMilliseconds(2000),
    ];
}

/// <summary>控制通道的时序参数，单测可缩短。</summary>
public sealed record ControlTiming
{
    public TimeSpan ConnectTimeout { get; init; } = ControlProtocol.ConnectTimeout;
    public TimeSpan WelcomeTimeout { get; init; } = ControlProtocol.WelcomeTimeout;
    public TimeSpan HeartbeatInterval { get; init; } = ControlProtocol.HeartbeatInterval;
    public TimeSpan PongTimeout { get; init; } = ControlProtocol.PongTimeout;
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = ControlProtocol.RetryDelays;
}
