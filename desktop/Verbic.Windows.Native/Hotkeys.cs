using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Verbic;

public sealed class Hotkeys : IDisposable
{
    // All native registrations and key state belong to this dedicated message loop.
    // Only notifications cross back to the UI; the hook never waits for UI work.
    // The UI is the supplied synchronization context, or else the constructing thread's WPF dispatcher.
    readonly SynchronizationContext? uiContext;
    readonly Dispatcher? uiDispatcher;
    readonly Thread thread;
    Dispatcher hookDispatcher = null!;
    HwndSource source = null!;
    DispatcherTimer maintenance = null!;
    readonly KeyboardProc keyboardProc;
    readonly MouseProc mouseProc;
    IntPtr keyboardHook;
    IntPtr mouseHook;
    int inputRevision;
    internal int InputRevision => Volatile.Read(ref inputRevision);
    internal bool ObservingInput => Volatile.Read(ref cancelEnabled) && Volatile.Read(ref mouseHook) != IntPtr.Zero;
    long lastEventAt, lastInstallAt;
    int revision;
    internal int InstallCount { get; private set; }
    internal int RepairedStateCount { get; private set; }
    internal int HookThreadId => thread.ManagedThreadId;
    internal event Action<string>? Diagnostic;
    readonly bool allowInjected;
    ShortcutBinding binding = ShortcutBinding.Default;
    ModifierGesture? gesture;
    volatile bool suspended, disposed, capturing;
    bool cancelEnabled, registered;
    static readonly int[] ModifierKeys = [0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C];
    readonly HashSet<int> captureHeld = [], captureKeys = [], swallowed = [];
    Action<string>? capturePreview;
    Action<ShortcutBinding?, string?>? captureCompleted;
    public event Action<ShortcutActivation>? Activation;
    long nextActivation, candidateId, candidatePressedAt;
    bool candidateHeld, primaryHeld;
    long firstReleaseAt;
    System.Threading.ITimer? holdTimer;
    readonly TimeProvider clock;
    readonly Func<int, bool> keyDown;

    void EndGesture()
    {
        holdTimer?.Dispose(); holdTimer = null;
        candidateId = 0; candidateHeld = primaryHeld = false; firstReleaseAt = 0;
    }

    void CancelCandidate(string reason)
    {
        if (candidateId == 0) return;
        var cancelled = new ShortcutActivation(candidateId, ShortcutActivationKind.Cancelled, candidatePressedAt, clock.GetTimestamp(), candidateHeld);
        EndGesture();
        // Terminal notifications survive dispatch gates: they may own an open microphone.
        var occurredAt = DateTimeOffset.Now;
        Post(() =>
        {
            Activation?.Invoke(cancelled);
            Diagnostic?.Invoke($"candidate-cancelled candidate={cancelled.Id} reason={reason} held={cancelled.Held} elapsed-ms={(long)clock.GetElapsedTime(cancelled.PressedAt, cancelled.At).TotalMilliseconds} event-at={occurredAt:O}");
        });
    }

    void StartGesture(bool primary)
    {
        candidateId = ++nextActivation;
        candidatePressedAt = clock.GetTimestamp();
        candidateHeld = false; primaryHeld = primary; firstReleaseAt = 0;
        PostActivation(new(candidateId, primary ? ShortcutActivationKind.Confirmed : ShortcutActivationKind.Pressed,
            candidatePressedAt, candidatePressedAt));
        long id = candidateId;
        holdTimer?.Dispose();
        holdTimer = clock.CreateTimer(_ => HoldDue(id), null, ShortcutActivation.HoldThreshold, Timeout.InfiniteTimeSpan);
    }

    void HoldDue(long id)
    {
        if (disposed) return;
        hookDispatcher.BeginInvoke(() =>
        {
            if (disposed || candidateId != id) return;
            if (gesture?.Reconcile(IsDown) == true) RepairCandidate("state-repair-timer");
            else CheckHold();
        });
    }

    void CheckHold()
    {
        if (candidateId == 0 || candidateHeld || firstReleaseAt != 0
            || clock.GetElapsedTime(candidatePressedAt) < ShortcutActivation.HoldThreshold) return;
        candidateHeld = true;
        holdTimer?.Dispose(); holdTimer = null;
        PostActivation(new(candidateId, primaryHeld ? ShortcutActivationKind.Held : ShortcutActivationKind.Confirmed,
            candidatePressedAt, clock.GetTimestamp(), Held: true));
    }

