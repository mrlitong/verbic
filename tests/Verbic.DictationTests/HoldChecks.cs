using Verbic;

internal static partial class Program
{
    static ShortcutActivation Held(ShortcutActivation a) => a with { Kind = ShortcutActivationKind.Held, Held = true };
    static ShortcutActivation Released(ShortcutActivation a, bool held) => a with { Kind = ShortcutActivationKind.Released, Held = held };

    static async Task HoldChecks()
    {
        foreach (bool streaming in new[] { false, true })
        foreach (bool modifier in new[] { false, true })
        foreach (bool hold in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = streaming;
            var press = Press(501);
            if (modifier)
            {
                await f.Controller.ActivateAsync(press);
                f.Host.Microphones.Single().Emit([1, 2]);
                Check(!f.Host.OverlayVisible && f.Host.Summaries.Count == 0 && f.History.Entries.Count == 0,
                    "modifier candidate retains hidden audio without history or summary");
            }
            await f.Controller.ActivateAsync(Confirm(press) with { Held = modifier && hold });
            if (!modifier && hold) await f.Controller.ActivateAsync(Held(press));
            f.Host.Microphones.Single().Emit([3, 4]);
            await f.Controller.ActivateAsync(Released(press, hold));
            if (!hold)
            {
                Check(f.Controller.Phase == DictationPhase.Recording, "short release preserves toggle recording");
                await f.Controller.ActivateAsync(Confirm(Press(502)));
            }
            await f.Controller.Completion;
            Check(f.Host.Sessions.Single().Audio.SequenceEqual(modifier ? new byte[] { 1, 2, 3, 4 } : new byte[] { 3, 4 }),
                "hold and tap confirmation preserve prefix audio exactly once in order");
            await f.Controller.ActivateAsync(Released(Press(502), true));
            Check(f.Controller.IsIdle && f.Host.Microphones.Count == 1 && f.Host.Insertions.Count == 1,
                $"streaming={streaming} modifier={modifier} hold={hold}: one recording and delivery, stop-key release cannot restart");
        }
        foreach (bool streaming in new[] { false, true })
        foreach (bool held in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = streaming;
            var p = Press(608);
            await f.Controller.ActivateAsync(Confirm(p) with { Held = held });
            if (!held) await f.Controller.ActivateAsync(Released(p, false));
            var mic = f.Host.Microphones.Single();
            mic.Emit([1, 2, 3, 4]);
            Task stop = f.Controller.StopForSessionInactiveAsync();
            if (held) await f.Controller.ActivateAsync(Reject(p) with { Held = true });
            await f.Controller.StopForSessionInactiveAsync(); // Lock and sleep can both arrive.
            await stop;
            await f.Controller.Completion;
            Check(mic.Stops == 1 && mic.Disposals == 1 && f.Controller.IsIdle
                && f.Host.Sessions.Single().Audio.SequenceEqual(new byte[] { 1, 2, 3, 4 })
                && f.History.Entries.Single() is { Status: HistoryStatus.Completed, Text: "recognized" }
                && f.Host.Insertions.Count == 1, "session interruption finishes tap and hold recordings exactly once");
        }
        using (var f = new Fixture())
        {
            f.Host.BatchOverride = (_, _, _) => Task.FromException<string>(new HttpRequestException("offline"));
            await f.Controller.ToggleAsync();
            f.Host.Microphones.Single().Emit([1, 2]);
            await f.Controller.StopForSessionInactiveAsync(); await f.Controller.Completion;
            var entry = f.History.Entries.Single();
            Check(f.History.CanRetry(entry) && f.History.ReadAudio(entry.Id).SequenceEqual(new byte[] { 1, 2 }),
                "network failure after automatic finish preserves the captured audio for retry");
            f.Host.BatchOverride = null;
            await f.Controller.RetryHistoryAsync(entry.Id); await f.Controller.Completion;
            Check(f.History.Find(entry.Id) is { Status: HistoryStatus.Completed, Text: "recognized" }
                && f.Host.Microphones.Count == 1, "retry after sleep reuses the recording without reopening the microphone");
        }
        foreach (bool finish in new[] { false, true })
        using (var f = new Fixture())
        {
            var p = Press(601); await f.Controller.ActivateAsync(p);
            await f.Controller.ActivateAsync(Confirm(p) with { Held = true });
            if (finish) { await f.Controller.StopAsync(); await f.Controller.Completion; }
            else await f.Controller.CancelAsync();
            await f.Controller.ActivateAsync(Released(p, true));
            Check(f.Controller.IsIdle && f.Host.Microphones.Count == 1 && f.Host.Insertions.Count == (finish ? 1 : 0),
                "button/Escape before hold release consumes the original gesture");
        }
        foreach (bool contaminate in new[] { false, true })
        using (var f = new Fixture())
        {
            await f.Controller.ToggleAsync(); var p = Press(602);
            await f.Controller.ActivateAsync(p);
            await f.Controller.ActivateAsync(Confirm(p) with { Held = true });
            Check(f.Controller.Phase == DictationPhase.Recording, "a held modifier stop probe does not stop toggle recording early");
            if (contaminate)
            {
                await f.Controller.ActivateAsync(Reject(p) with { Held = true });
                Check(f.Controller.Phase == DictationPhase.Recording, "modifier plus another key does not cancel toggle recording");
                await f.Controller.CancelAsync();
            }
            else { await f.Controller.ActivateAsync(Released(p, true)); await f.Controller.Completion; }
        }
        using (var f = new Fixture())
        {
            var p = Press(603); await f.Controller.ActivateAsync(p);
            await f.Controller.ActivateAsync(Confirm(p) with { Held = true });
            await f.Controller.ActivateAsync(Reject(p) with { Held = true });
            Check(f.Controller.IsIdle && f.History.Entries.Count == 0 && f.Host.Insertions.Count == 0
                && f.Host.Summaries.Single().Outcome == AttemptOutcome.Cancelled,
                "another key after hold confirmation actively cancels without failed history or delivery");
        }
        foreach (bool hold in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.OpenGate = Gate<bool>(); var p = Press(604);
            Task start = f.Controller.ActivateAsync(Confirm(p)); await f.Host.OpenEntered.Task;
            if (hold) await f.Controller.ActivateAsync(Held(p));
            Task release = f.Controller.ActivateAsync(Released(p, hold));
            Check(!f.Host.OverlayVisible, "early release does not show a capsule before microphone startup");
            f.Host.OpenGate.SetResult(true); await Task.WhenAll(start, release);
            if (hold) await f.Controller.Completion;
            else { Check(f.Controller.Phase == DictationPhase.Recording, "short release before startup stays recording"); await f.Controller.CancelAsync(); }
            Check(f.Controller.IsIdle && f.Host.Microphones.Count == 1, "early hold release stops after startup without reopening");
        }
        foreach (bool released in new[] { false, true })
        foreach (bool modifier in new[] { false, true })
        using (var f = new Fixture())
        {
            await f.Controller.ToggleAsync(); var mic = f.Host.Microphones.Single(); mic.DisposeGate = Gate<bool>();
            Task cancel = f.Controller.CancelAsync(); await mic.DisposeEntered.Task;
            var p = Press(605);
            if (modifier) await f.Controller.ActivateAsync(p);
            await f.Controller.ActivateAsync(Confirm(p) with { Held = modifier });
            if (!modifier) await f.Controller.ActivateAsync(Held(p));
            if (released) await f.Controller.ActivateAsync(Released(p, true));
            mic.DisposeGate.SetResult(true); await cancel;
            if (released)
                Check(f.Controller.IsIdle && f.Host.Microphones.Count == 1 && f.Host.Results.Count == 1,
                    "hold released during cleanup never opens later and reports unavailable audio");
            else
            {
                await f.Controller.ActivateAsync(Released(p, true)); await f.Controller.Completion;
                Check(f.Controller.IsIdle && f.Host.Microphones.Count == 2, "queued held gesture inherits release-to-finish after audio handoff");
            }
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            var session = f.Host.QueueSession(); var result = Gate<string>(); session.RunOverride = (_, _) => result.Task;
            var p = Press(607); await f.Controller.ActivateAsync(p);
            await f.Controller.ActivateAsync(Confirm(p) with { Held = true });
            await f.Controller.StopAsync();
            await f.Controller.ActivateAsync(Reject(p) with { Held = true });
            Check(f.Controller.Phase == DictationPhase.Finishing, "gesture invalidation after Finish cannot cancel submitted recognition");
            result.SetResult("finished"); await f.Controller.Completion;
        }
        using (var f = new Fixture())
        {
            await f.Controller.ToggleAsync(); var p = Press(606); await f.Controller.ActivateAsync(p);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            await f.Controller.ActivateAsync(Confirm(p)); await f.Controller.ActivateAsync(Released(p, false));
            Check(f.Controller.IsIdle && f.Host.Microphones.Count == 1, "modifier stop probe cannot restart after a button finishes its recording");
        }
    }
}
