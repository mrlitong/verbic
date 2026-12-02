namespace Verbic;

internal enum ClipboardBorrowState { Preparing, Retaining, Restoring, Transferred, Ended }
internal readonly record struct ClipboardCapture(IInputClipboardSnapshot? Snapshot, long Sequence, bool Changed);

// A borrow owns actual native tasks. Its UI deadline never disposes their objects or unlocks them.
internal sealed class ClipboardBorrow(IInputDeliveryPort port, Action<DiagnosticEvent>? report)
{
    internal IInputDeliveryPort Port = port, SnapshotPort = port;
    internal Task<ClipboardCapture>? Capture;
    internal Task<ClipboardWrite>? Write;
    internal long Sequence = -1;
    internal volatile bool Retired;
    internal ClipboardBorrowState State = ClipboardBorrowState.Preparing;
    internal readonly CancellationTokenSource Retention = new();
    internal readonly TaskCompletionSource<ClipboardRestoreStatus> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<ClipboardRestoreStatus> Restoration => Completion.Task;
    internal void Error(ClipboardOperation operation, Exception error)
        => report?.Invoke(DiagnosticEvent.FailureEvent(DiagnosticArea.Delivery, error) with { ClipboardOperation = operation });
    internal void Report(ClipboardOperation operation, DiagnosticCode code, long? elapsed = null, int? budget = null)
        => report?.Invoke(new(DiagnosticArea.Delivery, code) { ClipboardOperation = operation, ClipboardElapsedMs = elapsed,
            ClipboardBudgetMs = budget, Error = code == DiagnosticCode.Failed ? DiagnosticError.Timeout : DiagnosticError.None });
}

// Serializes native ownership, but releases admission while dispatched text is merely retained.
// Callers run on the controller context; native work is dispatched through the platform port.
internal sealed class ClipboardDeliveryGate(TimeProvider? timeProvider = null)
{
    internal static readonly ClipboardDeliveryGate Shared = new();
    readonly SemaphoreSlim gate = new(1, 1);
    internal readonly TimeProvider Clock = timeProvider ?? TimeProvider.System;
    TaskCompletionSource? drained;
    ClipboardBorrow? current;
    IInputDeliveryPort? lastPort;
    Task? closing;
    volatile bool exiting;
    internal bool Exiting => exiting;
    internal Task Pending => drained?.Task ?? Task.CompletedTask;

