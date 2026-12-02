namespace Verbic;

internal interface IShortcutRig : IDisposable
{
    ShortcutClock Clock { get; }
    List<ShortcutActivation> Events { get; }
    HashSet<int> Down { get; }
    bool Key(int vk, bool down);
    void Pump();
    void Suspend();
    void SessionReset();
    void SessionChange(bool sleep, bool inactive);
    List<int> InactiveAt { get; }
    void EnableCancel();
    int Cancels { get; }
    void Repair();
}

internal static class ShortcutHoldContract
{
    internal static void Run(Action<bool, string> check, Func<string, IShortcutRig> create, int lastFunction)
    {
        foreach (bool sleep in new[] { false, true })
        using (var r = create("33"))
        {
            r.Key(33, true); r.Clock.Advance(300); r.Pump();
            int beforeReset = r.Events.Count;
            r.SessionChange(sleep, inactive: true); r.Pump();
            r.SessionChange(sleep, inactive: false); r.Pump();
            check(r.InactiveAt.SequenceEqual([beforeReset]) && r.Events.Last().Kind == ShortcutActivationKind.Cancelled,
                "lock/suspend requests finish before held gesture reset, unlock/resume does not request it");
        }
        foreach (int key in Enumerable.Range(0x70, lastFunction).Concat([0x21, 0x22]))
        foreach (int ms in new[] { 299, 300, 301 })
        using (var r = create(key.ToString()))
        {
            check(r.Key(key, true), $"{key}/{ms}: primary down swallowed"); r.Pump();
            check(r.Events is [{ Kind: ShortcutActivationKind.Confirmed }], "primary confirms immediately");
            r.Clock.Advance(ms, fire: ms != 301); r.Pump();
            check(r.Key(key, true) && r.Key(key, false), "repeat and release stay swallowed"); r.Pump();
            check(r.Events.Count(a => a.Kind == ShortcutActivationKind.Confirmed) == 1
                && r.Events.Last() is { Kind: ShortcutActivationKind.Released } release && release.Held == (ms >= 300)
                && r.Events.All(a => a.Id == r.Events[0].Id), "boundary and delayed timer produce one correctly classified gesture");
        }
        foreach (int ms in new[] { 299, 300, 301 })
        using (var r = create("163+161"))
        {
            r.Key(163, true); r.Clock.Advance(100); r.Key(161, true); r.Pump();
            check(r.Events is [{ Kind: ShortcutActivationKind.Pressed }], "all modifiers establish the hold origin");
            r.Clock.Advance(ms, fire: ms != 301); r.Pump();
            r.Key(163, false); r.Pump();
            check(ms < 300 ? r.Events.Count == 1 : r.Events.Last().Kind == ShortcutActivationKind.Released,
                "short multi-modifier tap waits for all up; long hold ends on first up");
            r.Clock.Advance(100); r.Key(161, false); r.Pump();
            check(r.Events.Count(a => a.Kind == ShortcutActivationKind.Confirmed) == 1
                && r.Events.Last().Held == (ms >= 300), "staggered release never changes short/long classification");
        }
        foreach (int ms in new[] { 100, 300, 301 })
        using (var r = create("163"))
        {
            r.Key(163, true); r.Clock.Advance(ms, fire: ms != 301); r.Pump();
            check(!r.Key(0x41, true), "ordinary modifier combination passes through"); r.Pump();
            check(r.Events.Last() is { Kind: ShortcutActivationKind.Cancelled } a && a.Held == (ms >= 300),
                "contamination distinguishes hidden candidate from confirmed hold");
            int count = r.Events.Count; r.Key(0x41, false); r.Key(163, false); r.Clock.Advance(500); r.Pump();
            check(r.Events.Count == count, "contaminated gesture cannot confirm on later release or timer");
        }
        foreach (bool hold in new[] { false, true })
        using (var r = create("163"))
        {
            r.Key(163, true); r.Clock.Advance(hold ? 300 : 100); r.Pump();
            r.Down.Clear(); r.Repair(); r.Pump();
            check(r.Events.Last().Kind == (hold ? ShortcutActivationKind.Released : ShortcutActivationKind.Cancelled)
                && r.Events.Last().Held == hold, "unswallowed modifier repair cancels a candidate but finishes an established hold");
            int count = r.Events.Count; r.Key(163, false); r.Clock.Advance(500); r.Pump();
            check(r.Events.Count == count, "late modifier key-up after repair cannot restart or stop again");
        }
        foreach (bool combination in new[] { false, true })
        using (var r = create(combination ? "17+18+32" : "33"))
        {
            if (combination) { r.Key(162, true); r.Key(164, true); }
            int primary = combination ? 32 : 33;
            check(r.Key(primary, true) && !r.Down.Contains(primary), "swallowed primary is absent from polled session state"); r.Pump();
            r.Clock.Advance(250); r.Repair(); r.Pump();
            check(r.Events is [{ Kind: ShortcutActivationKind.Confirmed }], "maintenance cannot repair a swallowed primary before hold confirmation");
            r.Clock.Advance(50); r.Pump();
            check(r.Events is [{ Kind: ShortcutActivationKind.Confirmed }, { Kind: ShortcutActivationKind.Held }],
                "300ms timer confirms hold even though session state reports the swallowed key up");
            r.Clock.Advance(200); r.Repair(); r.Pump();
            check(r.Key(primary, true) && r.Key(primary, true), "automatic repeats remain swallowed after maintenance"); r.Pump();
            check(r.Events.Count == 2 && !r.Down.Contains(primary), "repeats neither re-trigger nor populate session key state");
            check(r.Key(primary, false), "physical primary release stays swallowed"); r.Pump();
            check(r.Events.Last() is { Kind: ShortcutActivationKind.Released, Held: true } && r.Events.Count == 3,
                "physical up finishes exactly the original held gesture");
        }
        using (var r = create("17+18+32"))
        {
            r.Key(162, true); r.Key(164, true); r.Key(160, true);
            check(!r.Key(32, true), "extra modifier does not match"); r.Key(32, false); r.Key(160, false);
            check(r.Key(32, true), "exact combination matches"); r.Pump(); r.EnableCancel();
            check(r.Key(27, true) && r.Key(27, true) && r.Key(27, false), "Escape down/repeat/up are swallowed while primary held"); r.Pump();
            check(r.Cancels == 1, "Escape with bound modifiers cancels once");
            int count = r.Events.Count; check(r.Key(32, false), "primary release stays swallowed after Escape"); r.Pump();
            check(r.Events.Count == count, "Escape consumes primary gesture before its release");
        }
        using (var r = create("33"))
        {
            r.Key(33, true); r.Clock.Advance(300); r.Pump(); r.Suspend(); r.Pump();
            check(r.Events.Last() is { Kind: ShortcutActivationKind.Cancelled, Held: true }, "suspension cancels an established hold");
            check(r.Key(33, true) && r.Key(33, false), "suspension preserves swallowing until physical up"); r.Pump();
        }
        using (var r = create("33"))
        {
            r.Down.Add(33);
            check(!r.Key(33, true), "an already held primary cannot activate from autorepeat after binding or reset");
            r.Key(33, false); r.Key(33, true); r.Clock.Advance(300); r.Pump();
            r.SessionReset(); r.Pump();
            check(r.Events.Last() is { Kind: ShortcutActivationKind.Cancelled, Held: true }, "session interruption cancels the held gesture");
            int count = r.Events.Count;
            check(r.Key(33, true) && r.Key(33, false), "session reset retains repeat/release swallowing for a physically held key"); r.Pump();
            check(r.Events.Count == count, "session reset cannot restart from the old held primary");
        }
    }
}
