using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Verbic;

internal enum MacKeyboardTapMode { None = 0, ListenOnly = 1, Intercepting = 2 }

// Raw values are shared with KeyboardSessionEvent in Keyboard.swift.
internal enum MacKeyboardSessionEvent { DidWake = 1, BecameActive, ResignedActive, ScreenLocked, ScreenUnlocked }

// Global shortcut listener shaped like the Windows Hotkeys. A CGEventTap on a native run-loop
// thread reports raw key transitions; matching reuses Core's ShortcutBinding and
// ModifierGesture on Windows virtual-key codes. Windows registers combinations and Escape
// with RegisterHotKey; here the tap matches them itself and swallows the key when it may.
// State is guarded by one lock taken briefly by the tap callback, the maintenance timer and
// the public members; notifications are posted to the owning context and never run inside
// the tap callback.
internal sealed unsafe partial class MacHotkeys : IDisposable
{
    // Injection bits reported by the native callback.
    internal const int InjectedTagged = 1, InjectedOwnProcess = 2, InjectedSynthetic = 4;
    // CGEventFlags device-independent modifier bits.
    const ulong FlagShift = 0x20000, FlagControl = 0x40000, FlagOption = 0x80000, FlagCommand = 0x100000;
    const int VkCapital = 0x14;

    readonly SynchronizationContext? context;
    readonly object gate = new(), lifecycle = new(), queueGate = new();
    readonly bool allowInjected, listenOnly, native;
    readonly Func<int, bool> keyCodeDown;
    readonly Timer? maintenance;
    GCHandle self;
    int tapHandle, startError;
    long sessionToken;
    long lastEventAt, lastInstallAt, lastStartAttemptAt = long.MinValue / 2, lastPermissionCheckAt;
    int revision, maintaining;
    Task queueTail = Task.CompletedTask;
    MacKeyboardTapMode mode;
    ShortcutBinding binding = ShortcutBinding.PlatformDefault;
    ModifierGesture? gesture;
    volatile bool suspended, disposed, capturing;
    bool cancelEnabled;
    readonly HashSet<int> captureHeld = [], captureKeys = [], swallowed = [];
    Action<string>? capturePreview;
    Action<ShortcutBinding?, string?>? captureCompleted;

    internal int InstallCount { get; private set; }
    internal int RepairedStateCount { get; private set; }
    internal int IgnoredInjectedCount { get; private set; }
    internal event Action<string>? Diagnostic;
    internal MacKeyboardTapMode Mode { get { lock (gate) return mode; } }
    // The last native start error (-2 no permission, -3 refused, -4 thread), or 0.
    internal int StartError { get { lock (gate) return startError; } }
    // Capture ends when another app becomes frontmost, as on Windows. Console self-tests
    // have no window to keep in front and turn this off.
    internal bool CaptureRequiresForeground { get; set; } = true;
    public event Action<ShortcutActivation>? Activation;
    long nextActivation, candidateId, candidatePressedAt;
    bool candidateHeld, primaryHeld;
    long firstReleaseAt;
    System.Threading.ITimer? holdTimer;
    readonly TimeProvider clock;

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
        lock (gate)
        {
            if (disposed || candidateId != id) return;
            if (gesture?.Reconcile(GestureKeyStillDown) == true) RepairCandidate("state-repair-timer");
            else CheckHold();
        }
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

    // Notifications go to the given context, or the current one; without either they run
    // in order on the thread pool. Missing permissions do not throw: the timer retries every
    // two seconds without prompting, so a later grant takes effect without a restart.
    public MacHotkeys(bool allowInjected = false, SynchronizationContext? context = null, bool listenOnly = false)
        : this(allowInjected, context ?? SynchronizationContext.Current, listenOnly, native: true, keyCodeDown: null) { }

