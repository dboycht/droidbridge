namespace DroidBridge.Core;

/// <summary>protocol/mirror-v1.md 的投屏档位：启动 scrcpy 时替换三个参数，切换后下次投屏生效。</summary>
public sealed record MirrorProfile(string Id, string Label, int MaxSize, int MaxFps, string VideoBitRate)
{
    public static MirrorProfile Economy { get; } = new("economy", "省带宽", 1280, 30, "4M");

    public static MirrorProfile Balanced { get; } = new("balanced", "均衡", 1920, 60, "12M");

    public static MirrorProfile Detail { get; } = new("detail", "高清", 2560, 60, "24M");

    public static MirrorProfile HighRefresh { get; } = new("high_refresh", "高刷", 1920, 90, "20M");

    public static IReadOnlyList<MirrorProfile> All { get; } = [Economy, Balanced, Detail, HighRefresh];

    public static MirrorProfile Default => Balanced;

    public string DisplayName => $"{Label}（{MaxSize} · {MaxFps}fps · {VideoBitRate}）";

    public override string ToString() => DisplayName;
}
