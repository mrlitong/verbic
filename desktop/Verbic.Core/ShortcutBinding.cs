namespace Verbic;

// Keys are Windows virtual-key codes on every platform: they are the persisted format
// in settings and backups (for example "17+18+32"). Fn uses the mac-only value 0x100.
public sealed record ShortcutBinding(int[] Keys)
{
    public const int Fn = 0x100;
    public static ShortcutBinding Default => new([0x11, 0x12, 0x20]);
    // macOS defaults to a lone Page Up (press to start, press again to finish); Windows keeps Ctrl+Alt+Space.
    public static ShortcutBinding PlatformDefault => OperatingSystem.IsMacOS() ? new([0x21]) : Default;
    // The settings value for a fresh install; Windows keeps its historical alias.
    public static string DefaultSetting => OperatingSystem.IsMacOS() ? PlatformDefault.Encoded : "CtrlAltSpace";
    // Keys allowed on their own: F1–F24 and Page Up / Page Down, which never type characters.
    public static bool AllowedAlone(int key) => key is >= 0x70 and <= 0x87 or 0x21 or 0x22;
    public bool ModifierOnly => Keys.All(IsModifier);
    public string Encoded => string.Join("+", Keys);
    public string Label => string.Join(" + ", Keys.Select(Name));
    public uint Modifiers => Keys.Where(IsModifier).Aggregate(0u, (flags, key) => flags | Flag(key));
    public uint Primary => (uint)Keys.FirstOrDefault(k => !IsModifier(k));
    public static ShortcutBinding Parse(string value)
    {
        if (value == "CtrlAltSpace") return Default;
        if (value == "CtrlShiftSpace") return new([0x11, 0x10, 0x20]);
        try { var result = new ShortcutBinding(value.Split('+').Select(int.Parse).ToArray()); return result.Error is null ? result : PlatformDefault; }
        catch (Exception e) when (e is FormatException or OverflowException) { return PlatformDefault; }
    }
    public static ShortcutBinding FromKeys(IEnumerable<int> keys)
    {
        int[] all = keys.Distinct().ToArray();
        if (OperatingSystem.IsMacOS() && all.Any(k => k != Fn && !IsModifier(k))) all = all.Where(k => k != Fn).ToArray();
        // Standard combinations accept either side; modifier-only gestures retain their side.
        if (all.Any(k => !IsModifier(k))) all = all.Select(k => IsModifier(k) ? Generic(k) : k).Distinct().ToArray();
        return new(all.OrderBy(k => k == Fn ? -1 : IsModifier(k) ? (Flag(k) == 2 ? 0 : Flag(k) == 1 ? 1 : Flag(k) == 4 ? 2 : 3) : 4).ThenBy(k => k).ToArray());
    }
    public string? Error
    {
        get
        {
            if (Keys.Length == 0 || Keys.Any(k => k <= 0 || (k > 0xFE && !(OperatingSystem.IsMacOS() && k == Fn)))) return L10n.Get("ShortcutBinding.PressKeys");
            if (Keys.Contains(Fn) && Keys.Length == 1) return L10n.Get("ShortcutBinding.FnAlone");
            if (Keys.Contains(Fn) && !ModifierOnly) return L10n.Get("ShortcutBinding.CombinationHint");
            if (Keys.Contains(0x1B)) return L10n.Get("ShortcutBinding.EscapeReserved");
            if (Keys.Count(k => !IsModifier(k)) > 1) return L10n.Get("ShortcutBinding.CombinationHint");
            if (!OperatingSystem.IsMacOS() && ModifierOnly && Keys.Any(k => Flag(k) == 8)) return L10n.Get("ShortcutBinding.WindowsKeyReserved");
            if (Keys.Length == 1 && !ModifierOnly && !AllowedAlone(Keys[0])) return L10n.Get(OperatingSystem.IsMacOS() ? "ShortcutBinding.MacSingleKeyHint" : "ShortcutBinding.SingleKeyHint");
            return null;
        }
    }
    public bool Accepts(int key) => Keys.Any(k => k == key || (k is 0x10 or 0x11 or 0x12 && Generic(key) == k));
    public bool Matches(HashSet<int> pressed) => pressed.Count == Keys.Length && Keys.All(k => pressed.Any(p => p == k || (k is 0x10 or 0x11 or 0x12 && Generic(p) == k)));
    public static bool IsModifier(int key) => Flag(key) != 0;
    public static uint Flag(int key) => key switch { Fn when OperatingSystem.IsMacOS() => 16, 0x10 or 0xA0 or 0xA1 => 4, 0x11 or 0xA2 or 0xA3 => 2, 0x12 or 0xA4 or 0xA5 => 1, 0x5B or 0x5C => 8, _ => 0 };
    public static int Generic(int key) => Flag(key) switch { 1 => 0x12, 2 => 0x11, 4 => 0x10, 8 => 0x5B, _ => key };
    static string Name(int key) => OperatingSystem.IsMacOS() ? key switch
    {
        Fn => "Fn", 0x11 => "Control", 0x12 => "Option",
        0xA2 => L10n.Get("ShortcutBinding.LeftControl"), 0xA3 => L10n.Get("ShortcutBinding.RightControl"),
        0xA4 => L10n.Get("ShortcutBinding.LeftOption"), 0xA5 => L10n.Get("ShortcutBinding.RightOption"),
        0xA0 => L10n.Get("ShortcutBinding.LeftShift"), 0xA1 => L10n.Get("ShortcutBinding.RightShift"),
        _ => CommonName(key),
    } : CommonName(key);
    static string CommonName(int key) => key switch
    {
        0x11 => "Ctrl", 0x12 => "Alt", 0x10 => "Shift", 0x5B => OperatingSystem.IsMacOS() ? L10n.Get("ShortcutBinding.LeftCommand") : "Win", 0x5C => OperatingSystem.IsMacOS() ? L10n.Get("ShortcutBinding.RightCommand") : "Win", 0x20 => "Space",
        0xA2 => "Left Ctrl", 0xA3 => "Right Ctrl", 0xA4 => "Left Alt", 0xA5 => "Right Alt", 0xA0 => "Left Shift", 0xA1 => "Right Shift",
        _ => VirtualKeyNames.Get(key),
    };
}