    // Without native, nothing is installed and key state comes from keyCodeDown; checks
    // feed events through HandleKey and drive Maintain themselves.
    internal MacHotkeys(bool allowInjected, SynchronizationContext? context, bool listenOnly, bool native, Func<int, bool>? keyCodeDown, TimeProvider? timeProvider = null)
    {
        clock = timeProvider ?? TimeProvider.System;
        this.allowInjected = allowInjected;
        this.context = context;
        this.listenOnly = listenOnly;
        this.native = native;
        this.keyCodeDown = keyCodeDown ?? (code => verbic_keyboard_is_down(code) != 0);
        if (!native) return;
        self = GCHandle.Alloc(this);
        lock (lifecycle) TryStart(Environment.TickCount64, "tap-started");
        sessionToken = verbic_keyboard_observe_session(&OnSession, GCHandle.ToIntPtr(self));
        maintenance = new Timer(_ => Maintain(), null, 250, 250);
    }

    // Converts CGEventFlags to ShortcutBinding modifier bits (Alt 1, Ctrl 2, Shift 4, Win 8).
    // Caps Lock, Fn and the keypad bit do not take part, as with RegisterHotKey.
    internal static uint ModifierMask(ulong flags) =>
        ((flags & FlagOption) != 0 ? 1u : 0) | ((flags & FlagControl) != 0 ? 2u : 0)
        | ((flags & FlagShift) != 0 ? 4u : 0) | ((flags & FlagCommand) != 0 ? 8u : 0);

    bool IsDown(int virtualKey) => MacKeyMap.ToKeyCodes(virtualKey).Any(keyCodeDown);

    // A session snapshot can report members of a physical Fn chord up while the tap
    // still has them down. Only tap transitions may add or remove those members.
    bool EventTracked(int key) => binding.Keys.Contains(ShortcutBinding.Fn) && binding.Accepts(key);
    bool GestureKeyStillDown(int key) => EventTracked(key) || IsDown(key);

    // Caps Lock reports its lock state, not a held key, and the native tap ignores it too.
    IEnumerable<int> HeldKeys() =>
        MacKeyMap.Entries.Where(entry => entry.Value != VkCapital && entry.Value != ShortcutBinding.Fn && !EventTracked(entry.Value) && keyCodeDown(entry.Key)).Select(entry => entry.Value).Distinct();

    void ResetGesture(string reason)
    {
        CancelCandidate(reason);
        gesture = !suspended && binding.ModifierOnly ? new(binding) : null;
        gesture?.Reset(HeldKeys());
    }

    void Report(string message) => Post(() => Diagnostic?.Invoke(message));

    // Called with lifecycle held and gate free: stopping waits for a running callback,
    // which may itself be waiting for gate.
    bool TryStart(long now, string reason)
    {
        lastStartAttemptAt = now;
        int handle = verbic_keyboard_start(&OnKey, &OnNotice, GCHandle.ToIntPtr(self), listenOnly ? 1 : 0);
        lock (gate)
        {
            if (handle <= 0)
            {
                bool changed = startError != handle;
                startError = handle; mode = MacKeyboardTapMode.None;
                if (changed) Report("tap-start-failed code=" + handle);
                return false;
            }
            tapHandle = handle; startError = 0;
            mode = (MacKeyboardTapMode)verbic_keyboard_mode(handle);
            lastInstallAt = now; InstallCount++;
            Report($"{reason} mode={(mode == MacKeyboardTapMode.Intercepting ? "intercepting" : "listen-only")}");
            return true;
        }
    }

    void StopTap()
    {
        int handle;
        lock (gate) { ResetGesture("tap-reset"); handle = tapHandle; tapHandle = 0; mode = MacKeyboardTapMode.None; }
        if (handle > 0) verbic_keyboard_stop(handle);
    }

    void Reinstall(long now, string reason)
    {
        StopTap();
        TryStart(now, reason);
    }

