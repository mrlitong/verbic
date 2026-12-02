namespace Verbic;

sealed class KeyMapChecks : ISelfTestSuite
{
    public string Name => "keymap";

    public void Run(Report report)
    {
        (int KeyCode, int Vk, string Name)[] expected =
        [
            (0x00, 0x41, "A"), (0x06, 0x5A, "Z"), (0x0C, 0x51, "Q"), (0x1D, 0x30, "0"), (0x12, 0x31, "1"), (0x19, 0x39, "9"),
            (0x31, 0x20, "Space"), (0x24, 0x0D, "Return"), (0x4C, 0x0D, "keypad Enter"), (0x30, 0x09, "Tab"),
            (0x35, 0x1B, "Escape"), (0x33, 0x08, "Delete (Backspace)"), (0x75, 0x2E, "Forward Delete"), (0x72, 0x2D, "Help as Insert"),
            (0x73, 0x24, "Home"), (0x77, 0x23, "End"), (0x74, 0x21, "Page Up"), (0x79, 0x22, "Page Down"),
            (0x7B, 0x25, "Left"), (0x7E, 0x26, "Up"), (0x7C, 0x27, "Right"), (0x7D, 0x28, "Down"),
            (0x7A, 0x70, "F1"), (0x6F, 0x7B, "F12"), (0x69, 0x7C, "F13"), (0x5A, 0x83, "F20"),
            (0x37, 0x5B, "Left Command as LWin"), (0x36, 0x5C, "Right Command as RWin"),
            (0x3A, 0xA4, "Left Option as LAlt"), (0x3D, 0xA5, "Right Option as RAlt"),
            (0x3B, 0xA2, "Left Control"), (0x3E, 0xA3, "Right Control"), (0x38, 0xA0, "Left Shift"), (0x3C, 0xA1, "Right Shift"),
            (0x39, 0x14, "Caps Lock"), (0x29, 0xBA, "Semicolon"), (0x18, 0xBB, "Equal"), (0x2B, 0xBC, "Comma"), (0x1B, 0xBD, "Minus"),
            (0x2F, 0xBE, "Period"), (0x2C, 0xBF, "Slash"), (0x32, 0xC0, "Grave"), (0x21, 0xDB, "Left Bracket"), (0x2A, 0xDC, "Backslash"),
            (0x1E, 0xDD, "Right Bracket"), (0x27, 0xDE, "Quote"), (0x52, 0x60, "Keypad 0"), (0x5C, 0x69, "Keypad 9"),
            (0x43, 0x6A, "Keypad Multiply"), (0x45, 0x6B, "Keypad Plus"), (0x4E, 0x6D, "Keypad Minus"), (0x41, 0x6E, "Keypad Decimal"),
            (0x4B, 0x6F, "Keypad Divide"),
            (0x3F, ShortcutBinding.Fn, "Fn has a mac-only key value"), (0x51, 0, "keypad Equals has no Windows key"), (0x66, 0, "JIS Eisu has no mapping"), (0x7F, 0, "unknown code"), (-1, 0, "negative code"),
        ];
        var wrong = expected.Where(e => MacKeyMap.ToVirtualKey(e.KeyCode) != e.Vk).Select(e => e.Name).ToArray();
        report.Check(wrong.Length == 0, $"{expected.Length} representative key codes map to the expected virtual keys", string.Join(", ", wrong));

        var values = MacKeyMap.Entries.Values.ToHashSet();
        report.Check(Enumerable.Range(0x41, 26).All(values.Contains) && Enumerable.Range(0x30, 10).All(values.Contains), "every letter and digit is mapped");
        report.Check(Enumerable.Range(0x70, 20).All(values.Contains), "F1 to F20 are mapped");
        report.Check(Enumerable.Range(0x60, 10).All(values.Contains), "every keypad digit is mapped");
        report.Check(MacKeyMap.Entries.Values.All(vk => vk != 0), "the table stores no explicit zero entries");

        var shared = MacKeyMap.Entries.GroupBy(p => p.Value).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        report.Check(shared.SequenceEqual([0x0D]), "only Return and keypad Enter share a virtual key", string.Join(", ", shared.Select(v => $"0x{v:X2}")));

        var roundTrip = MacKeyMap.Entries.Where(p => !MacKeyMap.ToKeyCodes(p.Value).Contains(p.Key)
            || MacKeyMap.ToVirtualKey(MacKeyMap.ToKeyCode(p.Value)) != p.Value).Select(p => $"0x{p.Key:X2}").ToArray();
        report.Check(roundTrip.Length == 0, "forward and reverse mappings agree for every key code", string.Join(", ", roundTrip));
        report.Check(MacKeyMap.ToKeyCode(0x0D) == 0x24 && MacKeyMap.ToKeyCodes(0x0D).SequenceEqual([0x24, 0x4C]), "VK_RETURN queries the main Return key first, then keypad Enter");
        report.Check(MacKeyMap.ToKeyCodes(0x10).SequenceEqual([0x38, 0x3C]) && MacKeyMap.ToKeyCodes(0x11).SequenceEqual([0x3B, 0x3E])
            && MacKeyMap.ToKeyCodes(0x12).SequenceEqual([0x3A, 0x3D]), "generic Shift, Ctrl and Alt query either side");
        report.Check(MacKeyMap.ToKeyCode(0x5B) == 0x37 && MacKeyMap.ToKeyCode(0x5C) == 0x36, "Win keys query the Command keys");
        report.Check(MacKeyMap.ToKeyCode(0x90) == -1 && MacKeyMap.ToKeyCodes(0x90).Count == 0, "virtual keys without a Mac key report none");

        var unnamed = MacKeyMap.Entries.Values.Distinct().Where(vk => new ShortcutBinding([vk]).Label == "None").Select(vk => $"0x{vk:X2}").ToArray();
        report.Check(unnamed.Length == 0, "every mapped virtual key has a shortcut label", string.Join(", ", unnamed));

        // ⌃⌥Space recorded on a Mac must persist exactly like the Windows default.
        var recorded = ShortcutBinding.FromKeys([MacKeyMap.ToVirtualKey(0x3B), MacKeyMap.ToVirtualKey(0x3A), MacKeyMap.ToVirtualKey(0x31)]);
        report.Check(recorded.Encoded == ShortcutBinding.Default.Encoded, "Control+Option+Space records as the default shortcut", recorded.Encoded);
        report.Check(new ShortcutBinding([MacKeyMap.ToVirtualKey(0x36)]).Error is null, "a lone Command key is accepted on macOS");

        var gesture = new ModifierGesture(new ShortcutBinding([MacKeyMap.ToVirtualKey(0x3D)]));
        bool pressFired = gesture.Feed(MacKeyMap.ToVirtualKey(0x3D), true);
        bool releaseFired = gesture.Feed(MacKeyMap.ToVirtualKey(0x3D), false);
        report.Check(!pressFired && releaseFired, "a Right Option tap completes the Core modifier gesture");
    }
}
