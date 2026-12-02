using Verbic;

internal static partial class Program
{
    // Older delivery cases are about policy, not elapsed retention. Advance only the independent
    // retention clock after dispatch; D8 keeps its own delay fixture.
    static async Task<InputDelivery> InsertTestAsync(IInputDeliveryPort port, string text, Func<bool> active, CancellationToken token = default)
    {
        var clock = new DeadlineClock(); var gate = new ClipboardDeliveryGate(clock);
        var result = await InputDeliveryFlow.InsertAsync(port, text, active, token, gate);
        clock.Advance(TimeSpan.FromSeconds(10));
        if (result.Restoration is { } restoration) result = result with { ClipboardRestore = await restoration };
        return result;
    }

    static async Task ClipboardBorrowChecks()
    {
        foreach (string focus in new[] { "normal", "timeout", "native-timeout", "ax-error" })
        {
            var clock = new DeadlineClock(); var gate = new ClipboardDeliveryGate(clock);
            var clipboard = new BorrowedClipboard(); var port = new TimedClipboardPort(clipboard) { Slow = focus == "timeout", NativeStatus = focus == "native-timeout" ? unchecked((int)0x80131505) : focus == "ax-error" ? -25204 : null };
            var events = new List<DiagnosticEvent>();
            var first = await InputDeliveryFlow.InsertAsync(port, "first", () => true, clipboardGate: gate, report: events.Add);
            Check(events.All(DiagnosticSafety.Valid), "clipboard operation metadata respects diagnostic safety validation");
            int seconds = focus is "timeout" or "native-timeout" ? 10 : 3;
            clock.Advance(TimeSpan.FromMilliseconds(seconds * 1000 - 1));
            Check(clipboard.Text == "first" && !first.Restoration!.IsCompleted, "normal/timeout targets retain until the exact three/ten-second boundary");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Check(await first.Restoration! == ClipboardRestoreStatus.Restored && clipboard.Text == "user copy" && gate.Pending.IsCompleted,
                "retention expiry restores the snapshot and drains the chain");
            Check(events.Any(e => e.ClipboardBudgetMs == seconds * 1000 && e.ClipboardOperation == ClipboardOperation.Retain), "retention budget is diagnostic metadata, not user wait");
        }
        foreach (bool copy in new[] { false, true })
        {
            var clock = new DeadlineClock(); var gate = new ClipboardDeliveryGate(clock);
            var clipboard = new BorrowedClipboard(); var port = new TimedClipboardPort(clipboard) { Slow = true };
            var first = await InputDeliveryFlow.InsertAsync(port, "first", () => true, clipboardGate: gate);
            Task pending = gate.Pending;
            clock.Advance(TimeSpan.FromSeconds(1));
            if (copy) { clipboard.Text = "new user copy"; clipboard.Sequence++; }
            port.Slow = false;
            var second = await InputDeliveryFlow.InsertAsync(port, "second", () => true, clipboardGate: gate);
            Check(await first.Restoration! == (copy ? ClipboardRestoreStatus.Changed : ClipboardRestoreStatus.Transferred)
                && port.Snapshots == (copy ? 2 : 1) && ReferenceEquals(pending, gate.Pending) && !pending.IsCompleted,
                "handoff preserves a single global Pending task and snapshots again only after a user copy");
            clock.Advance(TimeSpan.FromSeconds(1));
            var third = await InputDeliveryFlow.InsertAsync(port, "third", () => true, clipboardGate: gate);
            Check(await second.Restoration! == ClipboardRestoreStatus.Transferred && port.Pastes == 3, "A/B/C dispatch once without waiting for retention");
            clock.Advance(TimeSpan.FromSeconds(2));
            Check(clipboard.Text == "third" && !third.Restoration!.IsCompleted, "superseded timers cannot restore a newer transcription");
            clock.Advance(TimeSpan.FromSeconds(1)); await third.Restoration!;
            Check(clipboard.Text == (copy ? "new user copy" : "user copy") && port.Restores == 1 && port.Disposals == port.Snapshots,
                "the last generation restores the correct original and disposes every snapshot once");
        }
        foreach (string failure in new[] { "write", "held", "cancel", "partial" })
        {
            var clock = new DeadlineClock(); var gate = new ClipboardDeliveryGate(clock);
            var clipboard = new BorrowedClipboard(); var port = new TimedClipboardPort(clipboard);
            var first = await InputDeliveryFlow.InsertAsync(port, "first", () => true, clipboardGate: gate);
            using var cancel = new CancellationTokenSource();
            port.Failure = failure; port.Cancel = cancel; port.Wrote = false;
            InputDelivery next = default;
            try { next = await InputDeliveryFlow.InsertAsync(port, "second", () => true, cancel.Token, gate); }
            catch (OperationCanceledException) when (failure == "cancel") { }
            Check(await first.Restoration! == ClipboardRestoreStatus.Transferred, "failed replacement still ends the old attempt as transferred");
            if (failure == "partial")
            {
                Check(!next.Restoration!.IsCompleted && clipboard.Text == "second", "partial dispatch may have delivered Ctrl+V and retains instead of immediately restoring");
                clock.Advance(TimeSpan.FromSeconds(3));
            }
            await gate.Pending;
            Check(clipboard.Text == "user copy" && port.Restores == 1 && port.Disposals == 1,
                failure + ": failed/cancelled replacement restores the inherited snapshot once");
        }
        foreach (string operation in new[] { "snapshot", "write", "restore" })
        {
            var clock = new DeadlineClock(); var gate = new ClipboardDeliveryGate(clock);
            var clipboard = new BorrowedClipboard(); var port = new TimedClipboardPort(clipboard) { Block = operation };
            var events = new List<DiagnosticEvent>();
            Task<InputDelivery> inserting = InputDeliveryFlow.InsertAsync(port, "first", () => true, clipboardGate: gate, report: events.Add);
            if (operation == "restore") { await inserting; clock.Advance(TimeSpan.FromSeconds(3)); }
            await Until(() => port.Blocked);
            int budget = operation == "snapshot" ? 2000 : operation == "write" ? 500 : 1000;
            clock.Advance(TimeSpan.FromMilliseconds(budget - 1));
            Check(!events.Any(e => e.Error == DiagnosticError.Timeout) && (operation == "restore" || !inserting.IsCompleted),
                "native operation does not expire before its complete budget");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            var result = await inserting;
            await Until(() => events.Any(e => e.Error == DiagnosticError.Timeout));
            Check(!gate.Pending.IsCompleted && result.ShowResult == (operation != "restore") && port.Pastes == (operation == "restore" ? 1 : 0),
                operation + ": deadline releases UI but not the actual native owner");
            var other = new TimedClipboardPort(clipboard);
            var waiting = InputDeliveryFlow.InsertAsync(other, "next", () => true, clipboardGate: gate);
            clock.Advance(TimeSpan.FromMilliseconds(1999)); Check(!waiting.IsCompleted, "busy native operation retains the full two-second admission budget");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Check((await waiting).ClipboardWaitExpired && other.Snapshots == 0 && other.Pastes == 0, "native-busy admission expires without touching the clipboard");
            // The late write also must not overwrite a user copy made after it published.
            port.Release.SetResult(); await result.Restoration!;
            Check(clipboard.Text == "user copy" && port.Disposals == 1 && gate.Pending.IsCompleted && other.Pastes == 0,
                operation + ": actual return performs cleanup once and never revives the expired next delivery");
        }
        {
            var clock = new DeadlineClock(); var gate = new ClipboardDeliveryGate(clock);
            var clipboard = new BorrowedClipboard(); var port = new TimedClipboardPort(clipboard) { Block = "snapshot" };
            using var cancel = new CancellationTokenSource();
            var inserting = InputDeliveryFlow.InsertAsync(port, "cancelled", () => true, cancel.Token, gate);
            await Until(() => port.Blocked);
            Task exit = gate.BeginExitAsync(); cancel.Cancel();
            try { await inserting; } catch (OperationCanceledException) { }
            Check(!exit.IsCompleted && port.Pastes == 0 && port.Closes == 0, "ordinary exit cannot release a snapshot still executing after cancellation");
            port.Release.SetResult(); await exit;
            Check(port.Writes == 0 && port.Disposals == 1 && port.Closes == 1 && clipboard.Text == "user copy",
                "late snapshot on exit only disposes; it never borrows or writes the clipboard");
        }
        foreach (bool queued in new[] { false, true })
        {
            var clock = new DeadlineClock(); var gate = new ClipboardDeliveryGate(clock);
            var clipboard = new BorrowedClipboard(); var port = new TimedClipboardPort(clipboard) { Block = "write", BlockBefore = queued };
            var inserting = InputDeliveryFlow.InsertAsync(port, "late", () => true, clipboardGate: gate);
            await Until(() => port.Blocked);
            clock.Advance(TimeSpan.FromMilliseconds(500)); var result = await inserting;
            clipboard.Text = "new copy"; clipboard.Sequence++;
            port.Release.SetResult(); await result.Restoration!;
            Check(clipboard.Text == "new copy" && port.Writes == (queued ? 0 : 1) && port.Pastes == 0 && port.Disposals == 1,
                "a queued abandoned write never runs; a late native return cannot adopt a newer user sequence");
        }
        {
            var clock = new DeadlineClock(); var gate = new ClipboardDeliveryGate(clock);
            var clipboard = new BorrowedClipboard(); var port = new TimedClipboardPort(clipboard);
            var first = await InputDeliveryFlow.InsertAsync(port, "first", () => true, clipboardGate: gate);
            clock.Advance(TimeSpan.FromSeconds(3)); // Expired timer, but its continuation has not claimed restoration.
            var second = await InputDeliveryFlow.InsertAsync(port, "second", () => true, clipboardGate: gate);
            var outcome = await first.Restoration!;
            Check(outcome is ClipboardRestoreStatus.Transferred or ClipboardRestoreStatus.Restored
                && port.Snapshots == (outcome == ClipboardRestoreStatus.Transferred ? 1 : 2),
                "retention deadline versus handoff elects one owner and uses the corresponding snapshot");
            await Task.Yield();
            Check(clipboard.Text == "second" && port.Restores == (outcome == ClipboardRestoreStatus.Transferred ? 0 : 1), "late cancelled timer cannot overwrite the winning generation");
            await gate.BeginExitAsync(); await second.Restoration!;
        }
        {
            var clock = new DeadlineClock(); var gate = new ClipboardDeliveryGate(clock);
            var clipboard = new BorrowedClipboard(); var port = new TimedClipboardPort(clipboard) { Block = "restore", BlockBefore = true };
            var result = await InputDeliveryFlow.InsertAsync(port, "text", () => true, clipboardGate: gate);
            Task exit = gate.BeginExitAsync(); await Until(() => port.Blocked);
            Check(!exit.IsCompleted && port.Closes == 0, "executor cannot close ahead of an in-flight ordinary-exit restoration");
            clipboard.Text = "new copy"; clipboard.Sequence++;
            port.Release.SetResult(); await exit;
            Check(await result.Restoration! == ClipboardRestoreStatus.Changed && port.Restores == 0 && clipboard.Text == "new copy",
                "exit restoration rechecks sequence on the actual worker, after queueing");
        }
        foreach (bool copy in new[] { false, true })
        {
            var clock = new DeadlineClock(); var gate = new ClipboardDeliveryGate(clock);
            var clipboard = new BorrowedClipboard(); var port = new TimedClipboardPort(clipboard) { Slow = true };
            var result = await InputDeliveryFlow.InsertAsync(port, "text", () => true, clipboardGate: gate);
            if (copy) { clipboard.Text = "new copy"; clipboard.Sequence++; }
            Task exit = gate.BeginExitAsync(); await exit;
            Check(await result.Restoration! == (copy ? ClipboardRestoreStatus.Changed : ClipboardRestoreStatus.Restored)
                && clipboard.Text == (copy ? "new copy" : "user copy") && port.Closes == 1,
                "ordinary exit bypasses ten-second retention, preserves new copies and closes the executor after draining");
            await gate.BeginExitAsync(); Check(port.Closes == 1, "duplicate exit shares the same close task");
        }
    }