    // Native lifecycle: start once permission appears, re-enable or reinstall a disabled
    // tap, upgrade to a swallowing tap once Accessibility is granted, and drop a tap whose
    // permission was revoked (it may stay enabled but receive nothing).
    void MaintainTap(long now)
    {
        int handle; MacKeyboardTapMode current;
        lock (gate) { if (disposed) return; handle = tapHandle; current = mode; }
        if (handle == 0)
        {
            if (now - lastStartAttemptAt >= 2000) TryStart(now, "tap-started");
            return;
        }
        if (now - lastPermissionCheckAt >= 2000)
        {
            lastPermissionCheckAt = now;
            if (!MacPermissions.AccessibilityGranted && !MacPermissions.InputMonitoringGranted)
            {
                StopTap(); lastStartAttemptAt = now;
                Report("permission-revoked");
                return;
            }
        }
        int health = verbic_keyboard_ensure_enabled(handle);
        if (health == 1)
        {
            lock (gate) ResetInterruptedFnGesture();
            Report("tap-reenabled reason=poll");
        }
        else if (health < 0 && now - lastInstallAt >= 5000) Reinstall(now, "tap-reinstalled");
        else if (current == MacKeyboardTapMode.ListenOnly && !listenOnly && now - lastInstallAt >= 5000
            && MacPermissions.AccessibilityGranted) Reinstall(now, "tap-upgraded");
    }

    internal void Maintain()
    {
        // Timer callbacks may overlap; a skipped tick is harmless.
        if (Interlocked.Exchange(ref maintaining, 1) != 0) return;
        try
        {
            long now = Environment.TickCount64;
            if (native) lock (lifecycle) MaintainTap(now);
            lock (gate)
            {
                if (disposed) return;
                // Let queued keyboard events run before comparing against polled state.
                if (now - lastEventAt < 100) return;
                if (gesture?.Reconcile(GestureKeyStillDown) == true)
                {
                    RepairCandidate("state-repair-timer");
                    RepairedStateCount++; Report($"key-state-repaired source=timer event-at={DateTimeOffset.Now:O}");
                }
                if (capturing && captureHeld.Any(key => !IsDown(key)))
                {
                    swallowed.ExceptWith(captureHeld.Where(key => !IsDown(key)));
                    var completed = captureCompleted; EndCaptureCore();
                    PostCapture(() => completed?.Invoke(null, L10n.Get("Hotkeys.KeysReset")));
                }
            }
        }
        finally { Volatile.Write(ref maintaining, 0); }
    }

    // Windows resets on resume from sleep and on lock, unlock and session connects.
    internal void SessionReset(string reason)
    {
        lock (lifecycle)
        {
            lock (gate)
            {
                if (disposed) return;
                var completed = captureCompleted; EndCaptureCore(); ResetGesture("session-reset");
                PostCapture(() => completed?.Invoke(null, L10n.Get("Hotkeys.SessionChanged")));
            }
            if (native) Reinstall(Environment.TickCount64, "tap-reinstalled");
            Report(reason);
        }
    }

    public bool Set(string shortcut)
    {
        var next = ShortcutBinding.Parse(shortcut);
        if (next.Error is not null) return false;
        lock (gate)
        {
            binding = next; Interlocked.Increment(ref revision); ResetGesture("binding-changed");
        }
        return true;
    }

    public void Suspend()
    {
        lock (gate)
        {
            Interlocked.Increment(ref revision);
            CancelCandidate("suspended");
            suspended = true; gesture = null;
        }
    }

    public bool Resume()
    {
        string encoded;
        lock (gate) { EndCaptureCore(); suspended = false; encoded = binding.Encoded; }
        return Set(encoded);
    }

    public void BeginCapture(Action<string> preview, Action<ShortcutBinding?, string?> completed)
    {
        lock (gate)
        {
            EndCaptureCore(); captureHeld.Clear(); captureKeys.Clear();
            CancelCandidate("shortcut-capture");
            capturePreview = preview; captureCompleted = completed; capturing = true;
        }
    }

    public void EndCapture()
    {
        lock (gate) EndCaptureCore();
    }

    void EndCaptureCore()
    {
        Interlocked.Increment(ref revision);
        capturing = false; capturePreview = null; captureCompleted = null; captureHeld.Clear(); captureKeys.Clear();
    }

    public void EnableCancel(bool enabled)
    {
        lock (gate) cancelEnabled = enabled;
    }