    internal async Task<ClipboardBorrow?> AcquireAsync(IInputDeliveryPort port, Action<DiagnosticEvent>? report, CancellationToken token)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2), Clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try { await gate.WaitAsync(wait.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        if (Exiting) { gate.Release(); throw new OperationCanceledException(); }
        lastPort = port;
        var next = new ClipboardBorrow(port, report);
        // No await between claiming the retaining generation and revoking its timer.
        var previous = current;
        current = next;
        drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (previous is not null)
        {
            previous.Retention.Cancel();
            next.Capture = previous.Capture;
            next.SnapshotPort = previous.SnapshotPort;
            next.Sequence = previous.Sequence;
            next.Write = previous.Write;
            previous.Capture = null;
            bool changed = port.ClipboardSequence != next.Sequence;
            previous.State = changed ? ClipboardBorrowState.Ended : ClipboardBorrowState.Transferred;
            previous.Completion.TrySetResult(changed ? ClipboardRestoreStatus.Changed : ClipboardRestoreStatus.Transferred);
            if (!changed) previous.Report(ClipboardOperation.Transfer, DiagnosticCode.Completed);
            if (changed)
            {
                // This task also owns disposal if the caller's snapshot deadline expires.
                var inherited = next.Capture;
                var inheritedPort = next.SnapshotPort;
                next.Capture = ReplaceSnapshotAsync(inherited, inheritedPort, port, () => !next.Retired && !Exiting);
                next.SnapshotPort = port;
                next.Sequence = -1;
                next.Write = null;
            }
        }
        return next;
    }

    internal static Task<ClipboardCapture> CaptureAsync(IInputDeliveryPort port, Func<bool>? keepReading = null) => port.ClipboardAsync(() =>
    {
        if (keepReading is not null && !keepReading()) return new ClipboardCapture(null, -1, false);
        long before = port.ClipboardSequence;
        var snapshot = port.Snapshot(keepReading ?? (() => true));
        return new ClipboardCapture(snapshot, before, port.ClipboardSequence != before);
    });

    static async Task<ClipboardCapture> ReplaceSnapshotAsync(Task<ClipboardCapture>? old, IInputDeliveryPort oldPort, IInputDeliveryPort port, Func<bool> keepReading)
    {
        if (old is not null)
        {
            var captured = await old;
            await oldPort.ClipboardAsync(() => { captured.Snapshot?.Dispose(); return true; });
        }
        return await CaptureAsync(port, keepReading);
    }

    internal void Finish(ClipboardBorrow borrow, bool dispatched, bool slowTarget)
    {
        borrow.Retired = !dispatched || Exiting;
        if (dispatched && !Exiting)
        {
            borrow.State = ClipboardBorrowState.Retaining;
            int milliseconds = slowTarget ? 10000 : 3000;
            borrow.Report(ClipboardOperation.Retain, DiagnosticCode.Started, budget: milliseconds);
            gate.Release();
            _ = RetainAsync(borrow, milliseconds);
        }
        else
        {
            borrow.State = ClipboardBorrowState.Restoring;
            _ = RestoreAsync(borrow);
        }
    }

    async Task RetainAsync(ClipboardBorrow borrow, int milliseconds)
    {
        try { await Task.Delay(TimeSpan.FromMilliseconds(milliseconds), Clock, borrow.Retention.Token); }
        catch (OperationCanceledException) { }
        // Exit starts audio cleanup before a synchronous mac restore can occupy the UI thread.
        await Task.Yield();
        await gate.WaitAsync();
        if (!ReferenceEquals(current, borrow) || borrow.State != ClipboardBorrowState.Retaining) { gate.Release(); borrow.Retention.Dispose(); return; }
        borrow.State = ClipboardBorrowState.Restoring;
        await RestoreAsync(borrow);
    }

    // Only ordinary app exit invokes this. Windows session-ending policy is unchanged.
    internal Task BeginExitAsync()
    {
        exiting = true;
        if (current is { State: ClipboardBorrowState.Retaining } borrow) borrow.Retention.Cancel();
        return closing ??= CloseAsync(Pending);
    }

    async Task CloseAsync(Task pending)
    {
        await pending;
        if (lastPort is not null) await lastPort.CloseClipboardAsync();
    }

    async Task RestoreAsync(ClipboardBorrow borrow)
    {
        ClipboardRestoreStatus result = ClipboardRestoreStatus.NotNeeded;
        IInputClipboardSnapshot? snapshot = null;
        var operation = ClipboardOperation.Snapshot;
        try
        {
            if (borrow.Capture is not null) snapshot = (await borrow.Capture).Snapshot;
            if (borrow.Write is not null)
            {
                operation = ClipboardOperation.Write;
                var write = await borrow.Write;
                long sequence = write.Sequence >= 0 ? write.Sequence : borrow.Sequence;
                if (sequence >= 0 && !write.Changed)
                {
                    operation = ClipboardOperation.Restore;
                    long started = Clock.GetTimestamp();
                    var restore = borrow.SnapshotPort.ClipboardAsync(() =>
                    {
                        if (borrow.Port.ClipboardSequence != sequence) return ClipboardRestoreStatus.Changed;
                        return snapshot is null ? ClipboardRestoreStatus.Unavailable
                            : !snapshot.Restore() ? ClipboardRestoreStatus.Failed
                            : snapshot.Complete ? ClipboardRestoreStatus.Restored : ClipboardRestoreStatus.Partial;
                    });
                    try { result = await restore.WaitAsync(TimeSpan.FromSeconds(1), Clock); }
                    catch (TimeoutException)
                    {
                        borrow.Report(ClipboardOperation.Restore, DiagnosticCode.Failed, budget: 1000);
                        result = await restore;
                    }
                    borrow.Report(ClipboardOperation.Restore, DiagnosticCode.Completed, (long)Clock.GetElapsedTime(started).TotalMilliseconds);
                }
                else if (write.Changed) result = ClipboardRestoreStatus.Changed;
            }
        }
        catch (Exception error) { result = ClipboardRestoreStatus.Failed; borrow.Error(operation, error); }
        finally
        {
            try { await borrow.SnapshotPort.ClipboardAsync(() => { snapshot?.Dispose(); return true; }); }
            catch (Exception error) { result = ClipboardRestoreStatus.Failed; borrow.Error(operation, error); }
            borrow.Retention.Dispose();
            borrow.State = ClipboardBorrowState.Ended;
            current = null;
            var pending = drained;
            drained = null;
            borrow.Completion.TrySetResult(result);
            pending?.TrySetResult();
            gate.Release();
        }
    }
}
