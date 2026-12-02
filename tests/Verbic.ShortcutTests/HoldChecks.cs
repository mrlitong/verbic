using Verbic;
using System.Windows.Threading;

internal static partial class Program
{
    sealed class HoldRig : IShortcutRig
    {
        public ShortcutClock Clock { get; } = new();
        public List<ShortcutActivation> Events { get; } = [];
        public HashSet<int> Down { get; } = [];
        readonly QueuedContext context = new();
        readonly Hotkeys hotkeys;
        readonly Dispatcher worker;
        public List<int> InactiveAt { get; } = [];
        public int Cancels { get; private set; }
        public HoldRig(string binding)
        {
            hotkeys = new(context: context, timeProvider: Clock, keyDown: key => Down.Contains(key));
            worker = Read<Dispatcher>(hotkeys, "hookDispatcher");
            worker.Invoke(() => { Write(hotkeys, "binding", ShortcutBinding.Parse(binding)); Write(hotkeys, "registered", true); Call(hotkeys, "ResetGesture", "test-binding"); });
            hotkeys.SessionInactive += () => InactiveAt.Add(Events.Count);
            hotkeys.Activation += Events.Add; hotkeys.Cancel += () => Cancels++;
        }
        public bool Key(int vk, bool down) => worker.Invoke(() =>
        {
            // A low-level Windows hook runs before asynchronous state updates.
            bool result = hotkeys.HandleKey(vk, down);
            if (down) { if (!result) Down.Add(vk); } else Down.Remove(vk);
            return result;
        });
        public int InputRevision => hotkeys.InputRevision;
        public bool QuietRenewalSkipped() => worker.Invoke(() =>
        {
            int installs = hotkeys.InstallCount;
            Write(hotkeys, "lastEventAt", Environment.TickCount64 - 6000);
            Write(hotkeys, "lastInstallAt", Environment.TickCount64 - 6000);
            Call(hotkeys, "Maintain");
            return hotkeys.InstallCount == installs;
        });
        public void Pump() { worker.Invoke(() => { }, DispatcherPriority.Background); context.Run(); }
        public void SessionChange(bool sleep, bool inactive)
        {
            if (sleep) Call(hotkeys, "PowerModeChanged", hotkeys, new Microsoft.Win32.PowerModeChangedEventArgs(
                inactive ? Microsoft.Win32.PowerModes.Suspend : Microsoft.Win32.PowerModes.Resume));
            else Call(hotkeys, "SessionSwitch", hotkeys, new Microsoft.Win32.SessionSwitchEventArgs(
                inactive ? Microsoft.Win32.SessionSwitchReason.SessionLock : Microsoft.Win32.SessionSwitchReason.SessionUnlock));
        }
        public void SessionReset() => Call(hotkeys, "QueueSessionReset", "test-session", false);
        public void Suspend() => hotkeys.Suspend();
        public void EnableCancel() => worker.Invoke(() => Write(hotkeys, "cancelEnabled", true));
        public void Repair() => worker.Invoke(() => { Write(hotkeys, "lastEventAt", Environment.TickCount64 - 150); Call(hotkeys, "Maintain"); });
        public void Dispose() => hotkeys.Dispose();
    }
    static void HoldChecks()
    {
        ShortcutHoldContract.Run(Check, binding => new HoldRig(binding), 24);
        using (var r = new HoldRig("17+18+32"))
        {
            r.Key(162, true); r.Key(164, true); r.Key(32, true); r.Pump(); r.EnableCancel();
            r.Key(162, false); r.Key(164, false);
            int revision = r.InputRevision;
            Check(r.QuietRenewalSkipped(), "quiet hook renewal cannot treat a swallowed held primary as idle");
            Check(r.Key(32, true) && r.InputRevision == revision, "swallowed repeat is not manual input even after modifiers release");
            r.Suspend(); r.Pump();
            Check(r.QuietRenewalSkipped(), "quiet hook renewal also preserves swallowing after gesture cancellation");
            Check(r.Key(32, false), "cancelled primary remains swallowed until physical up");
        }
        var context = new QueuedContext();
        using var owner = new Hotkeys(context: context, keyDown: key => key is 0xA2 or 0xA4);
        using var contender = new Hotkeys(context: context, keyDown: key => key is 0xA2 or 0xA4);
        var worker = Read<Dispatcher>(owner, "hookDispatcher");
        Check(!worker.Invoke(() => owner.HandleKey(32, true)), "unregistered listener never swallows or activates its primary");
        var registration = worker.Invoke(() =>
        {
            bool registered = owner.Set("17+18+32");
            return (registered, error: System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        });
        if (registration.registered)
            Check(!contender.Set("17+18+32"), "registration reports an occupied combination");
        else
        {
            // The service window station may deny RegisterHotKey. The refusal must
            // still gate the low-level hook; actual ownership needs a desktop session.
            Check(!worker.Invoke(() => owner.HandleKey(32, true)), "native registration refusal leaves primary input untouched");
            Console.WriteLine($"SKIP native registration ownership: RegisterHotKey returned win32={registration.error}");
        }
    }
}
