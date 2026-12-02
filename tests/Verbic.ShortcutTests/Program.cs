using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Verbic;

internal static partial class Program
{
    static int checks;
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        checks++; Console.WriteLine("PASS " + name);
    }
    static bool Tap(ModifierGesture gesture, int key = 0xA3)
    {
        gesture.Feed(key, true); return gesture.Feed(key, false);
    }
    static ModifierGesture RightCtrl() => new(new([0xA3]));
    [STAThread]
    static int Main()
    {
        try
        {
            Gestures(); NativeLifecycle(); CustomContext(); HoldChecks();
            Console.WriteLine($"{checks} checks passed. No windows, SendInput, clipboard or microphone operations.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    static void Gestures()
    {
        Check(new ShortcutBinding([ShortcutBinding.Fn, 0xA5]).Error is not null, "Windows rejects mac Fn bindings");
        foreach (int[] keys in new[] { new[] { 0x5B }, new[] { 0x5C }, new[] { 0xA0, 0x5C } })
            Check(new ShortcutBinding(keys).Error == L10n.Get("ShortcutBinding.WindowsKeyReserved"),
                "Windows still rejects Win-only modifier gestures with the existing message");
        foreach (int key in new[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5 })
        {
            var gesture = new ModifierGesture(new([key]));
            Check(!gesture.Feed(key, true) && !gesture.Feed(key, true) && gesture.Feed(key, false)
                && !gesture.Feed(key, false), $"modifier {key}: release once, no repeat");
        }
        var ctrl = RightCtrl();
        Check(!Tap(ctrl, 0xA2) && Tap(ctrl), "left/right distinction");
        ctrl.Feed(0xA3, true); ctrl.Feed(0x43, true); ctrl.Feed(0x43, false);
        Check(!ctrl.Feed(0xA3, false) && Tap(ctrl), "Ctrl+C does not transcribe or poison next tap");
        var alt = new ModifierGesture(new([0xA5]));
        alt.Feed(0xA5, true); alt.Feed(0x09, true); alt.Feed(0x09, false);
        Check(!alt.MaskAltRelease(0xA5) && !alt.Feed(0xA5, false), "Alt+Tab remains an ordinary combination");
        var chord = new ModifierGesture(new([0xA3, 0xA5]));
        chord.Feed(0xA3, true); chord.Feed(0xA5, true);
        Check(!chord.Feed(0xA3, false) && chord.Feed(0xA5, false), "modifier chord fires at final release");

        ctrl = RightCtrl(); ctrl.Feed(0xA0, true);
        Check(!Tap(ctrl), "reproduces original lost Shift-up failure");
        Check(ctrl.Reconcile(_ => false) && Tap(ctrl), "lost unrelated release repairs without rebinding");
        ctrl.Feed(0xA3, true);
        Check(ctrl.Reconcile(_ => false) && Tap(ctrl), "lost target release repairs before next tap");
        ctrl.Feed(0xA3, true);
        Check(ctrl.Reconcile(_ => false) && !ctrl.Feed(0xA3, false), "poll repair never synthesizes a tap");

        ctrl = RightCtrl(); ctrl.Feed(0xA3, true); ctrl.Feed(0x43, true);
        Check(ctrl.Reconcile(key => key == 0xA3) && !ctrl.Feed(0xA3, false), "repair cancels partial Ctrl+C gesture");
        Check(Tap(ctrl), "fresh tap works after partial gesture cancellation");
        ctrl.Feed(0xA3, true);
        Check(!ctrl.Reconcile(_ => false, 0xA3) && ctrl.Feed(0xA3, false), "current key-up excluded from asynchronous reconciliation");
        ctrl.Feed(0xA3, true);
        for (int i = 0; i < 100; i++) ctrl.Reconcile(key => key == 0xA3);
        Check(ctrl.Feed(0xA3, false), "long physical hold survives maintenance");

        ctrl.Reset([0xA0]);
        Check(!Tap(ctrl) && !ctrl.Feed(0xA0, false) && Tap(ctrl), "resume with unrelated key held requires a fresh gesture");
        ctrl.Reset([0xA3]);
        Check(!ctrl.Feed(0xA3, false) && Tap(ctrl), "resume with target held never triggers on release");
        ctrl.Feed(0xA3, true); ctrl.Reset([]);
        Check(!ctrl.Feed(0xA3, false) && Tap(ctrl), "session reset cancels old gesture");
        Check(!ctrl.Feed(0xA3, false), "unmatched key-up cannot trigger");
        var generic = new ModifierGesture(new([0x11]));
        Check(Tap(generic, 0xA2) && Tap(generic, 0xA3), "generic Ctrl accepts either side");
        Check(ShortcutBinding.Parse("CtrlAltSpace").Encoded == "17+18+32"
            && ShortcutBinding.FromKeys([0xA3, 0xA5, 0x20]).Encoded == "17+18+32", "existing combinations remain normalized");
        // The shared core names keys without WPF; labels must stay identical to the former
        // KeyInterop-based names for every virtual-key code a hook can report.
        static string Legacy(int key) => key switch
        {
            0x11 => "Ctrl", 0x12 => "Alt", 0x10 => "Shift", 0x5B or 0x5C => "Win", 0x20 => "Space",
            0xA2 => "Left Ctrl", 0xA3 => "Right Ctrl", 0xA4 => "Left Alt", 0xA5 => "Right Alt", 0xA0 => "Left Shift", 0xA1 => "Right Shift",
            _ => System.Windows.Input.KeyInterop.KeyFromVirtualKey(key).ToString(),
        };
        var renamed = Enumerable.Range(-1, 0x202).Where(key => new ShortcutBinding([key]).Label != Legacy(key)).ToArray();
        Check(renamed.Length == 0, "key labels match WPF names: " + string.Join(",", renamed.Select(k => k.ToString("X2"))));
    }

    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static T Read<T>(Hotkeys hotkeys, string field) => (T)typeof(Hotkeys).GetField(field, Private)!.GetValue(hotkeys)!;
    static void Write(Hotkeys hotkeys, string field, object value) => typeof(Hotkeys).GetField(field, Private)!.SetValue(hotkeys, value);
    static void Call(Hotkeys hotkeys, string method, params object[] args) => typeof(Hotkeys).GetMethod(method, Private)!.Invoke(hotkeys, args);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
    static void NativeLifecycle()
    {
        int uiThread = Environment.CurrentManagedThreadId, toggles = 0, callbackThread = 0;
        using var hotkeys = new Hotkeys();
        Dispatcher worker = Read<Dispatcher>(hotkeys, "hookDispatcher");
        Check(hotkeys.HookThreadId != uiThread && worker.Invoke(() => hotkeys.InstallCount) == 1,
            "native hook installs on independent message thread");
        hotkeys.Activation += activation => { if (activation.Kind == ShortcutActivationKind.Confirmed) { toggles++; callbackThread = Environment.CurrentManagedThreadId; } };
        worker.Invoke(() => Call(hotkeys, "StartGesture", true));
        Check(toggles == 0, "hook notification does not synchronously enter UI");
        Pump();
        Check(toggles == 1 && callbackThread == uiThread, "notification returns to owning UI dispatcher");
        worker.Invoke(() => Call(hotkeys, "StartGesture", true)); hotkeys.Suspend(); Pump();
        Check(toggles == 1, "suspending drops queued toggle");
        Check(hotkeys.Set("163") && hotkeys.Resume(), "modifier binding survives suspend/settings/resume");
        worker.Invoke(() => Call(hotkeys, "StartGesture", true)); hotkeys.Set("161"); Pump();
        Check(toggles == 1, "rebinding drops old queued toggle");
        hotkeys.Suspend(); // Native lifecycle tests should not react to the user's keys.
        worker.Invoke(() =>
        {
            Write(hotkeys, "cancelEnabled", true);
            Call(hotkeys, "ObserveInput", true);
            Check(hotkeys.ObservingInput, "recording can monitor clicks without changing desktop focus");
            int version = hotkeys.InputRevision;
            hotkeys.ObserveKeyboardInput(0x41, true, true, false);
            hotkeys.ObserveKeyboardInput(0xA3, true, false, false);
            hotkeys.ObserveKeyboardInput(0x20, true, false, true);
            hotkeys.ObserveClick(true);
            Check(hotkeys.InputRevision == version, "synthetic text, shortcut keys and own overlay controls preserve the input target");
            hotkeys.ObserveKeyboardInput(0x41, true, false, false);
            Check(hotkeys.InputRevision == ++version, "manual typing invalidates compatibility input");
            hotkeys.ObserveKeyboardInput(0x25, true, false, false);
            Check(hotkeys.InputRevision == ++version, "caret navigation invalidates compatibility input");
            hotkeys.ObserveClick(false);
            Check(hotkeys.InputRevision == ++version, "clicking another chat invalidates compatibility input");
            Call(hotkeys, "ObserveInput", false); Write(hotkeys, "cancelEnabled", false);
            Check(!hotkeys.ObservingInput && Read<IntPtr>(hotkeys, "mouseHook") == IntPtr.Zero, "idle state releases the mouse observer");
        });

        int before = worker.Invoke(() =>
        {
            Check(UnhookWindowsHookEx(Read<IntPtr>(hotkeys, "keyboardHook")), "fault injection removes only the test process hook");
            // Retain the now-stale nonzero handle, as after Windows silently removes it.
            Write(hotkeys, "lastEventAt", Environment.TickCount64 - 6000);
            Write(hotkeys, "lastInstallAt", Environment.TickCount64 - 6000);
            return hotkeys.InstallCount;
        });
        long deadline = Environment.TickCount64 + 10000;
        while (worker.Invoke(() => hotkeys.InstallCount) == before && Environment.TickCount64 < deadline)
            Thread.Sleep(100); // Deliberately do not pump the UI dispatcher.
        Check(worker.Invoke(() => hotkeys.InstallCount > before), "timer renews silently removed hook while UI is blocked");
        worker.Invoke(() =>
        {
            Check(UnhookWindowsHookEx(Read<IntPtr>(hotkeys, "keyboardHook")), "renewed hook is accepted by Windows as installed");
            Write(hotkeys, "keyboardHook", IntPtr.Zero);
        });
        Call(hotkeys, "QueueSessionReset", "diagnostic-resume", false);
        worker.Invoke(() => { }, DispatcherPriority.Background);
        Check(worker.Invoke(() => Read<IntPtr>(hotkeys, "keyboardHook") != IntPtr.Zero
            && Read<bool>(hotkeys, "suspended") && Read<ModifierGesture?>(hotkeys, "gesture") is null),
            "session reset reinstalls listener while preserving settings suspension");
        int previews = 0;
        worker.Invoke(() => Call(hotkeys, "PostCapture", (Action)(() => previews++)));
        hotkeys.EndCapture(); Pump();
        Check(previews == 0, "ending capture discards queued preview");
        hotkeys.Resume();
        worker.Invoke(() => Call(hotkeys, "StartGesture", true));
        Thread.Sleep(1600); Pump();
        Check(toggles == 1, "UI stall cannot replay an expired recording command");
        var nativeThread = Read<Thread>(hotkeys, "thread");
        hotkeys.Dispose(); hotkeys.Dispose(); Pump();
        Check(!nativeThread.IsAlive && worker.HasShutdownFinished, "dispose joins message thread and is idempotent");

        // Deliver WM_HOTKEY only to our own hidden window. This is not SendInput and
        // does not send keys to the desktop or reserve a user's global combination.
        using var messages = new Hotkeys();
        var messageWorker = Read<Dispatcher>(messages, "hookDispatcher");
        IntPtr window = messageWorker.Invoke(() => Read<HwndSource>(messages, "source").Handle);
        int toggleMessages = 0, cancelMessages = 0;
        messages.Activation += activation => { if (activation.Kind == ShortcutActivationKind.Confirmed) toggleMessages++; };
        messages.Cancel += () => cancelMessages++;
        SendMessage(window, 0x0312, new IntPtr(1), IntPtr.Zero); Pump();
        Check(toggleMessages == 0, "WM_HOTKEY reservation does not duplicate hook activation");
        messages.Suspend();
        SendMessage(window, 0x0312, new IntPtr(1), IntPtr.Zero); Pump();
        Check(toggleMessages == 0, "suspended WM_HOTKEY does not trigger");
        messageWorker.Invoke(() => Write(messages, "cancelEnabled", true));
        SendMessage(window, 0x0312, new IntPtr(2), IntPtr.Zero); Pump();
        Check(cancelMessages == 1, "cancel message returns to UI without global Esc registration");
    }

    // Holds posted callbacks until the test runs them, so a check can tell which path delivered a notification.
    sealed class QueuedContext : SynchronizationContext
    {
        readonly Queue<(SendOrPostCallback Callback, object? State)> queue = new();
        public int PostThread { get; private set; }
        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (queue) { queue.Enqueue((callback, state)); PostThread = Environment.CurrentManagedThreadId; }
        }
        public int Run()
        {
            for (int count = 0; ; count++)
            {
                (SendOrPostCallback Callback, object? State) next;
                lock (queue) { if (!queue.TryDequeue(out next)) return count; }
                next.Callback(next.State);
            }
        }
    }
    static void CustomContext()
    {
        // A non-WPF UI passes its SynchronizationContext. Notifications go only there, never to a WPF
        // dispatcher. WM_HOTKEY is again delivered only to our own hidden window.
        int uiThread = Environment.CurrentManagedThreadId, toggles = 0, cancels = 0, toggleThread = 0;
        var diagnostics = new List<string>();
        var context = new QueuedContext();
        // This thread already owns a WPF dispatcher, so construct on a fresh thread that never had one,
        // like an Avalonia UI thread, and look for a dispatcher there afterwards.
        Hotkeys? created = null; Exception? failure = null;
        bool freshBefore = false, dispatcherAfter = true;
        var owner = new Thread(() =>
        {
            try
            {
                freshBefore = Dispatcher.FromThread(Thread.CurrentThread) is null;
                created = new Hotkeys(context: context);
                dispatcherAfter = Dispatcher.FromThread(Thread.CurrentThread) is not null;
            }
            catch (Exception error) { failure = error; }
        }) { Name = "Verbic.ShortcutTests.ContextOwner" };
        owner.Start(); owner.Join();
        if (failure is not null) throw new Exception("constructing with a supplied context failed", failure);
        using var hotkeys = created!;
        Check(freshBefore && !dispatcherAfter && Dispatcher.FromThread(owner) is null,
            "constructing with a supplied context creates no WPF dispatcher on the constructing thread");
        var worker = Read<Dispatcher>(hotkeys, "hookDispatcher");
        IntPtr window = worker.Invoke(() => Read<HwndSource>(hotkeys, "source").Handle);
        hotkeys.Activation += activation => { if (activation.Kind == ShortcutActivationKind.Confirmed) { toggles++; toggleThread = Environment.CurrentManagedThreadId; } };
        hotkeys.Cancel += () => cancels++;
        hotkeys.Diagnostic += diagnostics.Add;
        worker.Invoke(() => Call(hotkeys, "StartGesture", true)); Pump();
        Check(toggles == 0 && context.PostThread == hotkeys.HookThreadId, "toggle is posted from the hook thread to the supplied context, not the WPF dispatcher");
        Check(context.Run() == 1 && toggles == 1 && toggleThread == uiThread, "toggle runs when and where the context runs it");
        worker.Invoke(() => Write(hotkeys, "cancelEnabled", true));
        SendMessage(window, 0x0312, new IntPtr(2), IntPtr.Zero); Pump();
        Check(cancels == 0 && context.Run() == 1 && cancels == 1, "cancel is delivered through the supplied context");
        Check(ShortcutDiagnostics.Parse(diagnostics.Single()) is { Shortcut: ShortcutDiagnosticKind.CandidateConfirmed, SourceAt: not null, Candidate: not null }, "system hotkey confirmation has a lifecycle record without key data");
        worker.Invoke(() => Call(hotkeys, "EndGesture"));
        diagnostics.Clear();
        worker.Invoke(() => Call(hotkeys, "Report", "context-probe")); Pump();
        Check(diagnostics.Count == 0 && context.Run() == 1 && diagnostics is ["context-probe"], "diagnostic is delivered through the supplied context");
        diagnostics.Clear();
        var activations = new List<ShortcutActivation>();
        hotkeys.Activation += activations.Add;
        worker.Invoke(() =>
        {
            Write(hotkeys, "gesture", RightCtrl());
            Call(hotkeys, "FeedGesture", 0xA3, true);
            Call(hotkeys, "FeedGesture", 0xA3, true);
        });
        context.Run();
        Check(activations is [{ Kind: ShortcutActivationKind.Pressed }], "modifier down posts one candidate despite repeat");
        worker.Invoke(() => Call(hotkeys, "FeedGesture", 0xA3, false)); context.Run();
        Check(activations.Count == 3 && activations[2].Kind == ShortcutActivationKind.Released && activations[1].Kind == ShortcutActivationKind.Confirmed
            && activations[1].Id == activations[0].Id, "modifier release confirms the original candidate");
        activations.Clear();
        worker.Invoke(() =>
        {
            Call(hotkeys, "FeedGesture", 0xA3, true);
            Call(hotkeys, "FeedGesture", 0x43, true);
            Call(hotkeys, "FeedGesture", 0x43, false);
            Call(hotkeys, "FeedGesture", 0xA3, false);
        }); context.Run();
        Check(activations.Select(a => a.Kind).SequenceEqual(new[] { ShortcutActivationKind.Pressed, ShortcutActivationKind.Cancelled }),
            "typing a combination cancels the candidate without confirming");
        activations.Clear();
        worker.Invoke(() => Call(hotkeys, "FeedGesture", 0xA3, true)); context.Run();
        hotkeys.Suspend(); context.Run();
        Check(activations.Last().Kind == ShortcutActivationKind.Cancelled, "suspension cancels a delivered candidate across revision changes");
        var categories = diagnostics.Select(ShortcutDiagnostics.Parse).Where(d => d.Shortcut != ShortcutDiagnosticKind.CandidateReleased).ToArray();
        Check(categories.Select(d => d.Shortcut!.Value).SequenceEqual(new[] { ShortcutDiagnosticKind.CandidateStarted, ShortcutDiagnosticKind.CandidateConfirmed,
            ShortcutDiagnosticKind.CandidateStarted, ShortcutDiagnosticKind.CandidateCancelled, ShortcutDiagnosticKind.CandidateStarted, ShortcutDiagnosticKind.CandidateCancelled })
            && categories[3].ShortcutReason == ShortcutDiagnosticReason.OtherKey && categories[5].ShortcutReason == ShortcutDiagnosticReason.Suspended
            && categories[0].Candidate == categories[1].Candidate && categories[2].Candidate == categories[3].Candidate && categories[4].Candidate == categories[5].Candidate
            && categories.All(d => d.SourceAt is not null),
            "Windows structured lifecycle records correlate candidates and distinguish confirmation, unrelated key and suspension without key values");
        hotkeys.Resume(); diagnostics.Clear();
        long expired = System.Diagnostics.Stopwatch.GetTimestamp() - 2 * System.Diagnostics.Stopwatch.Frequency;
        worker.Invoke(() => Call(hotkeys, "PostActivation", new ShortcutActivation(100, ShortcutActivationKind.Confirmed, expired, expired)));
        context.Run();
        Check(ShortcutDiagnostics.Parse(diagnostics.Single()) is { Shortcut: ShortcutDiagnosticKind.CandidateCancelled, ShortcutReason: ShortcutDiagnosticReason.DispatchExpired,
            ShortcutStage: ShortcutActivationKind.Confirmed, Candidate: 100, SourceAt: not null },
            "expired Windows confirmation records the existing rejection reason");
        diagnostics.Clear();
        worker.Invoke(() => Call(hotkeys, "Report", "after-dispose"));
        hotkeys.Dispose();
        Check(context.Run() == 1 && diagnostics.Count == 0, "notification queued in the context is dropped after dispose");
    }
}
