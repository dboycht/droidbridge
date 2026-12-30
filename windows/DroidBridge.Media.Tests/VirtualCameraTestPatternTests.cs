using Xunit;

namespace DroidBridge.Media.Tests;

public sealed class VirtualCameraTestPatternTests
{
    [Fact]
    public void Eight_phases_round_trip_and_black_or_incomplete_frames_do_not_match()
    {
        var frame = new byte[Nv12Canvas.FrameBytes];
        for (var phase = 0; phase < 8; phase++)
        {
            VirtualCameraTestPattern.Fill(frame, phase);
            Assert.Equal(phase, VirtualCameraTestPattern.Identify(frame));
            Assert.Equal(phase, VirtualCameraTestPattern.Identify(frame.AsSpan(Nv12Canvas.Width * 2)));
            Assert.Contains(frame[(Nv12Canvas.Width * Nv12Canvas.Height)..], value => value != 128);
        }

        Array.Fill(frame, (byte)16);
        Assert.Equal(-1, VirtualCameraTestPattern.Identify(frame));
        Assert.Equal(-1, VirtualCameraTestPattern.Identify(frame.AsSpan(0, 200)));
    }
}
