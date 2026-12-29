using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class FeatureUiStateTests
{
    [Theory]
    [InlineData(FeatureNoticePhase.Preparing, "准备")]
    [InlineData(FeatureNoticePhase.Running, "运行")]
    [InlineData(FeatureNoticePhase.Success, "完成")]
    [InlineData(FeatureNoticePhase.Cancelled, "取消")]
    [InlineData(FeatureNoticePhase.Error, "失败")]
    public void Notice_phases_have_expected_badge_text(FeatureNoticePhase phase, string badge)
    {
        Assert.Equal(badge, NoticePalette.For(phase).BadgeText);
    }

    [Fact]
    public void Notice_palettes_are_distinct_for_preparing_running_cancelled_failed()
    {
        var phases = new[] { FeatureNoticePhase.Preparing, FeatureNoticePhase.Running, FeatureNoticePhase.Cancelled, FeatureNoticePhase.Error };
        var backgrounds = phases.Select(p => NoticePalette.For(p).BackgroundHex).ToArray();
        Assert.Equal(phases.Length, backgrounds.Distinct().Count());
        foreach (var p in phases)
        {
            Assert.StartsWith("#", NoticePalette.For(p).ForegroundHex);
            Assert.NotEqual(NoticePalette.For(p).BackgroundHex, NoticePalette.For(p).ForegroundHex);
        }
    }

    private static FeatureGateInput ConnectedIdle() =>
        new(FeatureConnectionPhase.Connected, true, true, false, false, false, false, false, MirrorRunState.Off);

    [Fact]
    public void Connected_idle_enables_all_features_and_lens_preselection()
    {
        var r = FeatureGate.Evaluate(ConnectedIdle());
        Assert.True(r.Mirror.Enabled);
        Assert.True(r.Photo.Enabled);
        Assert.True(r.Camera.Enabled);
        Assert.True(r.Lens.Enabled);
        Assert.Null(r.MutualExclusionBannerText);
    }

    [Theory]
    [InlineData(FeatureConnectionPhase.Idle)]
    [InlineData(FeatureConnectionPhase.Connecting)]
    public void Disconnected_states_disable_all_feature_buttons_with_reasons(FeatureConnectionPhase phase)
    {
        var input = ConnectedIdle() with
        {
            Phase = phase,
            Mirror = MirrorRunState.Running,
        };
        var r = FeatureGate.Evaluate(input);
        foreach (var b in new[] { r.Mirror, r.Photo, r.Camera, r.Lens })
        {
            Assert.False(b.Enabled);
            Assert.False(string.IsNullOrWhiteSpace(b.DisabledReason));
            Assert.Equal(b.DisabledReason, b.ToolTip);
        }
        Assert.False(string.IsNullOrWhiteSpace(r.Mirror.DisabledReason));
    }

    [Fact]
    public void Unauthorized_device_reason_mentions_authorization()
    {
        var input = ConnectedIdle() with { Phase = FeatureConnectionPhase.Idle, HasAuthorizedDevice = false };
        var r = FeatureGate.Evaluate(input);
        Assert.Contains("授权", r.Mirror.DisabledReason);
    }

    [Fact]
    public void Photo_active_disables_camera_and_lens_with_mutex_reason_but_keeps_mirror_enabled()
    {
        var r = FeatureGate.Evaluate(ConnectedIdle() with { PhotoActive = true });
        Assert.True(r.Photo.Enabled);
        Assert.Equal("取消拍照", r.Photo.Content);
        Assert.False(r.Camera.Enabled);
        Assert.Contains("互斥", r.Camera.DisabledReason);
        Assert.False(r.Lens.Enabled);
        Assert.Contains("互斥", r.Lens.DisabledReason);
        Assert.True(r.Mirror.Enabled);
        Assert.Null(r.Mirror.DisabledReason);
        Assert.Equal(r.Camera.DisabledReason, r.MutualExclusionBannerText);
    }

    [Fact]
    public void Photo_releasing_still_blocks_webcam_with_release_reason()
    {
        var r = FeatureGate.Evaluate(ConnectedIdle() with { PhotoActive = true, PhotoCancelRequested = true });
        Assert.False(r.Photo.Enabled);
        Assert.Equal("正在取消…", r.Photo.Content);
        Assert.False(r.Camera.Enabled);
        Assert.Contains("释放", r.Camera.DisabledReason);
        Assert.False(r.Lens.Enabled);
    }

    [Fact]
    public void Webcam_active_disables_photo_with_mutex_reason_but_mirror_still_runs()
    {
        var r = FeatureGate.Evaluate(ConnectedIdle() with { WebcamActive = true, Mirror = MirrorRunState.Running });
        Assert.False(r.Photo.Enabled);
        Assert.Contains("互斥", r.Photo.DisabledReason);
        Assert.True(r.Camera.Enabled);
        Assert.Equal("停止摄像头", r.Camera.Content);
        Assert.True(r.Lens.Enabled);
        Assert.True(r.Mirror.Enabled);
        Assert.Equal("停止投屏", r.Mirror.Content);
        Assert.Equal(r.Photo.DisabledReason, r.MutualExclusionBannerText);
    }

    [Fact]
    public void Webcam_lens_switch_busy_label_differs_from_user_stop()
    {
        var switching = FeatureGate.Evaluate(ConnectedIdle() with
        {
            WebcamActive = true,
            WebcamCancelRequested = true,
            WebcamLensSwitching = true,
        });
        Assert.Equal("正在切换…", switching.Camera.Content);
        Assert.False(switching.Camera.Enabled);

        var stopping = FeatureGate.Evaluate(ConnectedIdle() with
        {
            WebcamActive = true,
            WebcamCancelRequested = true,
        });
        Assert.Equal("正在停止…", stopping.Camera.Content);
        Assert.False(stopping.Camera.Enabled);
    }

    [Theory]
    [InlineData(MirrorRunState.Starting, false, "正在启动…")]
    [InlineData(MirrorRunState.Closing, false, "正在关闭…")]
    [InlineData(MirrorRunState.Running, true, "停止投屏")]
    [InlineData(MirrorRunState.Off, true, "开启投屏")]
    public void Mirror_button_states_are_toggleable_and_descriptive(MirrorRunState state, bool enabled, string content)
    {
        var r = FeatureGate.Evaluate(ConnectedIdle() with { Mirror = state });
        Assert.Equal(enabled, r.Mirror.Enabled);
        Assert.Equal(content, r.Mirror.Content);
        if (!enabled)
        {
            Assert.False(string.IsNullOrWhiteSpace(r.Mirror.DisabledReason));
        }
    }

    [Fact]
    public void Option_summaries_show_targets_and_effective_timing()
    {
        Assert.Contains("2560", FeatureGate.MirrorOptionSummary(MirrorProfile.Detail));
        Assert.Contains("下次开启投屏生效", FeatureGate.MirrorOptionSummary(MirrorProfile.Economy));
        Assert.Contains("1920×1080@30", FeatureGate.WebcamOptionSummary(WebcamProfile.Detail));
        Assert.Contains("重启摄像头生效", FeatureGate.WebcamOptionSummary(WebcamProfile.Smooth));
    }
}
