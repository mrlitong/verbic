using Verbic;

internal static partial class Program
{
    static async Task DeliveryChecks()
    {
        // A missing target (including macOS), a rejected first update, and an unconfirmed native write
        // must not all be treated as an already delivered transcript.
        foreach (string scenario in new[] { "missing", "unwritten", "uncertain", "accepted" })
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            f.Host.Stream = scenario == "missing" ? null : new FakeStream
            { Accept = scenario == "accepted", MayHaveWritten = scenario == "uncertain" };
            await f.Controller.ToggleAsync();
            f.Host.Sessions.Single().Update("draft");
            await Until(() => f.Host.Streamed.Count > 0 || f.Host.Stream?.Updates.Count > 0);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            bool paste = scenario is "missing" or "unwritten";
            Check(f.Host.Insertions.Count == (paste ? 1 : 0), scenario + ": only a stream with no possible native edit gets a completion paste");
            Check(f.Host.Results.Count == (scenario == "uncertain" ? 1 : 0), scenario + ": only uncertain partial delivery needs the copy card");
            Check(f.Host.Sessions.Single().Disposals == 1 && f.Host.Microphones.Single().Disposals == 1,
                scenario + ": streaming resources are released once before completion");
            f.Controller.ShowLastResult();
            Check(f.Host.Results.Last().Text == "recognized", scenario + ": manual recovery retains the entire final text");
        }
        using (var f = new Fixture())
        {
            f.Host.LowerOtherAudio = true;
            f.Host.AudioStartupOverride = () => Task.FromException<IDisposable?>(new OutputVolumeException());
            var events = new List<DiagnosticEvent>();
            f.Host.DiagnosticSink = events.Add;
            f.Host.InputOverride = (text, active) => InsertTestAsync(new LifecyclePort("normal", () => { }), text, active);
            await f.Controller.ToggleAsync(); await f.Controller.StopAsync(); await f.Controller.Completion;
            var delivery = events.Single(e => e.Area == DiagnosticArea.Delivery && e.Code == DiagnosticCode.Completed);
            Check(delivery is { PasteDispatched: true, ResultPanel: false, AudioWarning: true } && f.Host.Results.Count == 0,
                "successful paste with an audio warning records the actual quiet result and leaves a notice");
            try
            {
                foreach (string language in new[] { "en", "zh-Hant", "zh-Hans" })
                {
                    L10n.SetLanguage(language);
                    Check(f.Host.NoticeText!() == L10n.Get("AudioDucking.Unavailable"), language + ": retained warning resolves in the current UI language");
                }
            }
            finally { L10n.SetLanguage("zh-Hans"); }
        }
        foreach (string stage in new[] { "inspect", "snapshot", "write", "restore-wait" })
        {
            bool active = true;
            var port = new LifecyclePort(stage, () => active = false);
            try { await InsertTestAsync(port, "transcript", () => active); }
            catch (OperationCanceledException) { }
            Check(port.Pastes == (stage == "restore-wait" ? 1 : 0), stage + ": invalidated delivery cannot send new paste keys");
            Check(port.Clipboard == "latest copy" && port.Disposals == (stage == "inspect" ? 0 : 1),
                stage + ": cancellation preserves the latest clipboard and releases the backup");
        }
        foreach (bool copyDuringRestore in new[] { false, true })
        {
            var port = new LifecyclePort(copyDuringRestore ? "new-copy" : "normal", () => { });
            var delivery = await InsertTestAsync(port, "transcript", () => true);
            Check(delivery.Sent && !delivery.ShowResult && port.Pasted == "transcript"
                && port.Clipboard == (copyDuringRestore ? "newer copy" : "latest copy"),
                "paste borrows the delivery-time clipboard and preserves copies made during restoration");
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            var gate = Gate<bool>();
            var port = new LifecyclePort("normal", () => { }) { InspectGate = gate };
            f.Host.InputOverride = (text, active) => InsertTestAsync(port, text, active);
            await f.Controller.ToggleAsync(); await f.Controller.StopAsync();
            await Until(() => port.Inspecting);
            await f.Controller.CancelAsync();
            gate.SetResult(true);
            await f.Controller.Completion;
            Check(f.Controller.IsIdle && port.Pastes == 0 && f.Host.Results.Count == 0,
                "cancel while a streaming completion paste inspects focus prevents native dispatch and stale UI");
        }
    }

    sealed class LifecyclePort(string stage, Action invalidate) : IInputDeliveryPort
    {
        internal string Clipboard = "latest copy", Pasted = "";
        long sequence = 5_000_000_000;
        internal int Pastes, Disposals;
        internal bool Inspecting;
        internal TaskCompletionSource<bool>? InspectGate;
        public bool ShortcutHeld() => false;
        public InputTarget? Target() => new(1, "fixture.editor", false);
        public async Task<InputFocus> InspectAsync(InputTarget target)
        {
            Inspecting = true;
            if (InspectGate is not null) await InspectGate.Task;
            if (stage == "inspect") invalidate();
            return new(true, false, AccessibilityStatus.Editable);
        }
        public bool SameTarget(InputTarget target) => true;
        public long ClipboardSequence => sequence;
        public IInputClipboardSnapshot Snapshot()
        {
            var original = new Backup(this, Clipboard);
            if (stage == "snapshot") invalidate();
            return original;
        }
        public ClipboardWrite Write(string text)
        {
            Clipboard = text; sequence++;
            if (stage == "write") invalidate();
            return new(true, sequence);
        }
        public InputDispatch Paste()
        {
            Pastes++; Pasted = Clipboard;
            if (stage == "restore-wait") invalidate();
            if (stage == "new-copy") { Clipboard = "newer copy"; sequence++; }
            return InputDispatch.Sent;
        }
        public Task Delay(int milliseconds) => Task.CompletedTask;
        sealed class Backup(LifecyclePort port, string text) : IInputClipboardSnapshot
        {
            public bool Complete => true;
            public bool Restore() { port.Clipboard = text; port.sequence++; return true; }
            public void Dispose() => port.Disposals++;
        }
    }
}
