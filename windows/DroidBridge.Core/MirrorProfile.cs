namespace DroidBridge.Core;

/// <summary>投屏档位，切换后下次投屏生效。</summary>
public sealed record MirrorProfile(string Id, string Label, int MaxSize, int MaxFps, string VideoBitRate)
{
    public static MirrorProfile Native { get; } = new("native", "原生 1:1", 0, 60, "24M");

    public static MirrorProfile Economy { get; } = new("economy", "省带宽", 1280, 30, "4M");

    public static MirrorProfile Balanced { get; } = new("balanced", "均衡", 1920, 60, "12M");

    public static MirrorProfile Detail { get; } = new("detail", "高清", 2560, 60, "24M");

    public static MirrorProfile HighRefresh { get; } = new("high_refresh", "高刷", 1920, 90, "20M");

    public static IReadOnlyList<MirrorProfile> All { get; } = [Economy, Balanced, Detail, HighRefresh, Native];

    public static MirrorProfile Default => Balanced;

    public bool Unscaled => MaxSize == 0;

    public string ResolutionLabel => Unscaled ? "原生分辨率优先" : $"长边上限 {MaxSize} px";

    public string DisplayName => $"{Label}（{ResolutionLabel} · {MaxFps} fps · {VideoBitRate}）";

    public override string ToString() => DisplayName;
}
