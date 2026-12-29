namespace DroidBridge.Core;

/// <summary>功能提示阶段：把准备、运行、完成、取消、失败和普通提示区分开（配色 + 文字标签双通道）。</summary>
public enum FeatureNoticePhase
{
    Info,
    Preparing,
    Running,
    Success,
    Cancelled,
    Error,
}

public sealed record NoticePalette(
    string BadgeText,
    string BackgroundHex,
    string BorderHex,
    string ForegroundHex,
    string BadgeBackgroundHex)
{
    public static NoticePalette For(FeatureNoticePhase phase) => phase switch
    {
        FeatureNoticePhase.Preparing => new("准备", "#EFF6FF", "#BFDBFE", "#1D4ED8", "#DBEAFE"),
        FeatureNoticePhase.Running => new("运行", "#ECFDF5", "#A7F3D0", "#047857", "#D1FAE5"),
        FeatureNoticePhase.Success => new("完成", "#F0FDF4", "#BBF7D0", "#166534", "#DCFCE7"),
        FeatureNoticePhase.Cancelled => new("取消", "#FFFBEB", "#FDE68A", "#92400E", "#FEF3C7"),
        FeatureNoticePhase.Error => new("失败", "#FEF2F2", "#FECACA", "#B91C1C", "#FEE2E2"),
        _ => new("提示", "#F8FAFC", "#CBD5E1", "#334155", "#E2E8F0"),
    };
}

public enum FeatureConnectionPhase
{
    Idle,
    Connecting,
    Connected,
}

public enum MirrorRunState
{
    Off,
    Starting,
    Running,
    Closing,
}

public sealed record FeatureGateInput(
    FeatureConnectionPhase Phase,
    bool HasSelectedDevice,
    bool HasAuthorizedDevice,
    bool PhotoActive,
    bool PhotoCancelRequested,
    bool WebcamActive,
    bool WebcamCancelRequested,
    bool WebcamLensSwitching,
    MirrorRunState Mirror);

public sealed record FeatureButtonState(bool Enabled, string Content, string? DisabledReason, string ToolTip);

public sealed record FeatureGateResult(
    FeatureButtonState Mirror,
    FeatureButtonState Photo,
    FeatureButtonState Camera,
    FeatureButtonState Lens,
    string? MutualExclusionBannerText);