    void Post(Action action)
    {
        void Run() { if (!disposed) action(); }
        if (context is not null) { MacNative.Dispatch(context, Run); return; }
        // Keep notifications ordered and off the tap thread.
        lock (queueGate)
            queueTail = queueTail.ContinueWith(_ => MacNative.Dispatch(null, Run), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
    }

    void PostCapture(Action action)
    {
        int expectedRevision = revision;
        Post(() => { if (Volatile.Read(ref revision) == expectedRevision) action(); });
    }

    // Returns true to swallow the event; the tap honours it only when intercepting.
    internal bool HandleKey(int keyCode, bool down, bool isRepeat, int injected, ulong flags)
    {
        lock (gate)
        {
            if (disposed) return false;
            lastEventAt = Environment.TickCount64;
            if ((injected & InjectedTagged) != 0 || (!allowInjected && injected != 0))
            {
                IgnoredInjectedCount++;
                return false;
            }
            int key = MacKeyMap.ToVirtualKey(keyCode);
            if (key == 0 || (key == ShortcutBinding.Fn && !capturing && !binding.Keys.Contains(ShortcutBinding.Fn))) return false;
            bool up = !down;
            if (capturing && CaptureRequiresForeground && native && verbic_keyboard_frontmost_pid() != Environment.ProcessId)
            {
                var completed = captureCompleted; EndCaptureCore(); PostCapture(() => completed?.Invoke(null, L10n.Get("Hotkeys.WindowChanged")));
            }
            if (capturing)
            {
                if (down)
                {
                    if (key != ShortcutBinding.Fn) swallowed.Add(key);
                    if (key == 0x1B)
                    {
                        var completed = captureCompleted; EndCaptureCore(); PostCapture(() => completed?.Invoke(null, L10n.Get("Hotkeys.CaptureCancelled")));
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
                        EndCaptureCore(); PostCapture(() => completed?.Invoke(choice.Error is null ? choice : null, choice.Error));
                    }
                }
                return key != ShortcutBinding.Fn;
            }
            if (primaryHeld) CheckHold();
            if (primaryHeld && up && key == binding.Primary) ReleaseCandidate();
            // A matched key stays swallowed through its repeats and release.
            if (swallowed.Contains(key)) { if (up) swallowed.Remove(key); return true; }
            uint modifiers = ModifierMask(flags);
            // RegisterHotKey(Escape) with no modifiers, as on Windows while recording.
            if (down && key == 0x1B && cancelEnabled && (modifiers == 0 || (primaryHeld && (modifiers & ~binding.Modifiers) == 0)))
            {
                swallowed.Add(key);
                if (!isRepeat) { CancelCandidate("escape"); Post(() => Cancel?.Invoke()); }
                return true;
            }
            // RegisterHotKey semantics: exact modifier set (either side), no auto-repeat.
            if (down && !isRepeat && !suspended && !binding.ModifierOnly && key == binding.Primary && modifiers == binding.Modifiers)
            {
                swallowed.Add(key);
                StartGesture(primary: true);
                return true;
            }
            if (!suspended && gesture is not null)
            {
                if (gesture.Reconcile(GestureKeyStillDown, up ? key : 0))
                {
                    RepairCandidate("state-repair-key-event");
                    RepairedStateCount++; Report($"key-state-repaired source=key-event event-at={DateTimeOffset.Now:O}");
                }
                if (down && !gesture.HasPressedKeys && binding.Accepts(key))
                    gesture.Reset(HeldKeys().Where(held => held != key));
                // Option taps open no menu on macOS, so Windows' Alt-menu masking has no counterpart.
                FeedGesture(key, down);
            }
            return false;
        }
    }

    [UnmanagedCallersOnly]
    static int OnKey(nint context, int keyCode, int down, int isRepeat, int injected, int intercepting, ulong flags)
    {
        // Exceptions must not unwind into Swift; a failure lets the key through.
        try
        {
            return GCHandle.FromIntPtr(context).Target is MacHotkeys hotkeys
                && hotkeys.HandleKey(keyCode, down != 0, isRepeat != 0, injected, flags) ? 1 : 0;
        }
        catch (Exception error)
        {
            MacNative.Dispatch(null, () => throw new InvalidOperationException("Keyboard callback failed.", error));
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    static void OnNotice(nint context, int notice) => MacNative.Dispatch(null, () =>
    {
        if (GCHandle.FromIntPtr(context).Target is not MacHotkeys hotkeys) return;
        hotkeys.HandleNotice(notice);
    });

    // A disabled tap may have missed a release. End a confirmed hold, discard an
    // unconfirmed tap, and require a fresh set of down transitions after the gap.
    void ResetInterruptedFnGesture()
    {
        if (gesture is null || !binding.Keys.Contains(ShortcutBinding.Fn)) return;
        if (candidateHeld) ReleaseCandidate(repaired: true);
        ResetGesture("tap-reset");
    }

    internal void HandleNotice(int notice)
    {
        lock (gate)
        {
            if (disposed) return;
            // A disabled tap may have missed up. Filtered session state cannot repair
            // a swallowed primary: finish a known hold, or leave a short press toggled.
            if (primaryHeld)
            {
                if (candidateHeld) ReleaseCandidate(repaired: true);
                else EndGesture();
            }
            ResetInterruptedFnGesture();
            Report(notice switch
            {
                1 => "tap-reenabled reason=timeout",
                2 => "tap-reenabled reason=user-input",
                _ => "tap-reenable-failed",
            });
        }
    }

    internal void NotifySessionChange(MacKeyboardSessionEvent sessionEvent)
    {
        // The native observer maps willSleep to ResignedActive as well.
        if (sessionEvent is MacKeyboardSessionEvent.ResignedActive or MacKeyboardSessionEvent.ScreenLocked) Post(() => SessionInactive?.Invoke());
    }

    [UnmanagedCallersOnly]
    static void OnSession(nint context, int sessionEvent) => MacNative.Dispatch(null, () =>
    {
        if (GCHandle.FromIntPtr(context).Target is not MacHotkeys hotkeys) return;
        var change = (MacKeyboardSessionEvent)sessionEvent;
        hotkeys.NotifySessionChange(change); // Finish before a reset can cancel the held gesture.
        string reason = change == MacKeyboardSessionEvent.DidWake ? "power-resume" : "session-change";
        // Delivered on the main thread; the reset waits for the tap lifecycle, so leave it.
        ThreadPool.QueueUserWorkItem(_ => hotkeys.SessionReset(reason));
    });

    public void Dispose()
    {
        lock (lifecycle)
        {
            lock (gate)
            {
                if (disposed) return;
                EndGesture(); disposed = true; EndCaptureCore();
            }
            maintenance?.Dispose();
            if (sessionToken != 0) { verbic_keyboard_unobserve_session(sessionToken); sessionToken = 0; }
            StopTap();
        }
        // No callback runs after stop and unobserve return.
        if (self.IsAllocated) self.Free();
    }

    [LibraryImport(MacNative.Library)] private static partial int verbic_keyboard_start(delegate* unmanaged<nint, int, int, int, int, int, ulong, int> callback, delegate* unmanaged<nint, int, void> notice, nint context, int options);
    [LibraryImport(MacNative.Library)] private static partial int verbic_keyboard_mode(int handle);
    [LibraryImport(MacNative.Library)] private static partial int verbic_keyboard_ensure_enabled(int handle);
    [LibraryImport(MacNative.Library)] private static partial int verbic_keyboard_stop(int handle);
    [LibraryImport(MacNative.Library)] internal static partial int verbic_keyboard_is_down(int keyCode);
    [LibraryImport(MacNative.Library)] internal static partial int verbic_keyboard_frontmost_pid();
    [LibraryImport(MacNative.Library)] internal static partial int verbic_keyboard_secure_input();
    [LibraryImport(MacNative.Library)] private static partial long verbic_keyboard_observe_session(delegate* unmanaged<nint, int, void> callback, nint context);
    [LibraryImport(MacNative.Library)] private static partial int verbic_keyboard_unobserve_session(long token);

    // Argument checks that create no tap and need no permission.
    internal static int StartWithoutCallback() => verbic_keyboard_start(null, null, 0, 0);
    internal static int StopUnknown() => verbic_keyboard_stop(int.MaxValue);
}