    void ReleaseCandidate(bool repaired = false)
    {
        if (candidateId == 0) return;
        var released = new ShortcutActivation(candidateId, ShortcutActivationKind.Released, candidatePressedAt,
            firstReleaseAt != 0 ? firstReleaseAt : clock.GetTimestamp(), candidateHeld);
        EndGesture();
        var occurredAt = DateTimeOffset.Now;
        Post(() =>
        {
            Activation?.Invoke(released);
            Diagnostic?.Invoke($"candidate-released candidate={released.Id} reason={(repaired ? "state-repair" : "physical-release")} held={released.Held} elapsed-ms={(long)clock.GetElapsedTime(released.PressedAt, released.At).TotalMilliseconds} event-at={occurredAt:O}");
        });
    }

    void RepairCandidate(string reason)
    {
        if (candidateHeld) ReleaseCandidate(repaired: true);
        else CancelCandidate(reason);
    }

    void FeedGesture(int key, bool down)
    {
        CheckHold();
        bool before = gesture!.IsCandidate;
        bool holding = gesture.IsHolding;
        bool confirmed = gesture.Feed(key, down);
        if (!before && gesture.IsCandidate) StartGesture(primary: false);
        if (holding && !down && binding.Accepts(key) && candidateId != 0)
        {
            firstReleaseAt = clock.GetTimestamp();
            holdTimer?.Dispose(); holdTimer = null;
            if (candidateHeld) ReleaseCandidate();
        }
        if (confirmed && candidateId != 0)
        {
            PostActivation(new(candidateId, ShortcutActivationKind.Confirmed, candidatePressedAt, clock.GetTimestamp()));
            ReleaseCandidate();
        }
        else if (before && !gesture.IsCandidate && candidateId != 0) CancelCandidate("other-key");
    }

