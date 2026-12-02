namespace Verbic;

// Drives MacHotkeys without a tap: events go straight to HandleKey and key state comes from
// a fake table, so nothing here needs permission or touches the keyboard.
sealed class HotkeyChecks : ISelfTestSuite
{
    public string Name => "hotkeys";

    const ulong Shift = 0x20000, Control = 0x40000, Option = 0x80000, Command = 0x100000;
    const int LCtrl = 0x3B, RCtrl = 0x3E, LOpt = 0x3A, ROpt = 0x3D, LShift = 0x38, LCmd = 0x37, Space = 0x31, A = 0x00, Esc = 0x35, Fn = 0x3F, CapsLock = 0x39, PageUp = 0x74;

    sealed class ManualContext : SynchronizationContext
    {
        readonly Queue<(SendOrPostCallback, object?)> queue = new();
        public override void Post(SendOrPostCallback d, object? state) { lock (queue) queue.Enqueue((d, state)); }
        public void Pump()
        {
            while (true)
            {
                (SendOrPostCallback d, object? s) item;
                lock (queue) { if (queue.Count == 0) return; item = queue.Dequeue(); }
                item.d(item.s);
            }
        }
    }

    sealed class Rig : IDisposable
    {
        public readonly ManualContext Context = new();
        public readonly HashSet<int> Held = [];
        public readonly MacHotkeys Hotkeys;
        public int Toggles, Cancels;
        public readonly List<ShortcutActivation> Activations = [];
        public readonly List<string> Diagnostics = [];
        ulong flags;

        public Rig(string binding, bool allowInjected = false)
        {
            Hotkeys = new MacHotkeys(allowInjected, Context, listenOnly: false, native: false, keyCodeDown: code => { lock (Held) return Held.Contains(code); });
            Hotkeys.Activation += Activations.Add;
            Hotkeys.Activation += activation => { if (activation.Kind == ShortcutActivationKind.Confirmed) Toggles++; };
            Hotkeys.Cancel += () => Cancels++;
            Hotkeys.Diagnostic += Diagnostics.Add;
            Hotkeys.Set(binding);
        }

        static ulong ModifierFlag(int code) => code switch
        {
            LCtrl or RCtrl => Control, LOpt or ROpt => Option, LShift or 0x3C => Shift, LCmd or 0x36 => Command, _ => 0,
        };

        // Updates the fake key state first, as the system state is when a tap sees the event.
        public bool Key(int code, bool down, bool isRepeat = false, int injected = 0)
        {
            lock (Held) { if (down) Held.Add(code); else Held.Remove(code); }
            ulong flag = ModifierFlag(code);
            if (flag != 0)
            {
                bool sideHeld = Held.Any(h => ModifierFlag(h) == flag);
                flags = sideHeld ? flags | flag : flags & ~flag;
            }
            return Hotkeys.HandleKey(code, down, isRepeat, injected, flags);
        }

        public bool Tap(int code) { bool a = Key(code, true); bool b = Key(code, false); return a || b; }

        public void Pump() => Context.Pump();
        public void Dispose() => Hotkeys.Dispose();
    }

    public void Run(Report report)
    {
        report.Check(MacHotkeys.ModifierMask(Control | Option) == 3 && MacHotkeys.ModifierMask(Shift) == 4 && MacHotkeys.ModifierMask(Command) == 8,
            "CGEventFlags convert to ShortcutBinding modifier bits");
        report.Check(MacHotkeys.ModifierMask(0x10000 | 0x800000 | 0x200000 | 0x207F) == 0,
            "Caps Lock, Fn, keypad and device-only bits are not modifiers");
        var defaults = ShortcutBinding.Default.Keys.Select(vk => MacKeyMap.ToKeyCodes(vk).ToArray()).ToArray();
        report.Check(defaults[0].SequenceEqual([LCtrl, RCtrl]) && defaults[1].SequenceEqual([LOpt, ROpt]) && defaults[2].SequenceEqual([Space]),
            "the default binding polls both Control keys, both Option keys and Space");

        var parsed = new[] { "17+18+32", "CtrlAltSpace", "165", "163", "17+16+65", "112", "33" }.Select(ShortcutBinding.Parse).ToArray();
        report.Check(parsed.All(b => b.Keys.All(vk => MacKeyMap.ToKeyCodes(vk).All(code => ShortcutBinding.Generic(MacKeyMap.ToVirtualKey(code)) == ShortcutBinding.Generic(vk)))),
            "encoded bindings round-trip through Mac key codes");

        FnCapture(report);
        LifecycleDiagnostics(report);
        CommandGestures(report);
        EarlyCapture(report);
        Combination(report);
        Gesture(report);
        CancelAndSuspend(report);
        Capture(report);
        Injection(report);
        Repair(report);
        Native(report);
    }

