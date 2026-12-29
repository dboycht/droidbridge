namespace DroidBridge.Core;

/// <summary>protocol/webcam-v1.md 的摄像头档位；ID 为协议 --es profile 的取值，省略或未知沿用 Balanced。</summary>
public sealed record WebcamProfile(string Id, string Label, int Width, int Height, int Fps, int Mbps)
{
    public static WebcamProfile Economy { get; } = new("economy", "省带宽", 1280, 720, 15, 2);

    public static WebcamProfile Smooth { get; } = new("smooth", "轻量流畅", 1280, 720, 30, 4);

    public static WebcamProfile Balanced { get; } = new("balanced", "均衡", 1920, 1080, 30, 8);

    public static WebcamProfile Detail { get; } = new("detail", "高清", 1920, 1080, 30, 12);

    public static IReadOnlyList<WebcamProfile> All { get; } = [Economy, Smooth, Balanced, Detail];

    public static WebcamProfile Default => Balanced;

    public static WebcamProfile Parse(string? id) =>
        All.FirstOrDefault(profile => profile.Id == id) ?? Default;

    public string DisplayName => $"{Label}（{Width}×{Height} · {Fps}fps · {Mbps}M）";

    public override string ToString() => DisplayName;
}