    void PostActivation(ShortcutActivation activation)
    {
        int expectedRevision = revision;
        var occurredAt = DateTimeOffset.Now;
        Post(() =>
        {
            string? rejection = suspended ? "suspended" : capturing ? "shortcut-capture"
                : Volatile.Read(ref revision) != expectedRevision ? "revision-changed"
                : clock.GetElapsedTime(activation.At) >= TimeSpan.FromMilliseconds(1500) ? "dispatch-expired" : null;
            if (rejection is null)
            {
                Activation?.Invoke(activation);
                // Deliver first: diagnostics must not put disk I/O ahead of opening the microphone.
                string lifecycle = activation.Kind switch { ShortcutActivationKind.Pressed => "candidate-started", ShortcutActivationKind.Held => "candidate-held", _ => "candidate-confirmed" };
                Diagnostic?.Invoke($"{lifecycle} candidate={activation.Id} held={activation.Held} elapsed-ms={(long)clock.GetElapsedTime(activation.PressedAt, activation.At).TotalMilliseconds} event-at={occurredAt:O}");
            }
            else
            {
                Activation?.Invoke(activation with { Kind = ShortcutActivationKind.Cancelled });
                string stage = activation.Kind.ToString().ToLowerInvariant();
                Diagnostic?.Invoke($"candidate-cancelled candidate={activation.Id} reason={rejection} stage={stage} event-at={occurredAt:O}");
            }
        });
    }
    public event Action? SessionInactive;
    public event Action? Cancel;
    public bool IsCapturing => capturing;
    [StructLayout(LayoutKind.Sequential)] struct KeyData { public uint Key, Scan, Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] struct MouseData { public int X, Y; public uint Data, Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] struct MousePoint { public int X, Y; }
    delegate IntPtr KeyboardProc(int code, IntPtr message, IntPtr data);
    delegate IntPtr MouseProc(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int hook, KeyboardProc callback, IntPtr module, uint thread);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int hook, MouseProc callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(MousePoint point);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? module);

    public Hotkeys(bool allowInjected = false, SynchronizationContext? context = null, TimeProvider? timeProvider = null, Func<int, bool>? keyDown = null)
    {
        clock = timeProvider ?? TimeProvider.System;
        this.keyDown = keyDown ?? (key => Native.GetAsyncKeyState(key) < 0);
        uiContext = context;
        if (context is null) uiDispatcher = Dispatcher.CurrentDispatcher;
        this.allowInjected = allowInjected;
        keyboardProc = KeyboardHook;
        mouseProc = MouseHook;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        thread = new Thread(() =>
        {
            try
            {
                hookDispatcher = Dispatcher.CurrentDispatcher;
                source = new HwndSource(new HwndSourceParameters("Verbic.Hotkeys") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0 });
                source.AddHook(WindowHook);
                if (!InstallHook()) throw new Win32Exception(Marshal.GetLastWin32Error());
                maintenance = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
                    (_, _) => Maintain(), hookDispatcher);
                ready.SetResult();
                Dispatcher.Run();
            }
            catch (Exception error) when (!ready.Task.IsCompleted) { ready.SetException(error); }
            finally
            {
                maintenance?.Stop();
                if (keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(keyboardHook);
                if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
                source?.Dispose();
            }
        }) { IsBackground = true, Name = "Verbic.Keyboard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Task.GetAwaiter().GetResult();
        SystemEvents.PowerModeChanged += PowerModeChanged;
        SystemEvents.SessionSwitch += SessionSwitch;
    }
    bool InstallHook()
    {
        // Install first so renewal has no intentional gap. A nonzero old handle does
        // not prove liveness: Windows can remove a timed-out hook without notifying us.
        var replacement = SetWindowsHookEx(13, keyboardProc, GetModuleHandle(null), 0);
        if (replacement == IntPtr.Zero) return false;
        var previous = keyboardHook; keyboardHook = replacement;
        if (previous != IntPtr.Zero) UnhookWindowsHookEx(previous);
        lastInstallAt = Environment.TickCount64; InstallCount++;
        return true;
    }
    bool IsDown(int key) => keyDown(key);
    IEnumerable<int> HeldKeys()
    {
        // Skip mouse buttons and generic modifiers (their left/right keys are included).
        for (int key = 8; key <= 0xFE; key++)
            if (key is not (0x10 or 0x11 or 0x12) && IsDown(key)) yield return key;
    }
    void ResetGesture(string reason)
    {
        CancelCandidate(reason);
        gesture = !suspended && binding.ModifierOnly ? new(binding) : null;
        gesture?.Reset(HeldKeys());
    }
    void Report(string message) => Post(() => Diagnostic?.Invoke(message));
    void Maintain()
    {
        long now = Environment.TickCount64;
        // Let queued keyboard events run before comparing against asynchronous state.
        if (now - lastEventAt < 100) return;
        if (gesture?.Reconcile(IsDown) == true)
        {
            RepairCandidate("state-repair-timer");
            RepairedStateCount++; Report($"key-state-repaired source=timer event-at={DateTimeOffset.Now:O}");
        }
        if (capturing && captureHeld.Any(key => !IsDown(key)))
        {
            swallowed.ExceptWith(captureHeld.Where(key => !IsDown(key)));
            var completed = captureCompleted; EndCapture();
            PostCapture(() => completed?.Invoke(null, L10n.Get("Hotkeys.KeysReset")));
        }
        // Swallowed down events never reach asynchronous session state. Only up clears them.
        // No safe API can query a low-level hook's liveness. Renew a quiet hook while
        // all keys are up; do not inject probe keys or turn polling into shortcut taps.
        if (primaryHeld || swallowed.Count != 0 || now - lastInstallAt < 5000 || now - lastEventAt < 5000 || HeldKeys().Any()) return;
        if (!InstallHook())
        {
            lastInstallAt = now;
            Report("hook-renewal-failed win32=" + Marshal.GetLastWin32Error());
        }
        else Report("quiet-hook-renewed");
    }
    void PowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is PowerModes.Suspend or PowerModes.Resume)
            QueueSessionReset("power-resume", e.Mode == PowerModes.Suspend);
    }
    void SessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock
            or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
            QueueSessionReset("session-change", e.Reason == SessionSwitchReason.SessionLock);
    }
    void QueueSessionReset(string reason, bool inactive)
    {
        if (!disposed) hookDispatcher.BeginInvoke(() =>
        {
            if (disposed) return;
            if (inactive) Post(() => SessionInactive?.Invoke());
            Interlocked.Increment(ref inputRevision);
            var completed = captureCompleted; EndCapture(); ResetGesture("session-reset");
            PostCapture(() => completed?.Invoke(null, L10n.Get("Hotkeys.SessionChanged")));
            if (!InstallHook()) Report("hook-renewal-failed win32=" + Marshal.GetLastWin32Error());
            Report(reason);
        });
    }
    public bool Set(string shortcut)
    {
        if (!hookDispatcher.CheckAccess()) return hookDispatcher.Invoke(() => Set(shortcut));
        var next = ShortcutBinding.Parse(shortcut);
        if (next.Error is not null) return false;
        Native.UnregisterHotKey(source.Handle, 1);
        registered = false;
        if (!next.ModifierOnly && !Native.RegisterHotKey(source.Handle, 1, next.Modifiers | 0x4000, next.Primary))
        { registered = !suspended && !binding.ModifierOnly && Native.RegisterHotKey(source.Handle, 1, binding.Modifiers | 0x4000, binding.Primary); return false; }
        registered = !suspended && !next.ModifierOnly;
        if (suspended) Native.UnregisterHotKey(source.Handle, 1);
        binding = next; Interlocked.Increment(ref revision); ResetGesture("binding-changed");
        return true;
    }
    public void Suspend()
    {
        if (!hookDispatcher.CheckAccess()) { hookDispatcher.Invoke(Suspend); return; }
        Interlocked.Increment(ref revision);
        CancelCandidate("suspended");
        suspended = true; registered = false; Native.UnregisterHotKey(source.Handle, 1); gesture = null;
    }
    public bool Resume()
    {
        if (!hookDispatcher.CheckAccess()) return hookDispatcher.Invoke(Resume);
        EndCapture(); suspended = false; return Set(binding.Encoded);
    }
    public void BeginCapture(Action<string> preview, Action<ShortcutBinding?, string?> completed)
    {
        if (!hookDispatcher.CheckAccess()) { hookDispatcher.Invoke(() => BeginCapture(preview, completed)); return; }
        EndCapture(); captureHeld.Clear(); captureKeys.Clear();
        CancelCandidate("shortcut-capture");
        capturePreview = preview; captureCompleted = completed; capturing = true;
    }
    public void EndCapture()
    {
        if (!hookDispatcher.CheckAccess()) { hookDispatcher.Invoke(EndCapture); return; }
        Interlocked.Increment(ref revision);
        capturing = false; capturePreview = null; captureCompleted = null; captureHeld.Clear(); captureKeys.Clear();
    }
    public void EnableCancel(bool enabled)
    {
        if (!hookDispatcher.CheckAccess()) { hookDispatcher.Invoke(() => EnableCancel(enabled)); return; }
        cancelEnabled = enabled;
        ObserveInput(enabled);
        Native.UnregisterHotKey(source.Handle, 2);
        if (enabled) Native.RegisterHotKey(source.Handle, 2, 0x4000, 0x1B);
    }
    void ObserveInput(bool enabled)
    {
        if (enabled && mouseHook == IntPtr.Zero)
            mouseHook = SetWindowsHookEx(14, mouseProc, GetModuleHandle(null), 0);
        else if (!enabled && mouseHook != IntPtr.Zero)
        { UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
    }
    internal void ObserveKeyboardInput(int key, bool down, bool ownInput, bool shortcut)
    {
        if (cancelEnabled && down && !ownInput && !shortcut && !ShortcutBinding.IsModifier(key))
            Interlocked.Increment(ref inputRevision);
    }
    internal void ObserveClick(bool ownInput)
    {
        if (cancelEnabled && !ownInput) Interlocked.Increment(ref inputRevision);
    }
    IntPtr MouseHook(int code, IntPtr message, IntPtr pointer)
    {
        if (code >= 0 && (int)message is 0x0201 or 0x0204 or 0x0207 or 0x020B)
        {
            var data = Marshal.PtrToStructure<MouseData>(pointer);
            Native.GetWindowThreadProcessId(WindowFromPoint(new MousePoint { X = data.X, Y = data.Y }), out uint process);
            // The recording capsule's finish/cancel buttons do not move the input target.
            ObserveClick(data.Extra == Native.SyntheticTag || process == Environment.ProcessId);
        }
        return CallNextHookEx(mouseHook, code, message, pointer);
    }
    void Post(Action action)
    {
        if (uiContext is not null) uiContext.Post(_ => { if (!disposed) action(); }, null);
        else uiDispatcher!.BeginInvoke(() => { if (!disposed) action(); });
    }
    void PostCapture(Action action)
    {
        int expectedRevision = revision;
        Post(() => { if (Volatile.Read(ref revision) == expectedRevision) action(); });
    }
    IntPtr KeyboardHook(int code, IntPtr message, IntPtr pointer)
    {
        if (code < 0) return CallNextHookEx(keyboardHook, code, message, pointer);
        lastEventAt = Environment.TickCount64;
        var data = Marshal.PtrToStructure<KeyData>(pointer);
        bool down = (int)message is 0x0100 or 0x0104;
        bool up = (int)message is 0x0101 or 0x0105;
        if (!down && !up) return CallNextHookEx(keyboardHook, code, message, pointer);
        return HandleKey((int)data.Key, down, data.Flags, data.Extra) ? new IntPtr(1)
            : CallNextHookEx(keyboardHook, code, message, pointer);
    }

    // The production hook and isolated checks use the same transition handler.
    internal bool HandleKey(int key, bool down, uint flags = 0, IntPtr extra = default)
    {
        bool up = !down;
        bool shortcut = swallowed.Contains(key) || (binding.Accepts(key)
            && (binding.ModifierOnly || binding.Keys.Where(ShortcutBinding.IsModifier).All(IsDown)));
        ObserveKeyboardInput(key, down, extra == Native.SyntheticTag, shortcut);
        if (extra == Native.SyntheticTag || (!allowInjected && (flags & 0x10) != 0)) return false;
        if (capturing)
        {
            Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out uint foregroundProcess);
            if (foregroundProcess != Environment.ProcessId)
            {
                var completed = captureCompleted; EndCapture(); PostCapture(() => completed?.Invoke(null, L10n.Get("Hotkeys.WindowChanged")));
            }
        }
        if (capturing)
        {
            if (down)
            {
                swallowed.Add(key);
                if (key == 0x1B)
                {
                    var completed = captureCompleted; EndCapture(); PostCapture(() => completed?.Invoke(null, L10n.Get("Hotkeys.CaptureCancelled")));
                }
                else if (captureHeld.Add(key))
                {
                    captureKeys.Add(key); string label = ShortcutBinding.FromKeys(captureKeys).Label;
                    var preview = capturePreview; PostCapture(() => preview?.Invoke(label));
                }
            }
            else
            {
                swallowed.Remove(key); captureHeld.Remove(key);
                if (captureHeld.Count == 0 && captureKeys.Count > 0)
                {
                    var choice = ShortcutBinding.FromKeys(captureKeys); var completed = captureCompleted;
                    EndCapture(); PostCapture(() => completed?.Invoke(choice.Error is null ? choice : null, choice.Error));
                }
            }
            return true;
        }
        if (primaryHeld) CheckHold();
        uint modifiers = ModifierKeys.Where(IsDown).Aggregate(0u, (mask, held) => mask | ShortcutBinding.Flag(held));
        if (down && key == 0x1B && cancelEnabled && primaryHeld && (modifiers & ~binding.Modifiers) == 0)
        {
            if (swallowed.Add(key)) { CancelCandidate("escape"); Post(() => Cancel?.Invoke()); }
            return true;
        }
        if (primaryHeld && up && key == binding.Primary) ReleaseCandidate();
        if (swallowed.Contains(key)) { if (up) swallowed.Remove(key); return true; }
        if (down && !primaryHeld && !suspended && registered && !binding.ModifierOnly && key == binding.Primary && !IsDown(key) && modifiers == binding.Modifiers)
        {
            swallowed.Add(key); StartGesture(primary: true); return true;
        }
        if (!suspended && gesture is not null)
        {
            if (gesture.Reconcile(IsDown, up ? key : 0))
            {
                RepairCandidate("state-repair-key-event");
                RepairedStateCount++; Report($"key-state-repaired source=key-event event-at={DateTimeOffset.Now:O}");
            }
            if (down && !gesture.HasPressedKeys && binding.Accepts(key))
                gesture.Reset(HeldKeys().Where(held => held != key));
            // Ctrl down/up cancels Alt's menu activation while preserving Alt in ordinary combinations.
            if (up && gesture.MaskAltRelease(key) && Native.GetAsyncKeyState(0x11) >= 0) Native.MaskAltMenu();
            FeedGesture(key, down);
        }
        return false;
    }
    IntPtr WindowHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0312)
        {
            handled = true;
            // Binding 1 reserves the shortcut; the hook owns its full lifecycle.
            if ((int)wParam == 2 && cancelEnabled) Post(() => Cancel?.Invoke());
        }
        return IntPtr.Zero;
    }
    public void Dispose()
    {
        if (disposed) return;
        SystemEvents.PowerModeChanged -= PowerModeChanged;
        SystemEvents.SessionSwitch -= SessionSwitch;
        hookDispatcher.Invoke(() =>
        {
            EndGesture(); disposed = true; EndCapture(); maintenance.Stop();
            ObserveInput(false);
            Native.UnregisterHotKey(source.Handle, 1); Native.UnregisterHotKey(source.Handle, 2);
            hookDispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        });
        thread.Join();
    }
}
