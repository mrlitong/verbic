using Verbic;

internal static partial class Program
{
    sealed class BorrowedClipboard
    {
        internal string Text = "user copy";
        internal long Sequence = 100;
        internal readonly List<string> Operations = [];
    }
    sealed class BorrowPort(BorrowedClipboard clipboard, string name) : IInputDeliveryPort
    {
        internal TaskCompletionSource<bool>? RestoreGate;
        internal bool RestoreWaiting, FailRestore;
        internal int Inspections, Snapshots, Writes, Pastes, Disposals;
        public bool ShortcutHeld() => false;
        public InputTarget? Target() => new(1, "fixture.editor", false);
        public Task<InputFocus> InspectAsync(InputTarget target) { Inspections++; return Task.FromResult(new InputFocus(true, false, AccessibilityStatus.Editable)); }
        public bool SameTarget(InputTarget target) => true;
        public long ClipboardSequence => clipboard.Sequence;
        public IInputClipboardSnapshot Snapshot() { Snapshots++; clipboard.Operations.Add(name + ":snapshot:" + clipboard.Text); return new Backup(this, clipboard, clipboard.Text); }
        public ClipboardWrite Write(string text) { Writes++; clipboard.Text = text; return new(true, ++clipboard.Sequence); }
        public InputDispatch Paste() { Pastes++; clipboard.Operations.Add(name + ":paste:" + clipboard.Text); return InputDispatch.Sent; }
        public Task Delay(int milliseconds) => Task.CompletedTask;
        public async Task<T> ClipboardAsync<T>(Func<T> action)
        {
            if (typeof(T) == typeof(ClipboardRestoreStatus))
            {
                RestoreWaiting = true;
                if (RestoreGate is not null) await RestoreGate.Task;
            }
            return action();
        }
        sealed class Backup(BorrowPort port, BorrowedClipboard clipboard, string text) : IInputClipboardSnapshot
        {
            public bool Complete => true;
            public bool Restore()
            {
                clipboard.Operations.Add("restore:" + text);
                if (port.FailRestore) throw new System.Runtime.InteropServices.ExternalException();
                clipboard.Text = text; clipboard.Sequence++; return true;
            }
            public void Dispose() => port.Disposals++;
        }
    }