// A modifier tap completes only on release and only if no unrelated key joined it.
internal sealed class ModifierGesture(ShortcutBinding binding)
{
    readonly HashSet<int> pressed = [];
    bool armed, invalid;
    internal bool IsCandidate => armed && !invalid;
    internal bool IsHolding => IsCandidate && binding.Matches(pressed);
    public bool HasPressedKeys => pressed.Count != 0;
    public void Reset(IEnumerable<int> held)
    {
        pressed.Clear(); pressed.UnionWith(held);
        armed = false; invalid = pressed.Count != 0;
    }
    // Repair missing releases without treating a repaired state as a completed tap.
    // The current key-up is excluded: GetAsyncKeyState still describes its prior state
    // while a low-level hook is processing the event.
    public bool Reconcile(Func<int, bool> isDown, int eventKey = 0)
    {
        if (pressed.RemoveWhere(key => key != eventKey && !isDown(key)) == 0) return false;
        armed = false; invalid = pressed.Count != 0;
        return true;
    }
    public bool MaskAltRelease(int key) => ShortcutBinding.Flag(key) == 1 && armed && !invalid;
    public bool Feed(int key, bool down)
    {
        if (down)
        {
            if (pressed.Count == 0) { armed = false; invalid = false; }
            if (!pressed.Add(key)) return false;
            if (!binding.Accepts(key)) invalid = true;
            if (binding.Matches(pressed)) armed = true;
            return false;
        }
        if (!pressed.Remove(key) || pressed.Count != 0) return false;
        bool fire = armed && !invalid; armed = invalid = false; return fire;
    }
}
