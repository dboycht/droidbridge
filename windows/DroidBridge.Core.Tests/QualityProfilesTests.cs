using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class QualityProfilesTests
{
    private static void AssertMirror(MirrorProfile profile, string size, string fps, string rate)
    {
        var args = ScrcpyLauncher.BuildArguments("SERIAL123", profile);
        Assert.Equal(
            [
                "--serial", "SERIAL123",
                "--no-audio",
                "--video-codec=h264",
                $"--max-size={size}",
                $"--max-fps={fps}",
                $"--video-bit-rate={rate}",
            ],
            args);
    }

    [Fact]
    public void Mirror_profiles_match_protocol_table()
    {
        AssertMirror(MirrorProfile.Economy, "1280", "30", "4M");
        AssertMirror(MirrorProfile.Balanced, "1920", "60", "12M");
        AssertMirror(MirrorProfile.Detail, "2560", "60", "24M");
        AssertMirror(MirrorProfile.HighRefresh, "1920", "90", "20M");
        Assert.Equal(4, MirrorProfile.All.Count);
        Assert.Same(MirrorProfile.Balanced, MirrorProfile.Default);
        Assert.Equal(
            ScrcpyLauncher.BuildArguments("SERIAL123"),
            ScrcpyLauncher.BuildArguments("SERIAL123", null));
        Assert.Equal(
            ["省带宽", "均衡", "高清", "高刷"],
            MirrorProfile.All.Select(profile => profile.Label));
    }

    [Fact]
    public void Webcam_profiles_match_protocol_table_and_unknown_falls_back_to_balanced()
    {
        Assert.Equal(("economy", 1280, 720, 15, 2), Spec(WebcamProfile.Economy));
        Assert.Equal(("smooth", 1280, 720, 30, 4), Spec(WebcamProfile.Smooth));
        Assert.Equal(("balanced", 1920, 1080, 30, 8), Spec(WebcamProfile.Balanced));
        Assert.Equal(("detail", 1920, 1080, 30, 12), Spec(WebcamProfile.Detail));
        Assert.Equal(4, WebcamProfile.All.Count);
        Assert.Same(WebcamProfile.Balanced, WebcamProfile.Default);

        foreach (var value in new[] { null, "", "balanced", "future", "1230" })
        {
            Assert.Same(WebcamProfile.Balanced, WebcamProfile.Parse(value));
        }

        Assert.Same(WebcamProfile.Economy, WebcamProfile.Parse("economy"));
        Assert.Same(WebcamProfile.Smooth, WebcamProfile.Parse("smooth"));
        Assert.Same(WebcamProfile.Detail, WebcamProfile.Parse("detail"));
    }

    private static (string Id, int Width, int Height, int Fps, int Mbps) Spec(WebcamProfile profile) =>
        (profile.Id, profile.Width, profile.Height, profile.Fps, profile.Mbps);

    [Fact]
    public void FrameRateMeter_reports_windowed_arrival_rate()
    {
        var meter = new FrameRateMeter(TimeSpan.FromSeconds(2));
        double fps = 0;
        for (var i = 0; i <= 60; i++)
        {
            fps = meter.Record(i / 30.0);
        }

        Assert.InRange(fps, 29.9, 30.1);

        var slow = new FrameRateMeter(TimeSpan.FromSeconds(2));
        for (var i = 0; i <= 30; i++)
        {
            fps = slow.Record(i / 15.0);
        }

        Assert.InRange(fps, 14.9, 15.1);
    }

    [Fact]
    public void FrameRateMeter_returns_zero_until_two_frames_and_after_long_gap()
    {
        var meter = new FrameRateMeter(TimeSpan.FromSeconds(2));
        Assert.Equal(0, meter.Record(0));
        Assert.Equal(0, meter.Record(0));
        Assert.Equal(30, meter.Record(1 / 30.0), 3);

        Assert.Equal(0, meter.Record(10.0));
        Assert.InRange(meter.Record(10.0 + 1 / 30.0), 29.9, 30.1);

        meter.Reset();
        Assert.Equal(0, meter.Record(11.0));
    }

    [Fact]
    public void FrameRateMeter_rejects_invalid_window()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameRateMeter(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameRateMeter(TimeSpan.FromSeconds(-1)));
    }
}
