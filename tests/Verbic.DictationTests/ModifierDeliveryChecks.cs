using Verbic;

internal static partial class Program
{
    static async Task ModifierDeliveryChecks()
    {
        foreach (string stage in new[] { "inspect", "write", "native" })
        foreach (bool release in new[] { false, true })
        {
            var port = new ModifierPort(stage, release);
            var result = await InsertTestAsync(port, "dictation", () => true);
            await result.Restoration!;
            Check(result.Code == (release ? InputReason.PasteDispatched : InputReason.ShortcutHeld)
                && result.ShowResult != release && port.Sent == (release ? 1 : 0),
                stage + ": a late modifier waits or retains the complete result without sending modified keys");
            Check(port.Waited == (release ? 300 : 1000) && port.Clipboard == "original",
                stage + ": initial and final waits share one second and restoration still completes");
        }
        foreach (bool copy in new[] { false, true })
        {
            var port = new ModifierPort("write", true);
            port.DuringWait = () => { if (copy) port.Copy(); else port.TargetChanged = true; };
            var result = await InsertTestAsync(port, "dictation", () => true);
            await result.Restoration!;
            Check(port.Sent == 0 && result.Code == (copy ? InputReason.ClipboardChanged : InputReason.TargetChanged)
                && port.Clipboard == (copy ? "new copy" : "original"),
                "waiting rechecks target and clipboard before dispatch and preserves a user's copy");
        }
        using (var cancellation = new CancellationTokenSource())
        {
            var port = new ModifierPort("write", false);
            port.DuringWait = cancellation.Cancel;
            bool cancelled = false;
            try { await InsertTestAsync(port, "dictation", () => true, cancellation.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled && port.Sent == 0 && port.Clipboard == "original", "cancelling the final key wait sends nothing and still restores");
        }
        using (var f = new Fixture())
        {
            var pause = Gate<bool>(); var port = new ModifierPort("write", true) { Pause = pause.Task };
            f.Host.CancellableInputOverride = (text, active, token) => InsertTestAsync(port, text, active, token);
            await f.Controller.ToggleAsync(); await f.Controller.StopAsync();
            await Until(() => port.WaitingAfterWrite);
            await f.Controller.ActivateAsync(Confirm(Press(73)));
            Check(f.Controller.Phase == DictationPhase.Finishing && f.Host.Microphones.Count == 1 && f.Host.ProcessingHints == 1,
                "a next shortcut during D8 waiting remains rejected by the finishing controller");
            pause.SetResult(true); await f.Controller.Completion;
            Check(f.Controller.IsIdle && port.Sent == 1 && f.Host.Microphones.Count == 1,
                "release dispatches once without replaying a rejected shortcut");
        }
    }

    sealed class ModifierPort(string stage, bool release) : IInputDeliveryPort
    {
        internal int Waited, Sent;
        internal string Clipboard = "original";
        internal bool TargetChanged, WaitingAfterWrite;
        internal Action? DuringWait;
        internal Task? Pause;
        bool late, written, nativeHeld;
        long sequence;
        public bool ShortcutHeld() => Waited < 200 || (late && (!release || Waited < 300));
        public InputTarget? Target() => new(1, "fixture.editor", false);
        public Task<InputFocus> InspectAsync(InputTarget target)
        {
            if (stage == "inspect") late = true;
            return Task.FromResult(new InputFocus(true, false, AccessibilityStatus.Editable));
        }
        public bool SameTarget(InputTarget target) => !TargetChanged;
        public long ClipboardSequence => sequence;
        public IInputClipboardSnapshot Snapshot() => new Backup(this);
        public ClipboardWrite Write(string text)
        {
            written = true; Clipboard = text;
            if (stage == "write") late = true;
            return new(true, ++sequence);
        }
        public InputDispatch Paste()
        {
            if (stage == "native" && (!release || !nativeHeld)) { nativeHeld = true; late = true; return InputDispatch.Held; }
            Sent++; return InputDispatch.Sent;
        }
        public async Task Delay(int milliseconds)
        {
            if (milliseconds == 500) return;
            Check(milliseconds == 50, "modifier polling interval is 50ms");
            Waited += milliseconds;
            if (written)
            {
                WaitingAfterWrite = true;
                DuringWait?.Invoke();
                if (Pause is not null) await Pause;
            }
        }
        internal void Copy() { Clipboard = "new copy"; sequence++; }
        sealed class Backup(ModifierPort owner) : IInputClipboardSnapshot
        {
            public bool Complete => true;
            public bool Restore() { owner.Clipboard = "original"; owner.sequence++; return true; }
            public void Dispose() { }
        }
    }
}