    static void FnCapture(Report report)
    {
        foreach (int modifier in new[] { ROpt, LCtrl })
        foreach (bool fnFirst in new[] { true, false })
        foreach (bool fnReleasedFirst in new[] { true, false })
        using (var rig = new Rig("33"))
        {
            ShortcutBinding? result = null; string? error = null;
            rig.Hotkeys.BeginCapture(_ => { }, (b, e) => { result = b; error = e; });
            rig.Key(fnFirst ? Fn : modifier, true); rig.Key(fnFirst ? modifier : Fn, true);
            rig.Key(fnReleasedFirst ? Fn : modifier, false); rig.Key(fnReleasedFirst ? modifier : Fn, false); rig.Pump();
            report.Check(result?.Encoded == $"256+{MacKeyMap.ToVirtualKey(modifier)}" && error is null,
                "Fn modifier capture retains side regardless of press and release order");
        }
        using (var rig = new Rig("33"))
        {
            ShortcutBinding? result = null; string? error = null;
            rig.Hotkeys.BeginCapture(_ => { }, (b, e) => { result = b; error = e; });
            rig.Tap(Fn); rig.Pump();
            report.Check(result is null && error == L10n.Get("ShortcutBinding.FnAlone"), "Fn alone gives the system-action guidance");
            rig.Hotkeys.BeginCapture(_ => { }, (b, e) => { result = b; error = e; });
            rig.Key(Fn, true); rig.Tap(PageUp); rig.Key(Fn, false); rig.Pump();
            report.Check(result?.Encoded == "33" && error is null, "Fn plus PageUp capture ignores Fn");
            rig.Key(Fn, true); rig.Tap(PageUp); rig.Key(Fn, false); rig.Pump();
            report.Check(rig.Toggles == 1, "default PageUp still triggers with Fn held");
        }
        using (var rig = new Rig("165"))
        {
            rig.Key(Fn, true); rig.Tap(ROpt); rig.Key(Fn, false); rig.Pump();
            report.Check(rig.Toggles == 1, "binding without Fn ignores Fn even while physically held");
        }
        foreach (var pack in L10n.Languages)
        {
            L10n.SetLanguage(pack.Culture);
            report.Check(ShortcutBinding.FromKeys([ShortcutBinding.Fn, 0xA5]).Label == "Fn + " + L10n.Get("ShortcutBinding.RightOption"), "Fn Option label localizes " + pack.Culture);
        }
        L10n.SetLanguage("zh-Hans");
    }

