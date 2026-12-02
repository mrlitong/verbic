using Verbic;

int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine("PASS " + name); checks++;
}
Exception Fail(Action action)
{
    try { action(); }
    catch (Exception error) { return error; }
    throw new Exception("Expected save failure");
}

// All credential operations are in memory; no real user credential is accessed.
foreach (string? original in new string?[] { "saved-key", null })
{
    string? credential = original;
    var writes = new List<string?>();
    var failure = new IOException("settings file is not writable");
    Exception error = Fail(() => Settings.SaveWithKey("  replacement-key\r\n", () =>
    {
        Check(credential == "replacement-key", "new credential is normalized before persisting settings");
        throw failure;
    }, () => credential, value => { writes.Add(value); credential = value; }));
    Check(ReferenceEquals(error, failure), "original settings failure is reported");
    Check(credential == original && writes.SequenceEqual(new[] { "replacement-key", original }),
        original is null ? "first-time save failure removes the new credential" : "save failure restores the old credential");

    bool persisted = false;
    Settings.SaveWithKey("  replacement-key\t", () => persisted = true, () => credential, value => credential = value);
    Check(persisted && credential == "replacement-key", "successful save retains the normalized new credential");
}

foreach (string? input in new string?[] { null, "", " \t\r\n" })
{
    bool persisted = false;
    Settings.SaveWithKey(input, () => persisted = true,
        () => throw new Exception("blank input must not read credentials"),
        _ => throw new Exception("blank input must not write credentials"));
    Check(persisted, "blank input saves settings without touching credentials");
}

bool settingsWritten = false;
var readError = new IOException("credential read failed");
Check(ReferenceEquals(Fail(() => Settings.SaveWithKey("new-key", () => settingsWritten = true,
    () => throw readError, _ => throw new Exception("must not write after failed read"))), readError)
    && !settingsWritten, "credential read failure prevents any save");
var writeError = new IOException("credential write failed");
Check(ReferenceEquals(Fail(() => Settings.SaveWithKey("new-key", () => settingsWritten = true,
    () => "old-key", _ => throw writeError)), writeError)
    && !settingsWritten, "credential write failure does not persist settings");

var settingsError = new IOException("settings write failed");
var restoreError = new IOException("credential restore failed");
int writeCount = 0;
Exception rollbackFailure = Fail(() => Settings.SaveWithKey("new-key", () => throw settingsError,
    () => "old-key", _ => { if (++writeCount == 2) throw restoreError; }));
Check(rollbackFailure is AggregateException aggregate
    && aggregate.InnerExceptions.SequenceEqual(new Exception[] { settingsError, restoreError })
    && aggregate.Message.Contains("无法恢复原密钥"), "rollback failure is reported with both causes");

var legacy = System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"Polish\":false}")!;
Check(!legacy.Polish && !legacy.ContextEnhancement, "legacy settings retain polish and default context off");
Check(!legacy.LowerOtherAudio && !new Settings().LowerOtherAudio, "old and fresh settings leave other audio unchanged by default");
Check(legacy.RecordingSounds && new Settings().RecordingSounds, "old and fresh settings enable recording sounds");
legacy.RecordingSounds = false;
legacy.LowerOtherAudio = true;
legacy.ContextEnhancement = true;
var restored = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(legacy))!;
Check(restored.ContextEnhancement && !restored.Polish, "both model options round-trip independently");
Check(!restored.RecordingSounds, "disabled recording sounds survive settings serialization");
Check(restored.LowerOtherAudio, "the other-audio preference survives settings serialization");
Check(legacy.Theme == AppearanceMode.System, "settings without appearance default to system");
foreach (var theme in Enum.GetValues<AppearanceMode>())
{
    var config = new Settings { Theme = theme };
    Check(System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(config))!.Theme == theme,
        $"{theme} appearance survives settings reload");
}
// Page Up / Page Down may stand alone (macOS defaults to Page Up); other single keys still need a modifier.
Check(new ShortcutBinding([0x21]).Error is null && new ShortcutBinding([0x22]).Error is null, "page up and page down are valid alone");
Check(new ShortcutBinding([0x24]).Error is not null && new ShortcutBinding([0x41]).Error is not null, "home and letters still need a modifier");
Check(ShortcutBinding.Parse("33").Encoded == "33" && ShortcutBinding.Parse("CtrlAltSpace").Encoded == "17+18+32", "page up and the legacy alias both parse");
// WPF Diagnostics.cs:37 and :40 (the --test-shortcuts entry removed in convergence stage 3).
Check(ShortcutBinding.Parse("CtrlShiftSpace").Encoded == "17+16+32" && ShortcutBinding.Parse("CtrlShiftSpace").Label == (OperatingSystem.IsMacOS() ? "Control + Shift + Space" : "Ctrl + Shift + Space"),
    "the legacy Ctrl+Shift+Space alias parses and uses the platform label");
Check(ShortcutBinding.FromKeys([0x1B]).Error == L10n.Get("ShortcutBinding.EscapeReserved") && ShortcutBinding.FromKeys([0x41]).Error is not null,
    "Escape is reserved for cancelling and a letter cannot be the shortcut alone");
Check(ShortcutBinding.Parse("nonsense").Encoded == ShortcutBinding.PlatformDefault.Encoded, "invalid shortcuts fall back to the platform default");
Check(new Settings().Shortcut == ShortcutBinding.DefaultSetting && ShortcutBinding.Parse(ShortcutBinding.DefaultSetting).Error is null, "fresh settings use a valid platform default");
Check(OperatingSystem.IsMacOS() ? ShortcutBinding.PlatformDefault.Encoded == "33" : ShortcutBinding.PlatformDefault.Encoded == "17+18+32", "platform default is Page Up on macOS and Ctrl+Alt+Space elsewhere");
UpdateChecks.Run(Check);
Console.WriteLine($"{checks} checks passed.");
