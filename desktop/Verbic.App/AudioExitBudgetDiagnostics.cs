using Avalonia.Controls.ApplicationLifetimes;

namespace Verbic;

internal static partial class DictationDiagnostics
{
    // One deterministic timer is sufficient for the exit deadline; the controller's
    // audio-stage and cancellation clocks are exercised by DictationTests.
    sealed class ExitClock : TimeProvider
    {
        ExitTimer? timer;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
            => timer = new ExitTimer(callback, state, due);
        internal void Advance(TimeSpan elapsed) => timer!.Advance(elapsed);
        sealed class ExitTimer(TimerCallback callback, object? state, TimeSpan due) : ITimer
        {
            bool disposed;
            public bool Change(TimeSpan value, TimeSpan period) { due = value; return !disposed; }
            internal void Advance(TimeSpan value)
            {
                if (disposed) return;
                due -= value;
                if (due <= TimeSpan.Zero) { disposed = true; callback(state); }
            }
            public void Dispose() => disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    sealed class PendingAudioBridge(Task cancellation, Task release, Task? clipboard = null) : IDictationBridge
    {
        public bool IsIdle => cancellation.IsCompleted;
        public event Action? ActivityChanged { add { } remove { } }
        internal int ClipboardExitRequests;
        public Task RestoreClipboardOnExitAsync() { ClipboardExitRequests++; return clipboard ?? Task.CompletedTask; }
        public Task CancelAsync() => cancellation;
        public Task WaitForAudioReleaseAsync() => release;
        public Task WaitForClipboardReleaseAsync() => clipboard ?? Task.CompletedTask;
        public Task RetryHistoryAsync(Guid id) => Task.CompletedTask;
        public void ForgetHistoryResultIfRemoved() { }
        public void ResetResult() { }
    }

    static async Task AudioExitBudgetChecksAsync(App app, string root, Func<IAudioRecording, IAudioRecording> microphone, Report report)
    {
        foreach (bool cancellationPending in new[] { false, true })
        {
            using var f = new Fixture(app, root, microphone);
            var cancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!cancellationPending) cancel.SetResult();
            var bridge = new PendingAudioBridge(cancel.Task, release.Task);
            var clock = new ExitClock(); int shutdowns = 0;
            using var exit = new AppExit(new ClassicDesktopStyleApplicationLifetime(), f.State, bridge, () => { }, () => shutdowns++, timeProvider: clock);
            Task quitting = exit.ExitAsync();
            report.Check(bridge.ClipboardExitRequests == 1, "ordinary exit starts clipboard restoration even while cancellation is pending");
            clock.Advance(TimeSpan.FromMilliseconds(4999));
            report.Check(shutdowns == 0 && !quitting.IsCompleted, "tray Exit waits for pending audio within its five-second budget");
            await exit.ExitAsync(); // A second request must not restart the clock or close twice.
            clock.Advance(TimeSpan.FromMilliseconds(1)); await quitting;
            report.Check(shutdowns == 1 && f.State.Exiting && !f.Result.IsVisible,
                "tray Exit reaches shutdown at five seconds without showing a volume warning");
            cancel.TrySetResult(); release.SetResult(); await Task.Yield();
            report.Check(shutdowns == 1, "late cleanup cannot request a second shutdown");
        }
        foreach (bool cancellationPending in new[] { false, true })
        {
            using var f = new Fixture(app, root, microphone);
            var cancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!cancellationPending) cancel.SetResult();
            var bridge = new PendingAudioBridge(cancel.Task, release.Task);
            var lifetime = new ClassicDesktopStyleApplicationLifetime();
            var clock = new ExitClock(); int shutdowns = 0;
            using var exit = new AppExit(lifetime, f.State, bridge, () => { }, () => shutdowns++, refuseSessionEnd: true, timeProvider: clock);
            report.Check(!lifetime.TryShutdown() && f.State.Exiting,
                "system shutdown defers a pending cancellation or release to the shared exit path");
            clock.Advance(TimeSpan.FromMilliseconds(4999));
            report.Check(shutdowns == 0 && !lifetime.TryShutdown(),
                "repeated system shutdown does not bypass or restart the original deadline");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            report.Check(await Until(() => shutdowns == 1),
                "system shutdown proceeds at five seconds even when actual release never returns");
            cancel.TrySetResult(); release.SetResult(); await Task.Yield();
            report.Check(shutdowns == 1, "late system-exit cleanup cannot shut down twice");
        }
        foreach (bool returns in new[] { false, true })
        using (var f = new Fixture(app, root, microphone))
        {
            var clipboard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bridge = new PendingAudioBridge(Task.CompletedTask, Task.CompletedTask, clipboard.Task);
            var lifetime = new ClassicDesktopStyleApplicationLifetime();
            var clock = new ExitClock(); int shutdowns = 0;
            using var exit = new AppExit(lifetime, f.State, bridge, () => { }, () => shutdowns++, timeProvider: clock);
            report.Check(!lifetime.TryShutdown() && f.State.Exiting, "Idle with an outstanding clipboard restoration still waits before system exit");
            clock.Advance(TimeSpan.FromMilliseconds(4999));
            report.Check(shutdowns == 0 && !f.Result.IsVisible, "clipboard restoration shares the existing exit budget without a card");
            if (returns) clipboard.SetResult(); else clock.Advance(TimeSpan.FromMilliseconds(1));
            report.Check(await Until(() => shutdowns == 1), "exit follows actual clipboard release or the original five-second deadline");
            clipboard.TrySetResult();
        }
        using (var f = new Fixture(app, root, microphone))
        {
            var bridge = new PendingAudioBridge(Task.FromException(new InvalidOperationException("cleanup failure")), Task.CompletedTask);
            int shutdowns = 0;
            using var exit = new AppExit(new ClassicDesktopStyleApplicationLifetime(), f.State, bridge, () => { }, () => shutdowns++);
            await exit.ExitAsync();
            report.Check(shutdowns == 1 && !f.Result.IsVisible, "a cleanup exception cannot prevent tray Exit or open a warning");
            await f.Dictation.Controller.RetryHistoryAsync(Guid.NewGuid());
            report.Check(!f.Result.IsVisible && f.Notices.Count == 0,
                "the real dictation host suppresses late result and history warnings after Exit begins");
        }
    }
}