    sealed class TimedClipboardPort(BorrowedClipboard clipboard) : IInputDeliveryPort
    {
        internal int Snapshots, Writes, Pastes, Restores, Disposals, Closes;
        internal bool Slow, Blocked, BlockBefore;
        internal int? NativeStatus;
        internal string Block = "", Failure = "";
        internal CancellationTokenSource? Cancel;
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Wrote;
        public bool ShortcutHeld() => Failure == "held" && Wrote;
        public InputTarget? Target() => new(1, "fixture.editor", false);
        public Task<InputFocus> InspectAsync(InputTarget target) => Task.FromResult(new InputFocus(true, false, Slow ? AccessibilityStatus.Timeout : NativeStatus is not null ? AccessibilityStatus.Failed : AccessibilityStatus.Editable, NativeStatus));
        public bool SameTarget(InputTarget target) => true;
        public long ClipboardSequence => clipboard.Sequence;
        public IInputClipboardSnapshot Snapshot() { Snapshots++; return new Backup(this, clipboard, clipboard.Text); }
        public ClipboardWrite Write(string text)
        {
            Writes++;
            if (Failure == "write") return new(false, -1);
            clipboard.Text = text; Wrote = true; clipboard.Sequence++;
            if (Failure == "cancel") Cancel!.Cancel();
            return new(true, clipboard.Sequence);
        }
        public InputDispatch Paste() { Pastes++; return Failure == "partial" ? InputDispatch.Partial : InputDispatch.Sent; }
        public Task Delay(int milliseconds) => Task.CompletedTask;
        public async Task<T> ClipboardAsync<T>(Func<T> action)
        {
            bool block = (Block == "snapshot" && typeof(T) == typeof(ClipboardCapture))
                || (Block == "write" && typeof(T) == typeof(ClipboardWrite))
                || (Block == "restore" && typeof(T) == typeof(ClipboardRestoreStatus));
            if (block && BlockBefore) { Blocked = true; await Release.Task; }
            T result = action();
            if (block && !BlockBefore) { Blocked = true; await Release.Task; }
            return result;
        }
        public Task CloseClipboardAsync() { Closes++; return Task.CompletedTask; }
        sealed class Backup(TimedClipboardPort port, BorrowedClipboard clipboard, string text) : IInputClipboardSnapshot
        {
            public bool Complete => true;
            public bool Restore() { port.Restores++; clipboard.Text = text; clipboard.Sequence++; return true; }
            public void Dispose() => port.Disposals++;
        }
    }
}
