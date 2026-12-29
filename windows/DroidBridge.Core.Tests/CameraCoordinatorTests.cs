using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class CameraCoordinatorTests
{
    [Fact]
    public void TryBegin_rejects_second_camera_operation_until_complete()
    {
        var coordinator = new CameraCoordinator();
        var session = new object();

        var photo = coordinator.TryBegin(CameraOperationKind.Photo, session);
        Assert.NotNull(photo);
        Assert.True(coordinator.IsOccupied);
        Assert.Equal(CameraOperationKind.Photo, coordinator.ActiveKind);

        Assert.Null(coordinator.TryBegin(CameraOperationKind.Webcam, session));
        Assert.Null(coordinator.TryBegin(CameraOperationKind.Photo, session));

        coordinator.Complete(photo!);
        Assert.False(coordinator.IsOccupied);
        Assert.True(photo.Completion.IsCompleted);

        var webcam = coordinator.TryBegin(CameraOperationKind.Webcam, session);
        Assert.NotNull(webcam);
        Assert.NotEqual(photo.Generation, webcam!.Generation);
    }

    [Fact]
    public void Slot_remains_occupied_after_cancel_request_until_complete()
    {
        var coordinator = new CameraCoordinator();
        var session = new object();
        var first = coordinator.TryBegin(CameraOperationKind.Webcam, session)!;
        var ct = first.Token;
        var cancelled = false;
        using var reg = ct.Register(() => cancelled = true);

        first.RequestCancel(CameraCancelReason.User);
        Assert.True(first.CancelRequested);
        Assert.True(cancelled);
        Assert.True(first.CancelReason == CameraCancelReason.User);
        Assert.False(first.IsCompleted);
        Assert.False(first.Completion.IsCompleted);

        // 取消请求发出但资源未释放：仍互斥
        Assert.True(coordinator.IsOccupied);
        Assert.Null(coordinator.TryBegin(CameraOperationKind.Photo, session));

        coordinator.Complete(first);
        Assert.True(first.IsCompleted);
        Assert.True(first.Completion.IsCompleted);
        Assert.False(coordinator.IsOccupied);

        var next = coordinator.TryBegin(CameraOperationKind.Photo, session);
        Assert.NotNull(next);
    }

    [Fact]
    public void Late_duplicate_complete_of_old_handle_never_clears_new_handle()
    {
        var coordinator = new CameraCoordinator();
        var session = new object();
        var oldHandle = coordinator.TryBegin(CameraOperationKind.Webcam, session)!;
        coordinator.Complete(oldHandle);

        var newHandle = coordinator.TryBegin(CameraOperationKind.Photo, session)!;
        Assert.True(coordinator.IsCurrent(newHandle));

        // 旧句柄迟到的重复 Complete 不得清新句柄、不得释放新句柄取消源
        coordinator.Complete(oldHandle);

        Assert.True(coordinator.IsCurrent(newHandle));
        Assert.Equal(CameraOperationKind.Photo, coordinator.ActiveKind);
        Assert.False(newHandle.IsCompleted);
        newHandle.RequestCancel(CameraCancelReason.User);
        Assert.True(newHandle.Token.IsCancellationRequested);
    }

    [Fact]
    public void Cancel_for_old_session_does_not_cancel_new_session_handle()
    {
        var coordinator = new CameraCoordinator();
        var oldSession = new object();
        var newSession = new object();

        var oldHandle = coordinator.TryBegin(CameraOperationKind.Photo, oldSession)!;
        Assert.Null(coordinator.ActiveHandleForSession(newSession));
        Assert.Null(coordinator.RequestCancelForSession(newSession, CameraCancelReason.SessionEnd));
        Assert.False(oldHandle.CancelRequested);

        coordinator.Complete(oldHandle);
        var newHandle = coordinator.TryBegin(CameraOperationKind.Webcam, newSession)!;

        // 旧会话断开收尾只针对旧 token，不影响已启动的新会话句柄
        Assert.Null(coordinator.RequestCancelForSession(oldSession, CameraCancelReason.SessionEnd));
        Assert.False(newHandle.CancelRequested);
        Assert.False(newHandle.Token.IsCancellationRequested);

        Assert.Same(newHandle, coordinator.RequestCancelForSession(newSession, CameraCancelReason.SessionEnd));
        Assert.True(newHandle.Token.IsCancellationRequested);
        Assert.Equal(CameraCancelReason.SessionEnd, newHandle.CancelReason);
    }

    [Fact]
    public void Session_token_cancellation_cancels_handle_token_and_prevents_new_begin()
    {
        using var sessionCts = new CancellationTokenSource();
        var coordinator = new CameraCoordinator();
        var session = new object();

        var handle = coordinator.TryBegin(CameraOperationKind.Photo, session, sessionCts.Token)!;
        sessionCts.Cancel();
        Assert.True(handle.Token.IsCancellationRequested);
        // 槽位仍需 Complete 释放
        Assert.True(coordinator.IsOccupied);
        coordinator.Complete(handle);

        Assert.Null(coordinator.TryBegin(CameraOperationKind.Photo, session, sessionCts.Token));
    }

    [Fact]
    public void CancelReason_keeps_user_or_lens_reason_but_session_end_overrides()
    {
        var coordinator = new CameraCoordinator();
        var session = new object();

        var lensHandle = coordinator.TryBegin(CameraOperationKind.Webcam, session)!;
        lensHandle.RequestCancel(CameraCancelReason.LensSwitch);
        lensHandle.RequestCancel(CameraCancelReason.User);
        Assert.Equal(CameraCancelReason.LensSwitch, lensHandle.CancelReason);
        lensHandle.RequestCancel(CameraCancelReason.SessionEnd);
        Assert.Equal(CameraCancelReason.SessionEnd, lensHandle.CancelReason);
        coordinator.Complete(lensHandle);

        var userHandle = coordinator.TryBegin(CameraOperationKind.Photo, session)!;
        userHandle.RequestCancel(CameraCancelReason.User);
        userHandle.RequestCancel(CameraCancelReason.LensSwitch);
        Assert.Equal(CameraCancelReason.User, userHandle.CancelReason);
        coordinator.Complete(userHandle);
    }

    [Fact]
    public async Task Concurrent_try_begin_allows_exactly_one_winner()
    {
        var coordinator = new CameraCoordinator();
        var session = new object();
        var barrier = new Barrier(16);
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            barrier.SignalAndWait();
            return coordinator.TryBegin(i % 2 == 0 ? CameraOperationKind.Photo : CameraOperationKind.Webcam, session);
        })));

        var winners = results.Where(r => r is not null).ToList();
        Assert.Single(winners);
        Assert.True(coordinator.IsOccupied);
        coordinator.Complete(winners[0]!);
    }

    [Fact]
    public async Task Completion_completes_after_slot_released_even_when_continuations_start_new_operation()
    {
        var coordinator = new CameraCoordinator();
        var session = new object();
        var first = coordinator.TryBegin(CameraOperationKind.Webcam, session)!;
        CameraOperationHandle? secondFromContinuation = null;
        var continuationRan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = first.Completion.ContinueWith(_ =>
        {
            secondFromContinuation = coordinator.TryBegin(CameraOperationKind.Photo, session);
            continuationRan.TrySetResult(true);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        coordinator.Complete(first);
        await continuationRan.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(secondFromContinuation);
        Assert.False(first.IsCompleted ? coordinator.IsCurrent(first) : true);
    }
}
