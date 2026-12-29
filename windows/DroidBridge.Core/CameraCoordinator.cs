namespace DroidBridge.Core;

public enum CameraOperationKind
{
    Photo,
    Webcam,
}

public enum CameraCancelReason
{
    None,
    User,
    LensSwitch,
    SessionEnd,
}

/// <summary>
/// 一次相机操作句柄：绑定发起会话 token 与独立取消源。
/// 只有 Complete 被调用后才释放互斥槽并触发 Completion，旧句柄收尾不影响新句柄。
/// </summary>
public sealed class CameraOperationHandle
{
    private readonly object _sync = new();
    private readonly CancellationToken _token;
    private CancellationTokenSource? _cts;
    private readonly TaskCompletionSource<bool> _completionSource =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _cancelRequested;
    private int _completed;
    private CameraCancelReason _cancelReason = CameraCancelReason.None;

    internal CameraOperationHandle(
        CameraOperationKind kind,
        object sessionToken,
        long generation,
        CancellationTokenSource cts)
    {
        Kind = kind;
        SessionToken = sessionToken;
        Generation = generation;
        _cts = cts;
        _token = cts.Token;
    }

    public CameraOperationKind Kind { get; }

    /// <summary>发起本操作的控制会话标识（按引用比较）。</summary>
    public object SessionToken { get; }

    public long Generation { get; }

    public CancellationToken Token => _token;

    public bool CancelRequested => Volatile.Read(ref _cancelRequested) != 0;

    public bool IsCompleted => Volatile.Read(ref _completed) != 0;

    /// <summary>在 Complete 完成资源释放与槽位释放后完成。</summary>
    public Task Completion => _completionSource.Task;

    public CameraCancelReason CancelReason
    {
        get
        {
            lock (_sync)
            {
                return _cancelReason;
            }
        }
    }

    /// <summary>请求取消本操作；幂等，CTS 已释放时安全忽略。</summary>
    public void RequestCancel(CameraCancelReason reason)
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (_completed != 0)
            {
                return;
            }

            if (reason == CameraCancelReason.SessionEnd || _cancelReason == CameraCancelReason.None)
            {
                _cancelReason = reason;
            }

            Volatile.Write(ref _cancelRequested, 1);
            cts = _cts;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 并发收尾已释放取消源。
        }
    }

    internal bool MarkCompleted()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (_completed != 0)
            {
                return false;
            }

            Volatile.Write(ref _completed, 1);
            cts = _cts;
            _cts = null;
        }

        try
        {
            cts?.Dispose();
        }
        catch (Exception)
        {
            // 释放兜底不阻塞收尾。
        }

        return true;
    }

    internal void SignalCompletion() => _completionSource.TrySetResult(true);
}

/// <summary>
/// 拍照与摄像头全程互斥协调器（protocol/control-v1.md「多功能协同」）：
/// 从启动请求到资源释放完成（Complete）同一时刻只允许一个操作；
/// 投屏不在此槽内，可与拍照或摄像头并行。旧句柄 Complete 只释放自己，绝不清除新句柄状态。
/// </summary>
public sealed class CameraCoordinator
{
    private readonly object _sync = new();
    private CameraOperationHandle? _active;
    private long _nextGeneration;

    public bool IsOccupied
    {
        get
        {
            lock (_sync)
            {
                return _active is not null;
            }
        }
    }

    public CameraOperationKind? ActiveKind
    {
        get
        {
            lock (_sync)
            {
                return _active?.Kind;
            }
        }
    }

    public CameraOperationHandle? ActiveHandle
    {
        get
        {
            lock (_sync)
            {
                return _active;
            }
        }
    }

    /// <summary>启动前原子抢占相机互斥槽；已占用（含取消中未释放）或会话已取消时返回 null。</summary>
    public CameraOperationHandle? TryBegin(
        CameraOperationKind kind,
        object sessionToken,
        CancellationToken sessionCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionToken);

        lock (_sync)
        {
            if (_active is not null || sessionCancellationToken.IsCancellationRequested)
            {
                return null;
            }

            var cts = CancellationTokenSource.CreateLinkedTokenSource(sessionCancellationToken);
            var handle = new CameraOperationHandle(kind, sessionToken, ++_nextGeneration, cts);
            _active = handle;
            return handle;
        }
    }

    /// <summary>判断句柄是否仍是当前活跃操作（供异步回调/进度回调过滤旧会话与旧请求）。</summary>
    public bool IsCurrent(CameraOperationHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        lock (_sync)
        {
            return ReferenceEquals(_active, handle) && !handle.IsCompleted;
        }
    }

    public CameraOperationHandle? ActiveHandleForSession(object sessionToken)
    {
        ArgumentNullException.ThrowIfNull(sessionToken);
        lock (_sync)
        {
            return _active is not null && ReferenceEquals(_active.SessionToken, sessionToken) ? _active : null;
        }
    }

    /// <summary>只取消属于指定会话的当前相机操作，不会误取消新会话的操作。</summary>
    public CameraOperationHandle? RequestCancelForSession(object sessionToken, CameraCancelReason reason)
    {
        var handle = ActiveHandleForSession(sessionToken);
        handle?.RequestCancel(reason);
        return handle;
    }

    public CameraOperationHandle? RequestCancelActive(CameraCancelReason reason)
    {
        var handle = ActiveHandle;
        handle?.RequestCancel(reason);
        return handle;
    }

    /// <summary>
    /// 标记操作全部资源已释放：仅当该句柄尚未完成时执行；只有当前槽位持有者是它时才清槽。
    /// 重复调用或迟到的旧句柄调用不会清空新句柄或触发额外完成。
    /// </summary>
    public void Complete(CameraOperationHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        bool marked;
        lock (_sync)
        {
            marked = handle.MarkCompleted();
            if (marked && ReferenceEquals(_active, handle))
            {
                _active = null;
            }
        }

        if (marked)
        {
            handle.SignalCompletion();
        }
    }
}