    static ShortcutDiagnosticReason Reason(string reason) => reason switch
    {
        "binding-changed" => ShortcutDiagnosticReason.BindingChanged, "suspended" => ShortcutDiagnosticReason.Suspended,
        "shortcut-capture" => ShortcutDiagnosticReason.ShortcutCapture, "session-reset" => ShortcutDiagnosticReason.SessionReset,
        "tap-reset" => ShortcutDiagnosticReason.TapReset, "revision-changed" => ShortcutDiagnosticReason.RevisionChanged,
        _ => throw new InvalidOperationException(reason),
    };
    static void LifecycleDiagnostics(Report report)
    {
        using var rig = new Rig("165");
        var order = new List<string>();
        rig.Hotkeys.Activation += a => order.Add("event:" + a.Kind);
        rig.Hotkeys.Diagnostic += d => order.Add("log:" + ShortcutDiagnostics.Parse(d).Shortcut);
        rig.Key(ROpt, true); rig.Key(ROpt, true, isRepeat: true); rig.Key(ROpt, false); rig.Pump();
        report.Check(order.SequenceEqual(new[] { "event:Pressed", "log:CandidateStarted", "event:Confirmed", "log:CandidateConfirmed", "event:Released", "log:CandidateReleased" }),
            "candidate diagnostics follow delivery and repeats produce no extra lifecycle record");
        var delivered = rig.Diagnostics.Select(ShortcutDiagnostics.Parse).ToArray();
        report.Check(delivered.All(d => d.SourceAt is not null && d.Candidate > 0) && delivered[0].Candidate == delivered[1].Candidate,
            "candidate records retain source time and a common generated candidate id without key identities");
        rig.Diagnostics.Clear(); rig.Key(ROpt, true); rig.Key(A, true); rig.Key(A, false); rig.Key(ROpt, false); rig.Pump();
        var cancelled = rig.Diagnostics.Select(ShortcutDiagnostics.Parse).ToArray();
        report.Check(cancelled is [{ Shortcut: ShortcutDiagnosticKind.CandidateStarted }, { Shortcut: ShortcutDiagnosticKind.CandidateCancelled, ShortcutReason: ShortcutDiagnosticReason.OtherKey }]
            && cancelled[0].Candidate == cancelled[1].Candidate,
            "another key is diagnosed by correlated reason only, without its key code or text");
        rig.Diagnostics.Clear(); rig.Key(ROpt, true); rig.Pump(); rig.Held.Clear();
        Thread.Sleep(150); rig.Hotkeys.Maintain(); rig.Pump(); rig.Key(ROpt, false); rig.Pump();
        report.Check(rig.Diagnostics.Select(ShortcutDiagnostics.Parse).ToArray() is [{ Shortcut: ShortcutDiagnosticKind.CandidateStarted },
            { ShortcutReason: ShortcutDiagnosticReason.StateRepairTimer }, { Shortcut: ShortcutDiagnosticKind.StateRepaired, ShortcutSource: ShortcutDiagnosticSource.Timer }],
            "timer repair cancels a candidate and its later release does not confirm");
        rig.Diagnostics.Clear(); rig.Key(ROpt, true); rig.Pump(); rig.Held.Clear();
        rig.Key(A, true); rig.Key(A, false); rig.Key(ROpt, false); rig.Pump();
        report.Check(rig.Diagnostics.Select(ShortcutDiagnostics.Parse).ToArray() is [{ Shortcut: ShortcutDiagnosticKind.CandidateStarted },
            { ShortcutReason: ShortcutDiagnosticReason.StateRepairKeyEvent }, { Shortcut: ShortcutDiagnosticKind.StateRepaired, ShortcutSource: ShortcutDiagnosticSource.KeyEvent }],
            "event repair is distinguishable from timer repair and cancels the candidate");
        rig.Diagnostics.Clear(); rig.Key(A, true); rig.Held.Clear(); Thread.Sleep(150); rig.Hotkeys.Maintain(); rig.Pump();
        report.Check(rig.Diagnostics.Select(ShortcutDiagnostics.Parse).ToArray() is [{ Shortcut: ShortcutDiagnosticKind.StateRepaired, ShortcutSource: ShortcutDiagnosticSource.Timer }],
            "repair of an unrelated stale key does not claim a candidate was cancelled"); rig.Key(A, false);
        foreach (var reason in new[] { "binding-changed", "suspended", "shortcut-capture", "session-reset", "tap-reset" })
        {
            rig.Hotkeys.Set("165"); rig.Hotkeys.Resume(); rig.Diagnostics.Clear(); rig.Key(ROpt, true); rig.Pump();
            switch (reason)
            {
                case "binding-changed": rig.Hotkeys.Set("163"); break;
                case "suspended": rig.Hotkeys.Suspend(); break;
                case "shortcut-capture": rig.Hotkeys.BeginCapture(_ => { }, (_, _) => { }); break;
                case "session-reset": rig.Hotkeys.SessionReset("session-change"); break;
                case "tap-reset": typeof(MacHotkeys).GetMethod("StopTap", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(rig.Hotkeys, null); break;
            }
            rig.Pump(); var entries = rig.Diagnostics.Select(ShortcutDiagnostics.Parse).ToArray();
            report.Check(entries.Any(d => d.Shortcut == ShortcutDiagnosticKind.CandidateCancelled && d.ShortcutReason == Reason(reason) && entries.Any(started => started.Shortcut == ShortcutDiagnosticKind.CandidateStarted && started.Candidate == d.Candidate)),
                "candidate cancellation records lifecycle cause and candidate association " + reason);
            rig.Hotkeys.EndCapture(); rig.Key(ROpt, false);
        }
        foreach (var reason in new[] { "revision-changed", "suspended", "shortcut-capture" })
        {
            rig.Hotkeys.Set("165"); rig.Hotkeys.Resume(); rig.Diagnostics.Clear(); rig.Key(ROpt, true); rig.Key(ROpt, false);
            switch (reason)
            {
                case "revision-changed": rig.Hotkeys.Set("163"); break;
                case "suspended": rig.Hotkeys.Suspend(); break;
                case "shortcut-capture": rig.Hotkeys.BeginCapture(_ => { }, (_, _) => { }); break;
            }
            rig.Pump(); var entries = rig.Diagnostics.Select(ShortcutDiagnostics.Parse).ToArray();
            report.Check(entries.Length == 3 && entries.Take(2).All(d => d.Shortcut == ShortcutDiagnosticKind.CandidateCancelled && d.ShortcutReason == Reason(reason))
                && entries[0].ShortcutStage == ShortcutActivationKind.Pressed && entries[1].ShortcutStage == ShortcutActivationKind.Confirmed && entries[0].Candidate == entries[1].Candidate,
                "queued notifications name the existing dispatch rejection and candidate association " + reason);
            rig.Hotkeys.EndCapture();
        }
    }

    static void EarlyCapture(Report report)
    {
        using var rig = new Rig("165");
        rig.Key(ROpt, true); rig.Pump();
        rig.Key(ROpt, true, isRepeat: true); rig.Pump();
        report.Check(rig.Activations.Count == 1 && rig.Activations[0].Kind == ShortcutActivationKind.Pressed && rig.Toggles == 0,
            "modifier press starts one candidate before release, including repeat");
        rig.Key(ROpt, false); rig.Pump();
        report.Check(rig.Activations.Count == 3 && rig.Activations[2].Kind == ShortcutActivationKind.Released && rig.Activations[1].Kind == ShortcutActivationKind.Confirmed
            && rig.Activations[1].Id == rig.Activations[0].Id && rig.Activations[1].At >= rig.Activations[0].PressedAt,
            "modifier release confirms the same timed candidate");
        rig.Activations.Clear();
        rig.Key(ROpt, true); rig.Key(A, true); rig.Key(A, false); rig.Key(ROpt, false); rig.Pump();
        report.Check(rig.Activations.Select(a => a.Kind).SequenceEqual(new[] { ShortcutActivationKind.Pressed, ShortcutActivationKind.Cancelled }),
            "unrelated key cancels pre-capture without a later confirmation");
        rig.Activations.Clear();
        rig.Key(ROpt, true); rig.Pump(); rig.Hotkeys.Suspend(); rig.Pump();
        report.Check(rig.Activations.Last().Kind == ShortcutActivationKind.Cancelled,
            "suspension explicitly releases an already delivered candidate");
        rig.Key(ROpt, false); rig.Hotkeys.Resume(); rig.Activations.Clear();
        rig.Key(ROpt, true); rig.Pump(); rig.Held.Clear();
        Thread.Sleep(150); rig.Hotkeys.Maintain(); rig.Pump();
        report.Check(rig.Activations.Last().Kind == ShortcutActivationKind.Cancelled,
            "missing release repair cancels pre-capture instead of confirming it");
        rig.Key(ROpt, false); rig.Hotkeys.Set("33"); rig.Activations.Clear();
        rig.Key(PageUp, true); rig.Pump();
        report.Check(rig.Activations is [{ Kind: ShortcutActivationKind.Confirmed }],
            "single primary key confirms on down without waiting for up");
        rig.Key(PageUp, false);
    }

    static void Combination(Report report)
    {
        using var rig = new Rig("17+18+32");
        rig.Key(LCtrl, true); rig.Key(LOpt, true);
        bool swallowDown = rig.Key(Space, true);
        bool swallowRepeat = rig.Key(Space, true, isRepeat: true);
        bool swallowUp = rig.Key(Space, false);
        bool passModifiers = !rig.Key(LOpt, false) & !rig.Key(LCtrl, false);
        rig.Pump();
        report.Check(rig.Toggles == 1 && swallowDown && swallowRepeat && swallowUp && passModifiers,
            "Control+Option+Space toggles once and swallows Space with its repeat and release");

        rig.Key(RCtrl, true); rig.Key(ROpt, true); rig.Tap(Space); rig.Key(ROpt, false); rig.Key(RCtrl, false); rig.Pump();
        report.Check(rig.Toggles == 2, "right-side modifiers match the generic combination");

        rig.Key(LCtrl, true); rig.Key(LOpt, true); rig.Key(LShift, true);
        bool extra = rig.Key(Space, true); rig.Key(Space, false);
        rig.Key(LShift, false); rig.Key(LOpt, false); rig.Key(LCtrl, false);
        bool alone = rig.Tap(Space);
        rig.Key(LCtrl, true); bool partial = rig.Tap(Space); rig.Key(LCtrl, false);
        rig.Pump();
        report.Check(rig.Toggles == 2 && !extra && !alone && !partial, "extra, missing or absent modifiers neither toggle nor swallow Space");

        rig.Key(LCtrl, true); rig.Key(LOpt, true); rig.Key(Space, true);
        rig.Hotkeys.Set("161"); rig.Pump();
        report.Check(rig.Toggles == 2, "rebinding drops a queued toggle");
        rig.Key(Space, false); rig.Key(LOpt, false); rig.Key(LCtrl, false);

        rig.Hotkeys.Set("17+18+32");
        rig.Key(LCtrl, true); rig.Key(LOpt, true); rig.Tap(Space); rig.Key(LOpt, false); rig.Key(LCtrl, false);
        Thread.Sleep(1600); rig.Pump();
        report.Check(rig.Toggles == 2, "a stalled context cannot replay an expired toggle");
        report.Check(rig.Diagnostics.Select(ShortcutDiagnostics.Parse).Any(d => d.Shortcut == ShortcutDiagnosticKind.CandidateCancelled
            && d.ShortcutReason == ShortcutDiagnosticReason.DispatchExpired && d.ShortcutStage == ShortcutActivationKind.Confirmed && d.Candidate is not null),
            "expired confirmation is diagnosed rather than logged as a delivered confirmation");
    }

    static void Gesture(Report report)
    {
        using var rig = new Rig("165");
        bool swallowed = rig.Tap(ROpt); rig.Pump();
        report.Check(rig.Toggles == 1 && !swallowed, "a Right Option tap toggles without swallowing the key");
        rig.Tap(LOpt); rig.Key(ROpt, true); rig.Tap(A); rig.Key(ROpt, false); rig.Pump();
        report.Check(rig.Toggles == 1, "Left Option and Right Option+A do not toggle");
        rig.Tap(ROpt); rig.Pump();
        report.Check(rig.Toggles == 2, "a typed combination does not poison the next tap");
        rig.Key(Fn, true); bool fn = rig.Key(Fn, false); rig.Tap(ROpt); rig.Pump();
        report.Check(rig.Toggles == 3 && !fn, "Fn transitions are ignored and do not block the gesture");
        // The tap ignores Caps Lock and its key state reports the lock, so a locked Caps Lock reads as held.
        lock (rig.Held) rig.Held.Add(CapsLock);
        rig.Hotkeys.Set("165"); rig.Tap(ROpt); rig.Pump();
        report.Check(rig.Toggles == 4, "Caps Lock being on does not block the gesture");
        lock (rig.Held) rig.Held.Remove(CapsLock);
    }

    static void CancelAndSuspend(Report report)
    {
        using var rig = new Rig("17+18+32");
        bool before = rig.Tap(Esc);
        rig.Hotkeys.EnableCancel(true);
        bool down = rig.Key(Esc, true), repeat = rig.Key(Esc, true, isRepeat: true), up = rig.Key(Esc, false);
        rig.Key(LCmd, true); bool withCommand = rig.Tap(Esc); rig.Key(LCmd, false);
        rig.Pump();
        report.Check(!before && down && repeat && up && !withCommand && rig.Cancels == 1,
            "Escape cancels once and is swallowed only while enabled and without modifiers");
        rig.Hotkeys.EnableCancel(false);

        rig.Hotkeys.Suspend();
        rig.Key(LCtrl, true); rig.Key(LOpt, true); bool suspended = rig.Tap(Space); rig.Key(LOpt, false); rig.Key(LCtrl, false); rig.Pump();
        report.Check(rig.Toggles == 0 && !suspended, "a suspended combination passes through without toggling");
        report.Check(rig.Hotkeys.Resume(), "Resume succeeds");
        rig.Key(LCtrl, true); rig.Key(LOpt, true); rig.Key(Space, true);
        rig.Hotkeys.Suspend(); rig.Pump();
        rig.Key(Space, false); rig.Key(LOpt, false); rig.Key(LCtrl, false);
        report.Check(rig.Toggles == 0, "suspending drops a queued toggle");
        rig.Hotkeys.Resume();
        rig.Key(LCtrl, true); rig.Key(LOpt, true); rig.Tap(Space); rig.Key(LOpt, false); rig.Key(LCtrl, false); rig.Pump();
        report.Check(rig.Toggles == 1, "resumed combination toggles again");
        // As on Windows, Parse falls back to the platform default for invalid input: a lone Page Up on macOS.
        rig.Hotkeys.Set("65");
        rig.Tap(PageUp); rig.Pump();
        report.Check(rig.Toggles == 2, "an invalid binding such as a lone letter falls back to the platform default (Page Up)");
        rig.Key(LShift, true); rig.Tap(PageUp); rig.Key(LShift, false); rig.Pump();
        report.Check(rig.Toggles == 2, "Shift+Page Up does not match the lone Page Up default");
    }

    static void CommandGestures(Report report)
    {
        foreach (var (encoded, command) in new[] { ("91", LCmd), ("92", 0x36), ("160+92", 0x36) })
        {
            var binding = ShortcutBinding.Parse(encoded);
            report.Check(binding.Encoded == encoded && binding.Error is null && !binding.Label.Contains("Win"),
                $"{encoded}: Command persists and uses Mac labels");
            using var rig = new Rig(encoded);
            if (encoded.Contains('+')) rig.Key(LShift, true);
            rig.Key(command, true); rig.Pump();
            report.Check(rig.Activations.Select(a => a.Kind).SequenceEqual([ShortcutActivationKind.Pressed]),
                $"{encoded}: Command starts capture before release");
            rig.Key(command, true, isRepeat: true); rig.Key(command, false);
            if (encoded.Contains('+')) rig.Key(LShift, false);
            rig.Pump();
            report.Check(rig.Activations.Select(a => a.Kind).SequenceEqual([ShortcutActivationKind.Pressed, ShortcutActivationKind.Confirmed, ShortcutActivationKind.Released]),
                $"{encoded}: final release confirms once despite repeat");
            foreach (int other in new[] { 0x08, Space, 0x30 }) // C, Space, Tab: ordinary system/application shortcuts.
            {
                rig.Activations.Clear();
                if (encoded.Contains('+')) rig.Key(LShift, true);
                rig.Key(command, true); rig.Pump();
                bool swallowed = rig.Tap(other); rig.Key(command, false);
                if (encoded.Contains('+')) rig.Key(LShift, false);
                rig.Pump();
                report.Check(!swallowed && rig.Activations.Select(a => a.Kind).SequenceEqual([ShortcutActivationKind.Pressed, ShortcutActivationKind.Cancelled]),
                    $"{encoded}/{other}: ordinary Command combination cancels without confirmation or suppression");
            }
            rig.Hotkeys.Suspend();
            ShortcutBinding? captured = null; string? error = null;
            rig.Hotkeys.BeginCapture(_ => { }, (value, message) => { captured = value; error = message; });
            if (encoded.Contains('+')) rig.Key(LShift, true);
            rig.Tap(command);
            if (encoded.Contains('+')) rig.Key(LShift, false);
            rig.Pump();
            report.Check(captured?.Encoded == encoded && error is null,
                $"{encoded}: settings capture accepts and retains the Command side");
        }
        using var sided = new Rig("92");
        sided.Tap(LCmd); sided.Pump();
        report.Check(sided.Activations.Count == 0, "left Command does not trigger a right Command binding");
    }

    static void Capture(Report report)
    {
        using var rig = new Rig("17+18+32");
        rig.Hotkeys.Suspend();
        var previews = new List<string>();
        ShortcutBinding? chosen = null; string? error = null; int completions = 0;
        void Begin() => rig.Hotkeys.BeginCapture(previews.Add, (binding, message) => { chosen = binding; error = message; completions++; });

        Begin();
        // A context that keeps up shows every preview; ending capture drops unrun ones.
        bool all = true;
        foreach (var (code, down) in new[] { (LCtrl, true), (LOpt, true), (Space, true), (Space, false), (LOpt, false), (LCtrl, false) })
        {
            all &= rig.Key(code, down); rig.Pump();
        }
        report.Check(all && chosen?.Encoded == "17+18+32" && completions == 1 && !rig.Hotkeys.IsCapturing,
            "capture records Control+Option+Space as the default encoding and swallows every key");
        report.Check(previews.SequenceEqual([L10n.Get("ShortcutBinding.LeftControl"), L10n.Get("ShortcutBinding.LeftControl") + " + " + L10n.Get("ShortcutBinding.LeftOption"), "Control + Option + Space"]), "capture previews follow the held keys", string.Join(" | ", previews));

        Begin(); rig.Key(ROpt, true); rig.Pump(); rig.Key(ROpt, false); rig.Pump();
        report.Check(chosen?.Encoded == "165" && completions == 2, "capture keeps the side of a single modifier");

        Begin(); bool escape = rig.Key(Esc, true); bool escapeUp = rig.Key(Esc, false); rig.Pump();
        report.Check(chosen is null && error == L10n.Get("Hotkeys.CaptureCancelled") && completions == 3 && escape && escapeUp, "Escape cancels capture");

        Begin(); rig.Key(A, true); rig.Pump(); rig.Key(A, false); rig.Pump();
        report.Check(chosen is null && error is not null && completions == 4, "an invalid single key completes with its error");

        Begin(); rig.Key(LCtrl, true); rig.Hotkeys.EndCapture(); rig.Pump();
        report.Check(completions == 4 && previews.Count == 5, "ending capture discards queued previews and completion", previews.Count.ToString());
        report.Check(rig.Key(LCtrl, false), "a key held across EndCapture stays swallowed until released");
        rig.Pump();
        report.Check(rig.Toggles == 0, "capture never toggles");
    }

    static void Injection(Report report)
    {
        using (var rig = new Rig("165"))
        {
            rig.Key(ROpt, true, injected: MacHotkeys.InjectedOwnProcess); rig.Key(ROpt, false, injected: MacHotkeys.InjectedOwnProcess);
            rig.Key(ROpt, true, injected: MacHotkeys.InjectedSynthetic); rig.Key(ROpt, false, injected: MacHotkeys.InjectedSynthetic);
            rig.Pump();
            report.Check(rig.Toggles == 0 && rig.Hotkeys.IgnoredInjectedCount == 4, "injected events are ignored by default");
        }
        using (var rig = new Rig("165", allowInjected: true))
        {
            rig.Key(ROpt, true, injected: MacHotkeys.InjectedOwnProcess); rig.Key(ROpt, false, injected: MacHotkeys.InjectedOwnProcess);
            rig.Key(ROpt, true, injected: MacHotkeys.InjectedTagged | MacHotkeys.InjectedOwnProcess);
            rig.Key(ROpt, false, injected: MacHotkeys.InjectedTagged | MacHotkeys.InjectedOwnProcess);
            rig.Pump();
            report.Check(rig.Toggles == 1 && rig.Hotkeys.IgnoredInjectedCount == 2, "allowInjected accepts untagged injection but never Verbic's own tagged events");
        }
    }

    static void Repair(Report report)
    {
        using var rig = new Rig("163");
        rig.Key(RCtrl, true);
        lock (rig.Held) rig.Held.Clear(); // The release was lost.
        rig.Hotkeys.Maintain();
        report.Check(rig.Hotkeys.RepairedStateCount == 0, "polling waits for queued events before repairing");
        Thread.Sleep(150);
        rig.Hotkeys.Maintain(); rig.Pump();
        report.Check(rig.Hotkeys.RepairedStateCount == 1 && rig.Diagnostics.Any(d => d.StartsWith("key-state-repaired source=timer ")), "a lost release is repaired from polled key state");
        rig.Hotkeys.HandleKey(RCtrl, false, false, 0, 0); rig.Pump();
        report.Check(rig.Toggles == 0, "a repaired state never completes a tap");
        rig.Tap(RCtrl); rig.Pump();
        report.Check(rig.Toggles == 1, "the next tap works after repair");

        rig.Key(RCtrl, true); Thread.Sleep(150);
        for (int i = 0; i < 20; i++) rig.Hotkeys.Maintain();
        rig.Key(RCtrl, false); rig.Pump();
        report.Check(rig.Toggles == 2 && rig.Hotkeys.RepairedStateCount == 1, "a long physical hold survives maintenance");

        var previews = new List<string>(); string? error = null;
        rig.Hotkeys.BeginCapture(previews.Add, (_, message) => error = message);
        rig.Key(A, true);
        lock (rig.Held) rig.Held.Clear();
        Thread.Sleep(150); rig.Hotkeys.Maintain(); rig.Pump();
        report.Check(error == L10n.Get("Hotkeys.KeysReset") && !rig.Hotkeys.IsCapturing, "capture ends when held keys are lost");
        bool released = rig.Hotkeys.HandleKey(A, false, false, 0, 0);
        report.Check(!released, "polling clears swallowed keys that are no longer held");

        rig.Hotkeys.BeginCapture(previews.Add, (_, message) => error = message);
        rig.Key(LCtrl, true);
        rig.Hotkeys.SessionReset("session-change"); rig.Pump();
        report.Check(error == L10n.Get("Hotkeys.SessionChanged") && rig.Diagnostics.Contains("session-change") && !rig.Hotkeys.IsCapturing,
            "a session change ends capture and reports its reason");
        report.Check(rig.Key(LCtrl, false), "a session reset retains swallowing for keys still physically held");
    }

    static void Native(Report report)
    {
        report.Check(MacHotkeys.StartWithoutCallback() == -1, "starting without a callback is rejected before any permission check");
        report.Check(MacHotkeys.StopUnknown() == -1, "stopping an unknown handle is rejected");
        report.Check(MacHotkeys.verbic_keyboard_is_down(-1) == 0 && MacHotkeys.verbic_keyboard_is_down(0x80) == 0, "key state rejects codes outside the keyboard range");
        report.Check(MacHotkeys.verbic_keyboard_secure_input() is 0 or 1, "Secure Event Input state is readable");
    }
}
