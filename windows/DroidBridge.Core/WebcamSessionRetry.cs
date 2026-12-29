namespace DroidBridge.Core;

public sealed record WebcamLensSwitchRetryTiming
{
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan MaxWindow { get; init; } = TimeSpan.FromSeconds(2.5);
}

/// <summary>
/// 仅用于镜头切换自动重启的首行 ERROR session 受限重试（protocol/control-v1.md / Mac 5.3 口径）。
/// 普通用户新启动和其他错误绝不重试；每次 connectOnce 必须是独立新请求（新 ID、独立 forward、逐次清理）。
/// </summary>
public static class WebcamSessionRetry
{
    public static async Task<TConnection> ConnectForLensSwitchAsync<TConnection>(
        Func<CancellationToken, Task<TConnection>> connectOnce,
        Func<bool> shouldContinueRetry,
        WebcamLensSwitchRetryTiming? timing = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectOnce);
        ArgumentNullException.ThrowIfNull(shouldContinueRetry);

        var effective = timing ?? new WebcamLensSwitchRetryTiming();
        if (effective.RetryDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timing), "RetryDelay 不能为负。");
        }

        if (effective.MaxWindow <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timing), "MaxWindow 必须为正。");
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!shouldContinueRetry())
            {
                throw new OperationCanceledException("镜头切换条件已失效（会话断开或意图变化）。", cancellationToken);
            }

            try
            {
                return await connectOnce(cancellationToken).ConfigureAwait(false);
            }
            catch (WebcamException ex) when (ex.IsFirstLineError && ex.AndroidCode == "session")
            {
                // 上一请求 ConnectAsync 已在其 finally 关闭套接字并移除 forward（旧请求句柄已结束）。
                var remaining = effective.MaxWindow - watch.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    throw;
                }

                if (cancellationToken.IsCancellationRequested || !shouldContinueRetry())
                {
                    throw new OperationCanceledException("镜头切换重试被用户/会话取消或意图已变化。", cancellationToken);
                }

                var delay = effective.RetryDelay < remaining ? effective.RetryDelay : remaining;
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

                // 延迟结束后再次确认：仍在 2.5 s 窗口内且最新镜头意图/会话仍有效，否则不再发起新请求。
                if (watch.Elapsed >= effective.MaxWindow)
                {
                    throw;
                }

                if (cancellationToken.IsCancellationRequested || !shouldContinueRetry())
                {
                    throw new OperationCanceledException("镜头切换重试被用户/会话取消或意图已变化。", cancellationToken);
                }
            }
        }
    }
}
