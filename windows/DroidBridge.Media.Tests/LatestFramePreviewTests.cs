using DroidBridge.Media;
using Xunit;

namespace DroidBridge.Media.Tests;

public class LatestFramePreviewTests
{
    private static void Fill(byte[] buffer, byte value) => Array.Fill(buffer, value);

    [Fact]
    public void Submit_without_ui_keeps_only_latest_and_schedules_once()
    {
        var scheduled = 0;
        var preview = new LatestFramePreview(_ => scheduled++);
        for (var i = 1; i <= 5; i++)
        {
            Fill(preview.ProducerBuffer, (byte)i);
            preview.Submit(i % 4);
        }

        Assert.Equal(1, scheduled);
        Assert.Equal(5, preview.SubmittedCount);
        Assert.Equal(4, preview.ReplacedCount);
        Assert.Equal(0, preview.DeliveredCount);

        Assert.True(preview.TryTake(out var buffer, out var info));
        Assert.Equal(Nv12Canvas.PreviewBytes, buffer.Length);
        Assert.Equal(5, info.Sequence);
        Assert.Equal(1, info.RotationTurns);
        Assert.All(buffer, b => Assert.Equal((byte)5, b));
        Assert.Equal(5, preview.SubmittedCount);
        Assert.Equal(1, preview.DeliveredCount);
        Assert.False(preview.TryTake(out _, out _));
        Assert.Equal(4, preview.ReplacedCount);
    }

    [Fact]
    public void Taken_buffer_is_not_overwritten_while_producer_keeps_submitting()
    {
        var preview = new LatestFramePreview(_ => { });
        Fill(preview.ProducerBuffer, 0x11);
        preview.Submit(0);
        Assert.True(preview.TryTake(out var uiBuffer, out var first));
        Assert.Equal(1, first.Sequence);

        for (byte value = 0x21; value <= 0x25; value++)
        {
            Fill(preview.ProducerBuffer, value);
            preview.Submit(1);
        }

        Assert.All(uiBuffer, b => Assert.Equal((byte)0x11, b));
        Assert.NotSame(preview.ProducerBuffer, uiBuffer);
        Assert.True(preview.TryTake(out var nextBuffer, out var latest));
        Assert.Equal(6, latest.Sequence);
        Assert.NotSame(uiBuffer, nextBuffer);
        Assert.NotSame(preview.ProducerBuffer, nextBuffer);
        Assert.All(nextBuffer, b => Assert.Equal((byte)0x25, b));
    }

    [Fact]
    public void After_take_next_submit_schedules_again_only_once()
    {
        var scheduled = 0;
        var preview = new LatestFramePreview(_ => scheduled++);
        preview.Submit(0);
        preview.Submit(0);
        Assert.Equal(1, scheduled);

        Assert.True(preview.TryTake(out _, out _));
        preview.Submit(1);
        preview.Submit(1);
        preview.Submit(1);
        Assert.Equal(2, scheduled);
    }

    [Fact]
    public void Close_discards_pending_and_ignores_later_submissions()
    {
        var scheduled = 0;
        var preview = new LatestFramePreview(_ => scheduled++);
        preview.Submit(0);
        preview.Close();

        Assert.True(preview.IsClosed);
        Assert.False(preview.TryTake(out _, out _));
        preview.Submit(1);
        Assert.Equal(1, scheduled);
        Assert.Equal(1, preview.SubmittedCount);
        Assert.Equal(0, preview.DeliveredCount);
    }

    [Fact]
    public void Synchronous_ui_schedule_can_take_frame_immediately()
    {
        LatestFramePreview? preview = null;
        var rendered = new List<PreviewFrameInfo>();
        preview = new LatestFramePreview(p =>
        {
            if (p.TryTake(out var buffer, out var info))
            {
                rendered.Add(info);
                Assert.All(buffer, b => Assert.Equal((byte)0x33, b));
            }
        });

        Fill(preview.ProducerBuffer, 0x33);
        preview.Submit(2);

        Assert.Single(rendered);
        Assert.Equal(1, rendered[0].Sequence);
        Assert.Equal(2, rendered[0].RotationTurns);
        Assert.Equal(0, preview.ReplacedCount);
        Assert.Equal(1, preview.DeliveredCount);
    }

    [Fact]
    public async Task Concurrent_submit_and_take_never_tears_frames()
    {
        const int total = 150;
        var preview = new LatestFramePreview(_ => { });
        var sawTorn = false;
        var delivered = 0;
        long lastSequence = 0;
        byte lastValue = 0;

        var producer = Task.Run(() =>
        {
            for (var i = 1; i <= total; i++)
            {
                var value = (byte)(i % 200 + 1);
                Array.Fill(preview.ProducerBuffer, value);
                preview.Submit(i % 4);
            }
        });

        var consumer = Task.Run(() =>
        {
            while (!producer.IsCompleted)
            {
                if (preview.TryTake(out var buffer, out var info))
                {
                    delivered++;
                    lastSequence = info.Sequence;
                    lastValue = buffer[0];
                    for (var i = 1; i < buffer.Length; i++)
                    {
                        if (buffer[i] != lastValue)
                        {
                            sawTorn = true;
                            return;
                        }
                    }
                }
                else
                {
                    Thread.Yield();
                }
            }

            while (preview.TryTake(out var buffer, out var info))
            {
                delivered++;
                lastSequence = info.Sequence;
                lastValue = buffer[0];
                for (var i = 1; i < buffer.Length; i++)
                {
                    if (buffer[i] != lastValue)
                    {
                        sawTorn = true;
                        return;
                    }
                }
            }
        });

        await Task.WhenAll(producer, consumer);

        Assert.False(sawTorn);
        Assert.True(delivered > 0);
        Assert.Equal(total, lastSequence);
        Assert.Equal((byte)(total % 200 + 1), lastValue);
        Assert.Equal(total, preview.SubmittedCount);
    }
}
