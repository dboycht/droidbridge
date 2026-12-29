namespace DroidBridge.Media;

/// <summary>待显示预览帧的元数据。</summary>
public readonly record struct PreviewFrameInfo(long Sequence, int RotationTurns);

/// <summary>
/// 解码线程与 UI 线程之间的最新帧中转（参考 InkBridge latestFrame）：
/// 生产者独占一个写缓冲，写入后提交；UI 线程按需取走最新待显示帧。
/// 至多保留一个已排队的 UI 回调，未取走的旧帧会被新帧替换；生产、待显示、绘制三方缓冲互不复用。
/// 本类不引用任何 UI 框架，排队回调由调用方注入。
/// </summary>
public sealed class LatestFramePreview
{
    private readonly object _gate = new();
    private readonly Action<LatestFramePreview> _scheduleUi;
    private byte[] _producerBuffer = new byte[Nv12Canvas.PreviewBytes];
    private byte[] _pendingBuffer = new byte[Nv12Canvas.PreviewBytes];
    private byte[] _uiBuffer = new byte[Nv12Canvas.PreviewBytes];
    private bool _hasPending;
    private bool _scheduled;
    private volatile bool _closed;
    private PreviewFrameInfo _pendingInfo;
    private long _submitted;
    private long _delivered;
    private long _replaced;

    public LatestFramePreview(Action<LatestFramePreview> scheduleUi)
    {
        _scheduleUi = scheduleUi ?? throw new ArgumentNullException(nameof(scheduleUi));
    }

    /// <summary>解码线程独占的写缓冲；写入 BGRA 帧后必须调用 <see cref="Submit"/> 交出所有权。</summary>
    public byte[] ProducerBuffer => _producerBuffer;

    public bool IsClosed => _closed;

    /// <summary>已提交的帧数（含被替换的帧）。</summary>
    public long SubmittedCount => Interlocked.Read(ref _submitted);

    /// <summary>已被 UI 取走绘制或跳过的帧数。</summary>
    public long DeliveredCount => Interlocked.Read(ref _delivered);

    /// <summary>尚未被取走就被更新的帧替换的帧数。</summary>
    public long ReplacedCount => Interlocked.Read(ref _replaced);

    /// <summary>
    /// 提交当前 <see cref="ProducerBuffer"/> 中的帧。不会等待 UI 线程；
    /// 仅在当前没有排队回调时调用一次 <c>scheduleUi</c>。
    /// </summary>
    public void Submit(int rotationTurns)
    {
        if (_closed)
        {
            return;
        }

        var schedule = false;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            (_producerBuffer, _pendingBuffer) = (_pendingBuffer, _producerBuffer);
            if (_hasPending)
            {
                Interlocked.Increment(ref _replaced);
            }

            _hasPending = true;
            var sequence = Interlocked.Increment(ref _submitted);
            _pendingInfo = new PreviewFrameInfo(sequence, rotationTurns);
            if (!_scheduled)
            {
                _scheduled = true;
                schedule = true;
            }
        }

        if (schedule)
        {
            _scheduleUi(this);
        }
    }

    /// <summary>
    /// 在 UI 线程取出最新待显示帧。返回的缓冲在下一次 <see cref="TryTake"/> 前只由 UI 线程读取，
    /// 生产者不会覆盖它。会话已关闭或无待显示帧时返回 false。
    /// </summary>
    public bool TryTake(out byte[] buffer, out PreviewFrameInfo info)
    {
        lock (_gate)
        {
            _scheduled = false;
            if (_closed || !_hasPending)
            {
                buffer = [];
                info = default;
                return false;
            }

            (_uiBuffer, _pendingBuffer) = (_pendingBuffer, _uiBuffer);
            _hasPending = false;
            info = _pendingInfo;
            buffer = _uiBuffer;
            Interlocked.Increment(ref _delivered);
            return true;
        }
    }

    /// <summary>关闭会话：丢弃待显示帧并阻止后续提交与排队回调生效。</summary>
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _hasPending = false;
            _scheduled = false;
            _pendingInfo = default;
        }
    }
}