    static async Task ActivationChecks()
    {
        foreach (bool streaming in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = streaming;
            var clock = new DeadlineClock(); var clipboard = new BorrowedClipboard(); var gate = new ClipboardDeliveryGate(clock);
            var first = new BorrowPort(clipboard, "first") { RestoreGate = Gate<bool>() };
            var second = new BorrowPort(clipboard, "second"); int inserts = 0;
            var events = new List<DiagnosticEvent>(); f.Host.DiagnosticSink = events.Add;
            f.Host.CancellableInputOverride = (text, active, token) => InputDeliveryFlow.InsertAsync(++inserts == 1 ? first : second, text, active, token, gate);
            await f.Controller.ToggleAsync(); await f.Controller.StopAsync();
            await Until(() => first.Pastes == 1 && f.Controller.IsIdle);
            Task oldCompletion = f.Controller.Completion;
            Check(!oldCompletion.IsCompleted && !f.Host.CancelEnabled && !f.Host.OverlayVisible
                && events.Any(e => e.Stage == AttemptStage.PasteDispatched) && !events.Any(e => e.Stage == AttemptStage.DeliveryFinished),
                streaming + ": dispatch releases controller and Escape before clipboard restoration, with separate timing");
            await f.Controller.ActivateAsync(Confirm(Press(21)));
            Check(f.Host.Microphones.Count == 2 && f.Controller.Phase == DictationPhase.Recording && f.Host.CancelEnabled,
                "shortcut during the retention tail starts a new microphone and registers its own Escape");
            await f.Controller.StopAsync(); await Until(() => inserts == 2);
            Task newCompletion = f.Controller.Completion;
            await Until(() => second.Pastes == 1 && f.Controller.IsIdle);
            await oldCompletion;
            Check(events.Any(e => e.ClipboardRestore == ClipboardRestoreStatus.Transferred) && f.Host.Results.Count == 0,
                "transferred old delivery completes its diagnostic without warnings or a result card");
            Check(second.Snapshots == 0 && !gate.Pending.IsCompleted && !newCompletion.IsCompleted,
                "second delivery takes over without a snapshot while the global chain remains pending");
            clock.Advance(TimeSpan.FromSeconds(3));
            await Until(() => first.RestoreWaiting);
            first.RestoreGate.SetResult(true);
            await newCompletion;
            Check(first.Pastes == 1 && second.Pastes == 1 && first.Disposals == 1 && second.Disposals == 0
                && clipboard.Text == "user copy" && clipboard.Operations.Count(v => v == "restore:user copy") == 1,
                "consecutive dictations transfer and restore the original snapshot exactly once");
        }
        foreach (bool cancel in new[] { false, true })
        using (var f = new Fixture())
        {
            if (cancel)
            {
                f.Host.LowerOtherAudio = true;
                f.Host.AudioStartupOverride = () => Task.FromException<IDisposable?>(new OutputVolumeException());
            }
            var clock = new DeadlineClock(); var gate = new ClipboardDeliveryGate(clock); var clipboard = new BorrowedClipboard();
            var first = new BorrowPort(clipboard, "first") { RestoreGate = Gate<bool>() };
            InputDelivery previous = await InputDeliveryFlow.InsertAsync(first, "previous", () => true, clipboardGate: gate);
            clock.Advance(TimeSpan.FromSeconds(3)); await Until(() => first.RestoreWaiting);
            var next = new BorrowPort(clipboard, "next"); var events = new List<DiagnosticEvent>(); f.Host.DiagnosticSink = events.Add;
            f.Host.CancellableInputOverride = (text, active, token) => InputDeliveryFlow.InsertAsync(next, text, active, token, gate);
            await f.Controller.ToggleAsync(); await f.Controller.StopAsync(); await Until(() => f.Host.Insertions.Count == 1);
            var entry = f.History.Entries.Single();
            if (cancel) await f.Controller.CancelAsync();
            else { clock.Advance(TimeSpan.FromMilliseconds(1999)); Check(!f.Controller.IsIdle, "clipboard wait retains the full two-second budget"); clock.Advance(TimeSpan.FromMilliseconds(1)); }
            await f.Controller.Completion;
            Check(f.Controller.IsIdle && next.Inspections == 1 && next.Snapshots == 0 && next.Writes == 0 && next.Pastes == 0
                && f.History.Find(entry.Id)?.Status == HistoryStatus.Completed, "cancel or wait expiry never touches the busy clipboard and preserves completed history");
            Check(cancel ? f.Host.Results.Count == 0 : f.Host.Results is [{ Text: "recognized" }]
                && f.Host.Results[0].Message == L10n.Get("DesktopInput.ClipboardBusyCopy")
                && events.Count(e => e.Area == DiagnosticArea.Delivery && e.Error == DiagnosticError.Timeout) == 1,
                "cancel stays silent; clipboard wait expiry retains full text and records one timeout");
            first.RestoreGate.SetResult(true); await previous.Restoration!;
            Check(next.Pastes == 0 && first.Disposals == 1, "late release cannot revive an expired or cancelled paste");
        }
        foreach (bool copy in new[] { false, true })
        {
            var clock = new DeadlineClock(); var clipboard = new BorrowedClipboard(); var gate = new ClipboardDeliveryGate(clock);
            var port = new BorrowPort(clipboard, "restore") { RestoreGate = Gate<bool>(), FailRestore = !copy };
            var result = await InputDeliveryFlow.InsertAsync(port, "dictation", () => true, clipboardGate: gate);
            if (copy) { clipboard.Text = "new user copy"; clipboard.Sequence++; }
            clock.Advance(TimeSpan.FromSeconds(3));
            port.RestoreGate.SetResult(true); var status = await result.Restoration!;
            Check(status == (copy ? ClipboardRestoreStatus.Changed : ClipboardRestoreStatus.Failed)
                && (!copy || clipboard.Text == "new user copy") && port.Disposals == 1 && gate.Pending.IsCompleted,
                "user copies and native restore errors both release the borrow exactly once");
        }
        foreach (bool originalConfirmed in new[] { false, true })
        foreach (bool queuedConfirmed in new[] { false, true })
        foreach (bool releaseFails in new[] { false, true })
        using (var f = new Fixture())
        {
            var original = Press(1); await f.Controller.ActivateAsync(original);
            if (originalConfirmed) await f.Controller.ActivateAsync(Confirm(original));
            var mic = f.Host.Microphones.Single(); mic.DisposeGate = Gate<bool>();
            if (releaseFails) mic.DisposeError = new InvalidOperationException("disconnected");
            Task cancel = originalConfirmed ? f.Controller.CancelAsync() : f.Controller.ActivateAsync(Reject(original));
            await mic.DisposeEntered.Task;
            var next = Press(2); await f.Controller.ActivateAsync(next);
            if (queuedConfirmed) await f.Controller.ActivateAsync(Confirm(next));
            Check(f.Host.Microphones.Count == 1, "pending activation cannot overlap the original microphone release");
            mic.DisposeGate.SetResult(true); await cancel;
            Check(f.Host.Microphones.Count == 2 && f.Controller.Phase == (queuedConfirmed ? DictationPhase.Recording : DictationPhase.Preparing),
                "release return, including error, consumes exactly one pressed or confirmed request");
            await f.Controller.ActivateAsync(Confirm(next));
            Check(f.Controller.Phase == DictationPhase.Recording, "confirmation or duplicate confirmation never stops the replayed candidate");
            await f.Controller.CancelAsync();
        }
        foreach (bool confirmed in new[] { false, true })
        {
            var clock = new DeadlineClock(); using var f = new Fixture(clock);
            var original = Press(1); await f.Controller.ActivateAsync(original);
            var mic = f.Host.Microphones.Single(); mic.DisposeGate = Gate<bool>();
            Task cancel = f.Controller.ActivateAsync(Reject(original)); await mic.DisposeEntered.Task;
            var next = Press(2); await f.Controller.ActivateAsync(next);
            clock.Advance(TimeSpan.FromSeconds(1));
            if (confirmed) await f.Controller.ActivateAsync(Confirm(next));
            clock.Advance(TimeSpan.FromSeconds(1)); await cancel;
            Check(f.Controller.IsIdle && f.Host.Microphones.Count == 1 && f.Host.Results.Count == (confirmed ? 1 : 0)
                && (!confirmed || f.Host.Results[0].Message == L10n.Get("App.AudioReleasePending")),
                "new confirmation cannot extend the original cancellation deadline; only confirmed expiry is visible");
            mic.DisposeGate.SetResult(true); await f.Controller.WaitForAudioReleaseAsync();
            if (!confirmed) await f.Controller.ActivateAsync(Confirm(next));
            Check(f.Host.Microphones.Count == 1, "late release or confirmation cannot revive the expired request");
            await f.Controller.ActivateAsync(Confirm(Press(3))); Check(f.Host.Microphones.Count == 2, "a fresh activation works after late release");
            await f.Controller.CancelAsync();
        }
        foreach (string action in new[] { "escape", "candidate-cancel", "paused", "replace" })
        using (var f = new Fixture())
        {
            var events = new List<DiagnosticEvent>(); f.Host.DiagnosticSink = events.Add;
            var original = Press(1); await f.Controller.ActivateAsync(original);
            var mic = f.Host.Microphones.Single(); mic.DisposeGate = Gate<bool>();
            Task cancel = f.Controller.ActivateAsync(Reject(original)); await mic.DisposeEntered.Task;
            var next = Press(2); await f.Controller.ActivateAsync(next);
            Task? repeated = null;
            if (action == "escape") repeated = f.Controller.CancelAsync();
            if (action == "candidate-cancel") await f.Controller.ActivateAsync(Reject(next));
            if (action == "paused") { f.Host.CanActivate = false; f.Controller.DiscardPendingActivation(ActivationReason.BridgePaused); }
            if (action == "replace") await f.Controller.ActivateAsync(Confirm(Press(3)));
            mic.DisposeGate.SetResult(true); await cancel; if (repeated is not null) await repeated;
            Check(f.Host.Microphones.Count == (action == "replace" ? 2 : 1), action + ": only the surviving latest request may start");
            Check(events.Any(e => e.Code == DiagnosticCode.ActivationDisposition && e.Candidate == 2 && e.Activation == ActivationDisposition.Deferred)
                && events.All(DiagnosticSafety.Valid), "abnormal activation decisions retain candidate and closed validated categories");
            if (action == "replace") { Check(events.Any(e => e.Activation == ActivationDisposition.Replaced), "superseded request is diagnosed"); await f.Controller.CancelAsync(); }
        }
        using (var f = new Fixture())
        {
            await f.Controller.ToggleAsync();
            var mic = f.Host.Microphones.Single(); mic.DisposeGate = Gate<bool>(); mic.Emit([1, 2]);
            mic.Fail("microphone disconnected"); await mic.DisposeEntered.Task;
            await f.Controller.ActivateAsync(Confirm(Press(2)));
            mic.DisposeGate.SetResult(true); await Until(() => f.Controller.IsIdle);
            Check(f.Host.Microphones.Count == 1 && f.Host.Results.Count == 1, "failure cleanup never queues an automatic restart");
        }
        using (var f = new Fixture())
        {
            f.Host.OpenGate = Gate<bool>();
            Task start = f.Controller.ActivateAsync(Confirm(Press(1))); await f.Host.OpenEntered.Task;
            Task stop = f.Controller.ActivateAsync(Confirm(Press(2)));
            Check(f.Controller.Phase == DictationPhase.Connecting && !stop.IsCompleted && f.Host.ProcessingHints == 0,
                "Connecting shortcut retains StopAfterStart instead of queueing or showing a busy hint");
            f.Host.OpenGate.SetResult(true); await Task.WhenAll(start, stop); await f.Controller.Completion;
            Check(f.Controller.IsIdle && f.Host.Microphones.Count == 1 && f.Host.Microphones[0].Disposals == 1,
                "stop during opening ends the same microphone after startup");
        }
        using (var f = new Fixture())
        {
            var correction = Gate<CorrectionResult>(); f.Host.CorrectOverride = (_, _, _) => correction.Task;
            await f.Controller.ToggleAsync(); await f.Controller.StopAsync();
            Task oldCompletion = f.Controller.Completion;
            Task cancel = f.Controller.CancelAsync();
            await f.Controller.ActivateAsync(Confirm(Press(2))); await cancel;
            Check(f.Host.Microphones.Count == 2 && f.Controller.Phase == DictationPhase.Recording && !oldCompletion.IsCompleted,
                "actual audio release hands off a queued recording without waiting for a cancelled model callback");
            correction.SetResult(new("late", CorrectionOutcome.Success)); await oldCompletion;
            Check(f.Controller.Phase == DictationPhase.Recording && f.Host.CancelEnabled && f.Host.Results.Count == 0,
                "late correction cleanup cannot clear the new recording or its Escape");
            await f.Controller.CancelAsync();
        }
        foreach (bool streaming in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = streaming; f.Host.Polish = false;
            var result = Gate<string>(); var session = f.Host.QueueSession(); session.RunOverride = (_, _) => result.Task;
            await f.Controller.ActivateAsync(Confirm(Press(1)));
            await f.Controller.ActivateAsync(Confirm(Press(2)));
            Check(f.Controller.Phase == DictationPhase.Finishing, "recording shortcut continues to end the current recording");
            await f.Controller.ActivateAsync(Confirm(Press(3))); await f.Controller.ActivateAsync(Confirm(Press(4)));
            var held = Press(5); await f.Controller.ActivateAsync(held);
            Check(f.Host.ProcessingHints == 2 && f.Host.Microphones.Count == 1, "processing confirmations show feedback without queueing or reopening hardware");
            result.SetResult("final"); await f.Controller.Completion;
            await f.Controller.ActivateAsync(Confirm(held));
            Check(f.Controller.IsIdle && f.Host.Microphones.Count == 1, "a processing-time press released after Idle cannot start a dictation");
        }
    }
}
