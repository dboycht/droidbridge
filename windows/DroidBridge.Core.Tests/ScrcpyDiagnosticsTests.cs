using System.Buffers.Binary;
using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class ScrcpyDiagnosticsTests
{
    [Fact]
    public void Reassembles_stream_headers_and_updates_dimensions_after_rotation()
    {
        var diagnostics = new ScrcpyDiagnostics();
        diagnostics.SetAndroidDisplaySize("Physical size: 1440x3200\r\nOverride size: 1080x2400\r\n");

        var preamble = new byte[68];
        "h264"u8.CopyTo(preamble.AsSpan(64));
        FeedInChunks(preamble, 3, diagnostics.ObserveVideo);
        FeedInChunks(Session(1080, 2400), 5, diagnostics.ObserveVideo);
        var first = diagnostics.GetSnapshot();
        Assert.Equal(new MirrorPixelSize(1080, 2400), first.AndroidSize);
        Assert.Equal(first.AndroidSize, first.VideoSize);

        // A media payload containing session-looking bytes must be skipped.
        var packet = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), 12);
        Session(12, 34).CopyTo(packet, 12);
        FeedInChunks(packet, 7, diagnostics.ObserveVideo);
        Assert.Equal(first.VideoSize, diagnostics.GetSnapshot().VideoSize);

        FeedInChunks(Session(2400, 1080), 1, diagnostics.ObserveVideo);
        diagnostics.ObserveLog("INFO: Display orientation set to 90");
        diagnostics.ObserveLog("INFO: 58 fps (+2 frames skipped)");
        var rotated = diagnostics.GetSnapshot();
        Assert.Equal(new MirrorPixelSize(2400, 1080), rotated.VideoSize);
        Assert.Equal(new MirrorPixelSize(1080, 2400), rotated.RenderSize);
        Assert.Equal(58, rotated.RenderFps);
        Assert.Equal(2, rotated.SkippedFrames);
    }

    [Fact]
    public void Skips_control_payloads_and_retains_only_operation_categories()
    {
        var diagnostics = new ScrcpyDiagnostics();
        var text = "private clipboard text"u8;
        var messages = new byte[14 + text.Length + 32 + 1];
        messages[0] = 9;
        BinaryPrimitives.WriteUInt32BigEndian(messages.AsSpan(10), (uint)text.Length);
        text.CopyTo(messages.AsSpan(14));
        messages[14 + text.Length] = 2;
        messages[^1] = 11;
        FeedInChunks(messages, 3, diagnostics.ObserveControl);

        var snapshot = diagnostics.GetSnapshot();
        Assert.True(snapshot.OperationFormatKnown);
        Assert.Collection(snapshot.Operations,
            operation => Assert.EndsWith("同步剪贴板", operation),
            operation => Assert.EndsWith("鼠标按下", operation),
            operation => Assert.EndsWith("旋转设备", operation));

        diagnostics.ObserveControl(new byte[] { 255, 11 });
        Assert.False(diagnostics.GetSnapshot().OperationFormatKnown);
        Assert.Equal(snapshot.Operations, diagnostics.GetSnapshot().Operations);
    }

    private static byte[] Session(uint width, uint height)
    {
        var session = new byte[12];
        session[0] = 0x80;
        BinaryPrimitives.WriteUInt32BigEndian(session.AsSpan(4), width);
        BinaryPrimitives.WriteUInt32BigEndian(session.AsSpan(8), height);
        return session;
    }

    private static void FeedInChunks(byte[] bytes, int chunkSize, Action<ReadOnlyMemory<byte>> observe)
    {
        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
        {
            observe(bytes.AsMemory(offset, Math.Min(chunkSize, bytes.Length - offset)));
        }
    }
}
