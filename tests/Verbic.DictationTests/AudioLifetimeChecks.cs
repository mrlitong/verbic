using Verbic;
using System.IO;

internal static partial class Program
{
    sealed class DelayedLease(IDisposable inner) : IDisposable
    {
        internal readonly TaskCompletionSource<bool> Entered = Gate<bool>(), Finish = Gate<bool>();
        internal int Disposals;
        public void Dispose() { Disposals++; Entered.TrySetResult(true); Finish.Task.GetAwaiter().GetResult(); inner.Dispose(); }
    }

    static async Task AudioLifetimeChecks()
    {
        foreach (bool lateFailure in new[] { false, true })
        foreach (bool streaming in new[] { false, true })
        foreach (bool authorize in new[] { false, true })
        {
            var clock = new DeadlineClock(); using var f = new Fixture(clock);
            f.Host.StreamingOutput = streaming;
            var permission = Gate<bool>();
            if (authorize)
            {
                f.Host.CanPreOpenMicrophone = false;
                f.Host.AuthorizeOverride = () => permission.Task;
            }
            f.Host.OpenGate = Gate<bool>();
            Task start = f.Controller.ToggleAsync();
            if (authorize)
            {
                clock.Advance(TimeSpan.FromSeconds(29));
                Check(f.Host.Microphones.Count == 0 && f.Host.OutputOpens == 0 && f.Host.Sessions.Count == 0 && !start.IsCompleted,
                    "first permission has its own budget and opens neither microphone nor output");
                permission.SetResult(true);
            }
            await f.Host.OpenEntered.Task;
            var mic = f.Host.Microphones.Single();
            mic.Emit([7, 8]); // Hardware can produce frames before its start call returns.
            clock.Advance(TimeSpan.FromMilliseconds(4999));
            Check(f.Controller.Phase == DictationPhase.Connecting, authorize + ": native open has five seconds after authorization");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await Until(() => f.Controller.Phase == DictationPhase.Cancelling);
            clock.Advance(TimeSpan.FromSeconds(2));
            await start; await Until(() => f.Controller.IsIdle);
            Check(!f.Host.CancelEnabled && f.Host.Results.Last().Error && mic.Disposals == 0,
                authorize + ": open timeout releases the UI without disposing a device still inside Start");
            Check(f.Host.Results.Last().Retry && f.History.ReadAudio(f.History.Entries.Single().Id).SequenceEqual(new byte[] { 7, 8 }),
                "audio received before a hung start returns remains available for retry");
            var press = Press(); await f.Controller.ActivateAsync(press);
            int cards = f.Host.Results.Count;
            await f.Controller.ActivateAsync(Confirm(press));
            Check(f.Host.Microphones.Count == 1 && f.Host.Results.Count == cards + 1
                && f.Host.Results.Last().Message == L10n.Get("App.AudioReleasePending"),
                "a blocked press is silent; confirmation shows the agreed message without reopening hardware");
            if (lateFailure) f.Host.OpenGate.SetException(new IOException("late native open failure"));
            else f.Host.OpenGate.SetResult(true);
            await f.Controller.WaitForAudioReleaseAsync();
            Check(mic.Disposals == 1, "late native open is stopped and disposed once");
            f.Host.OpenGate = null;
            await f.Controller.ToggleAsync();
            Check(f.Host.Microphones.Count == 2, "actual late release automatically allows the next recording");
            await f.Controller.CancelAsync();
        }
        foreach (bool denied in new[] { false, true })
        foreach (bool cancel in new[] { false, true })
        {
            var clock = new DeadlineClock(); using var f = new Fixture(clock);
            var permission = Gate<bool>(); f.Host.CanPreOpenMicrophone = false;
            f.Host.AuthorizeOverride = () => permission.Task;
            Task start = f.Controller.ToggleAsync();
            Task? cancellation = null;
            if (cancel) cancellation = f.Controller.CancelAsync();
            else { clock.Advance(TimeSpan.FromSeconds(30)); await Until(() => f.Controller.Phase == DictationPhase.Cancelling); }
            clock.Advance(TimeSpan.FromSeconds(2));
            if (cancellation is not null) await cancellation;
            await start; await Until(() => f.Controller.IsIdle);
            Check(f.Host.Microphones.Count == 0 && !f.Host.CancelEnabled,
                cancel + ": pending system permission cannot hold Escape or open a microphone");
            if (denied) permission.SetException(new UnauthorizedAccessException("late permission denial"));
            else permission.SetResult(true);
            await f.Controller.WaitForAudioReleaseAsync();
            Check(f.Host.Microphones.Count == 0 && f.Host.OutputOpens == 0,
                cancel + ": a late permission answer cannot start a retired recording");
        }
        foreach (bool dispose in new[] { false, true })
        {
            var clock = new DeadlineClock(); using var f = new Fixture(clock);
            f.Host.LowerOtherAudio = true;
            await f.Controller.ToggleAsync(); await Until(() => f.Host.Output.Current == .2f);
            var mic = f.Host.Microphones.Single(); byte[] audio = [1, 2, 3, 4]; mic.Emit(audio);
            var id = f.History.Entries.Single().Id;
            if (dispose) mic.DisposeGate = Gate<bool>(); else mic.StopGate = Gate<byte[]>();
            Task stop = f.Controller.StopAsync();
            if (dispose) await mic.DisposeEntered.Task; else await Until(() => mic.Stops == 1);
            clock.Advance(TimeSpan.FromSeconds(dispose ? 2 : 4));
            await Until(() => f.Controller.Phase == DictationPhase.Cancelling);
            // This case hangs only the microphone. Let the real output worker finish
            // before advancing the virtual cleanup clock past its deadline.
            await Until(() => f.Host.Output.Disposals == 1);
            if (!dispose) clock.Advance(TimeSpan.FromSeconds(2));
            await stop; await Until(() => f.Controller.IsIdle);
            Check(f.History.CanRetry(f.History.Find(id)!) && f.History.ReadAudio(id).SequenceEqual(audio)
                && !f.Host.CancelEnabled && f.Host.Output.Current == .8f,
                dispose + ": stuck stop/disposal retains PCM, restores output independently and releases Escape");
            Check(f.Host.Summaries.Last().Failure == FailureKind.Timeout, "a native wait deadline is diagnosed as timeout");
            mic.Emit([9, 9]);
            Check(mic.Snapshot().SequenceEqual(audio), "retired recording does not retain late audio callbacks");
            if (dispose) mic.DisposeGate!.SetResult(true);
            else
            {
                Check(mic.Disposals == 0, "Dispose never races the outstanding native stop");
                mic.StopGate!.SetResult(audio);
            }
            await f.Controller.WaitForAudioReleaseAsync();
            Check(mic.Stops == 1 && mic.Disposals == 1, "stop and disposal each execute once, including after timeout");
            await f.Controller.RetryLastAsync(); await f.Controller.Completion;
            Check(f.History.Find(id)!.Status == HistoryStatus.Completed,
                "recording retained after native teardown timeout can actually be retried");
        }
        foreach (bool opening in new[] { false, true })
        {
            var clock = new DeadlineClock(); using var f = new Fixture(clock);
            f.Host.LowerOtherAudio = true;
            var output = Gate<IDisposable?>(); var lease = new DelayedLease(AudioDucking.Start(f.Host.Output));
            f.Host.AudioStartupOverride = () => opening ? output.Task : Task.FromResult<IDisposable?>(lease);
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]);
            if (opening)
            {
                clock.Advance(TimeSpan.FromSeconds(1)); await Task.Yield();
                Check(f.Controller.Phase == DictationPhase.Recording, "one-second ducking timeout does not interrupt viable microphone capture");
            }
            await f.Controller.StopAsync();
            if (!opening) await lease.Entered.Task;
            else await Until(() => f.Controller.Phase == DictationPhase.Finishing);
            // Let recognition reach cleanup before expiring its output wait.
            await Until(() => f.History.Entries.Single().Status == HistoryStatus.Completed);
            clock.Advance(TimeSpan.FromSeconds(2));
            await f.Controller.Completion;
            Check(f.Controller.IsIdle && !f.Host.CancelEnabled && f.Host.Results.Last().Text == "recognized"
                && f.Host.Insertions.Count == 0,
                opening + ": pending output operation keeps recognized text in the existing failure card");
            await f.Controller.ToggleAsync();
            Check(f.Host.Microphones.Count == 1, "a late volume lease also prevents overlapping microphone/ducking ownership");
            if (opening) output.SetResult(lease);
            await lease.Entered.Task; lease.Finish.SetResult(true); await f.Controller.WaitForAudioReleaseAsync();
            Check(f.Host.Output.Current == .8f && lease.Disposals == 1, "late ducking/restore completion restores the original volume exactly once");
            f.Host.LowerOtherAudio = false;
            await f.Controller.ToggleAsync();
            Check(f.Host.Microphones.Count == 2, "the pending output gate clears as soon as its actual release returns");
            await f.Controller.CancelAsync();
        }
        {
            var clock = new DeadlineClock(); using var f = new Fixture(clock);
            f.Host.LowerOtherAudio = true;
            var output = Gate<IDisposable?>(); f.Host.AudioStartupOverride = () => output.Task;
            await f.Controller.ToggleAsync();
            var mic = f.Host.Microphones.Single(); mic.StopGate = Gate<byte[]>();
            Task cancel = f.Controller.CancelAsync(), repeated = f.Controller.CancelAsync();
            await Until(() => mic.Stops == 1);
            clock.Advance(TimeSpan.FromSeconds(2)); await Task.WhenAll(cancel, repeated);
            Check(f.Controller.IsIdle && !f.Host.CancelEnabled && mic.Disposals == 0,
                "repeated Escape shares a total two-second cleanup budget even with two hung resources");
            output.SetResult(null); mic.StopGate.SetResult([]); await f.Controller.WaitForAudioReleaseAsync();
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = f.Host.LowerOtherAudio = true;
            var session = f.Host.QueueSession();
            session.RunOverride = async (_, token) =>
            {
                using var abort = token.Register(() => throw new IOException("transport abort failed"));
                await Task.Delay(Timeout.Infinite, token);
                return "";
            };
            await f.Controller.ToggleAsync(); await Until(() => f.Host.Output.Current == .2f);
            await f.Controller.CancelAsync(); await f.Controller.Completion;
            Check(f.Controller.IsIdle && !f.Host.CancelEnabled && f.Host.Output.Current == .8f,
                "a throwing cancellation callback cannot skip microphone or output cleanup");
        }
        foreach (bool streaming in new[] { false, true })
        foreach (string failure in new[] { "microphone-dispose", "output-dispose", "output-dispose-unwrapped" })
        {
            using var f = new Fixture(); f.Host.StreamingOutput = streaming; f.Host.LowerOtherAudio = true;
            var events = new List<DiagnosticEvent>(); f.Host.DiagnosticSink = events.Add;
            if (failure.StartsWith("output-", StringComparison.Ordinal))
            {
                f.Host.Output.FailRestore = true;
                if (failure == "output-dispose") f.Host.Output.FailRelease = true;
                else f.Host.Output.ReleaseError = new InvalidOperationException("endpoint disconnected");
            }
            await f.Controller.ToggleAsync(); await Until(() => f.Host.Output.Current == .2f);
            var mic = f.Host.Microphones.Single(); mic.Emit([1, 2]);
            if (failure == "microphone-dispose") mic.DisposeError = new InvalidOperationException("device disconnected");
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Controller.IsIdle && !f.Host.CancelEnabled && f.Host.Insertions.Single().Text == "recognized"
                && f.Host.Results.Count == 0 && f.History.Entries.Single().Status == HistoryStatus.Completed,
                streaming + ": " + failure + " returns normally to delivery without a failure card");
            Check(events.Any(e => e.Code == DiagnosticCode.Failed) && f.Host.Summaries.Last().Outcome == AttemptOutcome.Success,
                failure + ": release failure stays in diagnostics without failing successful dictation");
            if (failure.StartsWith("output-", StringComparison.Ordinal))
                Check(f.Host.Output.Current == .2f && f.Host.Notices.Single().Contains(L10n.Get("AudioDucking.RestoreFailed")),
                    failure + ": failed volume restoration keeps the existing manual-restore warning");
            await f.Controller.ToggleAsync();
            Check(f.Host.Microphones.Count == 2 && f.Controller.Phase == DictationPhase.Recording,
                failure + ": a returned release error cannot lock out the next recording");
            await f.Controller.CancelAsync(); await f.Controller.Completion;
        }
        foreach (string failure in new[] { "recognition-dispose", "pump" })
        {
            using var f = new Fixture(); f.Host.StreamingOutput = f.Host.LowerOtherAudio = true;
            var session = f.Host.QueueSession();
            if (failure == "recognition-dispose") session.DisposeError = new InvalidOperationException("dispose failed");
            else f.Host.Stream = new FakeStream { UpdateOverride = (_, _, _) => Task.FromException<bool>(new InvalidOperationException("target failed")) };
            await f.Controller.ToggleAsync(); await Until(() => f.Host.Output.Current == .2f);
            var mic = f.Host.Microphones.Single(); mic.Emit([1, 2]);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Controller.IsIdle && !f.Host.CancelEnabled && f.Host.Output.Current == .8f && mic.Disposals == 1,
                failure + ": one cleanup exception cannot skip independent audio cleanup or idle state");
        }
    }
}