/// <summary>
/// 5.4 统一功能按钮门控与禁用原因：投屏可与拍照/摄像头并行；拍照与摄像头全程互斥（含取消后资源释放期）。
/// 所有禁用项均返回非空的人类可读原因，供按钮 ToolTip 与界面常驻原因提示条共用。
/// </summary>
public static class FeatureGate
{
    public static FeatureGateResult Evaluate(FeatureGateInput input)
    {
        var sessionReason = input.Phase switch
        {
            FeatureConnectionPhase.Connecting => "正在建立控制连接，连接完成后才能使用该功能",
            _ when !input.HasAuthorizedDevice => input.HasSelectedDevice
                ? "所选设备尚未授权 USB 调试，请先在手机上允许调试授权并刷新"
                : "尚未选择已授权设备：请先通过 USB 连接手机、允许 USB 调试并选中设备",
            _ => "尚未连接设备控制通道：请点击上方「发起握手」，连接成功后即可使用",
        };

        // 投屏：不受相机互斥影响，只受控制会话与自身启动/关闭状态限制。
        var mirror = input.Phase != FeatureConnectionPhase.Connected
            ? new FeatureButtonState(false, "开启投屏", sessionReason, sessionReason)
            : input.Mirror switch
            {
                MirrorRunState.Starting => new FeatureButtonState(false, "正在启动…", "投屏正在启动，请稍候", "正在启动 scrcpy 投屏窗口…"),
                MirrorRunState.Closing => new FeatureButtonState(false, "正在关闭…", "投屏正在关闭并清理资源，请稍候", "正在关闭投屏窗口…"),
                MirrorRunState.Running => new FeatureButtonState(true, "停止投屏", null, "关闭电脑端投屏窗口；不影响手机控制连接、拍照或摄像头"),
                _ => new FeatureButtonState(true, "开启投屏", null, "在独立窗口投屏并支持鼠标操作；可与拍照、摄像头同时运行；档位在下次开启时生效"),
            };

        FeatureButtonState photo;
        if (input.Phase != FeatureConnectionPhase.Connected)
        {
            photo = new FeatureButtonState(false, "开始拍照", sessionReason, sessionReason);
        }
        else if (input.PhotoActive)
        {
            photo = input.PhotoCancelRequested
                ? new FeatureButtonState(false, "正在取消…", "正在取消拍照并释放相机与转发资源，请稍候", "正在取消并释放资源…")
                : new FeatureButtonState(true, "取消拍照", null, "取消本次拍照请求；已开启的投屏与心跳会继续保留");
        }
        else if (input.WebcamActive)
        {
            var reason = input.WebcamCancelRequested
                ? "摄像头正在停止并释放相机资源（与拍照互斥），释放完成后即可拍照"
                : "摄像头正在使用相机，拍照与摄像头互斥；停止摄像头并等待资源释放后可拍照";
            photo = new FeatureButtonState(false, "开始拍照", reason, reason);
        }
        else
        {
            photo = new FeatureButtonState(true, "开始拍照", null, "拉起手机拍照页，原图直接复制到电脑剪贴板（不保存到相册）；与摄像头互斥，可与投屏同时运行");
        }

        FeatureButtonState camera;
        if (input.Phase != FeatureConnectionPhase.Connected)
        {
            camera = new FeatureButtonState(false, "开启摄像头", sessionReason, sessionReason);
        }
        else if (input.WebcamActive)
        {
            camera = input.WebcamCancelRequested
                ? new FeatureButtonState(
                    false,
                    input.WebcamLensSwitching ? "正在切换…" : "正在停止…",
                    input.WebcamLensSwitching ? "正在切换镜头：等待旧流释放后自动按新镜头重开" : "正在停止摄像头并释放解码与虚拟摄像头资源，请稍候",
                    "正在清理资源…")
                : new FeatureButtonState(true, "停止摄像头", null, "停止摄像头推流并释放虚拟摄像头与转发；已开启的投屏与心跳会继续保留");
        }
        else if (input.PhotoActive)
        {
            var reason = input.PhotoCancelRequested
                ? "拍照正在取消并释放相机资源（与摄像头互斥），释放完成后即可开启摄像头"
                : "拍照正在使用相机，摄像头与拍照互斥；完成或取消拍照后可开启摄像头";
            camera = new FeatureButtonState(false, "开启摄像头", reason, reason);
        }
        else
        {
            camera = new FeatureButtonState(true, "开启摄像头", null, "开启手机摄像头并输出到 Windows 虚拟摄像头（固定 1280×720@30）；与拍照互斥，可与投屏同时运行");
        }

        FeatureButtonState lens;
        if (input.Phase != FeatureConnectionPhase.Connected)
        {
            lens = new FeatureButtonState(false, "镜头", sessionReason, sessionReason);
        }
        else if (input.PhotoActive)
        {
            var reason = "拍照进行中或正在释放资源，期间不可切换镜头（拍照与摄像头互斥）";
            lens = new FeatureButtonState(false, "镜头", reason, reason);
        }
        else
        {
            var tip = input.WebcamActive
                ? "摄像头运行中切换镜头会自动停止旧流并重新开启（快速连续切换自动合并为最后一次选择）"
                : "预选开启摄像头时使用的镜头；开启后也可随时切换";
            lens = new FeatureButtonState(true, "镜头", null, tip);
        }

        string? banner = null;
        if (input.Phase == FeatureConnectionPhase.Connected)
        {
            if (input.PhotoActive)
            {
                banner = camera.DisabledReason;
            }
            else if (input.WebcamActive)
            {
                banner = photo.DisabledReason;
            }
        }

        return new FeatureGateResult(mirror, photo, camera, lens, banner);
    }

    public static string MirrorOptionSummary(MirrorProfile profile) =>
        $"上限 {profile.MaxSize} · {profile.MaxFps} fps · 码率目标 {profile.VideoBitRate}（下次开启投屏生效）";

    public static string WebcamOptionSummary(WebcamProfile profile) =>
        $"采集目标 {profile.Width}×{profile.Height}@{profile.Fps} · {profile.Mbps}M（重启摄像头生效）";
}
