namespace DroidBridge.Core;

/// <summary>按帧到达时间在滑动窗口内估算实测帧率（非目标帧率）。</summary>
public sealed class FrameRateMeter
{
    private readonly double _windowSeconds;
    private readonly Queue<double> _samples = new();
    private double _latestTimestamp = double.NegativeInfinity;

    public FrameRateMeter(TimeSpan? window = null)
    {
        var span = window ?? TimeSpan.FromSeconds(2);
        if (span <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), "统计窗口必须大于 0。");
        }

        _windowSeconds = span.TotalSeconds;
    }

    /// <summary>记录一帧到达时刻（秒，单调递增），返回当前窗口内的实测帧率；不足两帧返回 0。</summary>
    public double Record(double timestampSeconds)
    {
        if (_samples.Count > 0 && timestampSeconds <= _latestTimestamp)
        {
            return CurrentFps;
        }

        _latestTimestamp = timestampSeconds;
        _samples.Enqueue(timestampSeconds);
        while (_samples.Count > 1 && timestampSeconds - _samples.Peek() > _windowSeconds)
        {
            _samples.Dequeue();
        }

        return CurrentFps;
    }

    public double CurrentFps
    {
        get
        {
            if (_samples.Count < 2)
            {
                return 0;
            }

            var span = _latestTimestamp - _samples.Peek();
            return span <= 0 ? 0 : (_samples.Count - 1) / span;
        }
    }

    public void Reset()
    {
        _samples.Clear();
        _latestTimestamp = double.NegativeInfinity;
    }
}
