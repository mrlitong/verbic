namespace Verbic;

sealed class HoldChecks : ISelfTestSuite
{
    public string Name => "hold-shortcuts";
    sealed class Context : SynchronizationContext
    {
        readonly Queue<Action> queue = [];
        public override void Post(SendOrPostCallback d, object? state) => queue.Enqueue(() => d(state));
        public void Pump() { while (queue.TryDequeue(out var action)) action(); }
    }
    sealed class Rig : IShortcutRig
    {
        public ShortcutClock Clock { get; } = new();
        public List<ShortcutActivation> Events { get; } = [];
        public HashSet<int> Down { get; } = [];
        readonly HashSet<int> physicalDown = [];
        readonly Context context = new();
        readonly MacHotkeys hotkeys;
        public List<int> InactiveAt { get; } = [];
        public int Cancels { get; private set; }
        public Rig(string binding)
        {
            hotkeys = new(false, context, false, false, code => Down.Contains(MacKeyMap.ToVirtualKey(code)), Clock);
            hotkeys.Set(binding); hotkeys.SessionInactive += () => InactiveAt.Add(Events.Count);
            hotkeys.Activation += Events.Add; hotkeys.Cancel += () => Cancels++;
        }
        public bool Key(int vk, bool down)
        {
            bool repeat = down && (physicalDown.Contains(vk) || Down.Contains(vk));
            if (down) physicalDown.Add(vk); else physicalDown.Remove(vk);
            ulong flags = physicalDown.Aggregate(0UL, (mask, key) => mask | (ShortcutBinding.Flag(key) switch
                { 1 => 0x80000UL, 2 => 0x40000UL, 4 => 0x20000UL, 8 => 0x100000UL, _ => 0UL }));
            bool swallowed = hotkeys.HandleKey(MacKeyMap.ToKeyCode(vk), down, repeat, 0, flags);
            // The session state contains only events that survived the intercepting tap.
            if (down) { if (!swallowed) Down.Add(vk); } else Down.Remove(vk);
            return swallowed;
        }
        public void Notice(int notice) => hotkeys.HandleNotice(notice);
        public void Pump() => context.Pump();
        public void SessionChange(bool sleep, bool inactive)
        {
            var change = sleep
                ? (inactive ? MacKeyboardSessionEvent.ResignedActive : MacKeyboardSessionEvent.DidWake)
                : (inactive ? MacKeyboardSessionEvent.ScreenLocked : MacKeyboardSessionEvent.ScreenUnlocked);
            hotkeys.NotifySessionChange(change);
            SessionReset();
        }
        public void SessionReset() => hotkeys.SessionReset("test-session");
        public void Suspend() => hotkeys.Suspend();
        public void EnableCancel() => hotkeys.EnableCancel(true);
        public void Repair()
        {
            typeof(MacHotkeys).GetField("lastEventAt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(hotkeys, Environment.TickCount64 - 150);
            hotkeys.Maintain();
        }
        public void Dispose() => hotkeys.Dispose();
    }
    public void Run(Report report)
    {
        foreach (int modifier in new[] { 0xA5, 0xA2 })
        foreach (bool hold in new[] { false, true })
        foreach (bool fnReleasedFirst in new[] { false, true })
        using (var r = new Rig($"256+{modifier}"))
        {
            r.Key(ShortcutBinding.Fn, true);
            if (fnReleasedFirst) r.Down.Clear(); // The session snapshot disagrees with the delivered tap transitions.
            r.Key(modifier, true); r.Pump();
            r.Down.Clear();
            report.Check(r.Events is [{ Kind: ShortcutActivationKind.Pressed }], "Fn chord starts modifier candidate");
            r.Clock.Advance(160); r.Repair(); r.Pump();
            report.Check(r.Events is [{ Kind: ShortcutActivationKind.Pressed }], "maintenance cannot cancel a Fn candidate before physical release");
            if (hold) { r.Clock.Advance(140); r.Pump(); r.Repair(); r.Clock.Advance(1500); r.Pump(); }

            r.Key(fnReleasedFirst ? ShortcutBinding.Fn : modifier, false); r.Pump();
            r.Key(fnReleasedFirst ? modifier : ShortcutBinding.Fn, false); r.Pump();
            report.Check(r.Events.Count(e => e.Kind == ShortcutActivationKind.Confirmed) == 1
                && r.Events.Last() is { Kind: ShortcutActivationKind.Released } release && release.Held == hold,
                "Fn chord confirms once and releases with existing tap/hold semantics");
        }
        foreach (bool hold in new[] { false, true })
        using (var r = new Rig("256+165"))
        {
            r.Key(ShortcutBinding.Fn, true); r.Key(0xA5, true); r.Clock.Advance(hold ? 300 : 100); r.Pump();
            r.Key(0x41, true); r.Pump();
            report.Check(r.Events.Last().Kind == ShortcutActivationKind.Cancelled, "other key cancels Fn modifier candidate or hold");
            r.Key(0x41, false); r.Key(0xA5, false); r.Key(ShortcutBinding.Fn, false); r.Pump();
        }
        foreach (bool hold in new[] { false, true })
        using (var r = new Rig("256+165"))
        {
            r.Key(ShortcutBinding.Fn, true); r.Key(0xA5, true); r.Clock.Advance(hold ? 300 : 100); r.Pump();
            r.Notice(1); r.Pump();
            report.Check(r.Events.Last().Kind == (hold ? ShortcutActivationKind.Released : ShortcutActivationKind.Cancelled),
                "tap interruption clears the event-tracked Fn gesture");
            r.Key(0xA5, false); r.Key(ShortcutBinding.Fn, false);
            int count = r.Events.Count;
            r.Key(ShortcutBinding.Fn, true); r.Key(0xA5, true); r.Key(0xA5, false); r.Key(ShortcutBinding.Fn, false); r.Pump();
            report.Check(r.Events.Skip(count).Select(e => e.Kind).SequenceEqual([ShortcutActivationKind.Pressed,
                ShortcutActivationKind.Confirmed, ShortcutActivationKind.Released]), "fresh Fn tap works after tap interruption");
        }
        ShortcutHoldContract.Run((ok, name) => report.Check(ok, name), binding => new Rig(binding), 20);
        foreach (bool hold in new[] { false, true })
        foreach (int notice in new[] { 1, 2, 3 })
        using (var r = new Rig("33"))
        {
            r.Key(33, true); r.Clock.Advance(hold ? 300 : 100); r.Pump();
            r.Notice(notice); r.Pump();
            report.Check(hold ? r.Events.Last() is { Kind: ShortcutActivationKind.Released, Held: true }
                : r.Events is [{ Kind: ShortcutActivationKind.Confirmed }], "tap notice finishes known hold and preserves short toggle recording");
            int count = r.Events.Count; r.Clock.Advance(500); r.Pump();
            report.Check(r.Key(33, true) && r.Key(33, false), "tap notice retains swallowing until a subsequent physical up"); r.Pump();
            report.Check(r.Events.Count == count, "tap notice consumes old timer and terminal event exactly once");
            r.Key(33, true); r.Key(33, false); r.Pump();
            report.Check(r.Events.Count == count + 2, "a fresh tap works after interrupted primary receives up");
        }
    }
}
