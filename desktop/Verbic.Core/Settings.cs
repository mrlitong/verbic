using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Verbic;

[JsonConverter(typeof(JsonStringEnumConverter<AppearanceMode>))]
public enum AppearanceMode { System, Light, Dark }

public sealed record Settings
{
    public AppearanceMode Theme { get; set; } = AppearanceMode.System;
    public string Language { get; set; } = "zh-Hans";
    public string? MicrophoneId { get; set; }
    public bool AutomaticUpdates { get; set; } = true;
    public bool ContextEnhancement { get; set; }
    public bool StreamingOutput { get; set; }
    public bool LowerOtherAudio { get; set; }
    public bool RecordingSounds { get; set; } = true;
    public bool Polish { get; set; } = true;
    public string Shortcut { get; set; } = ShortcutBinding.DefaultSetting;
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Verbic");
    public static Settings Load()
    {
        var path = Path.Combine(Folder, "settings.json");
        // One-time migration from the preview's original application identity.
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Koupen");
        if (!File.Exists(path) && File.Exists(Path.Combine(legacy, "settings.json")))
        {
            var migrated = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(legacy, "settings.json"))) ?? new();
            Directory.CreateDirectory(Folder);
            migrated.Save();
            return migrated;
        }
        if (!File.Exists(path)) return new();
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new(); }
        catch (JsonException error) { LocalDiagnostics.Record(Folder, DiagnosticEvent.FailureEvent(DiagnosticArea.Settings, error)); return new(); }
    }
    public void Save()
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, "settings.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
        File.Move(path + ".tmp", path, true);
    }

    public void Save(string? apiKey, IKeyStore keys) => SaveWithKey(apiKey, Save, () => keys.Load(throwOnError: true), keys.Save);

    // Keep credentials and settings together. The callbacks also allow failure checks
    // without replacing the user's real platform credential.
    internal static void SaveWithKey(string? apiKey, Action saveSettings, Func<string?> readKey, Action<string?> writeKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) { saveSettings(); return; }
        string? previousKey = readKey();
        writeKey(apiKey.Trim());
        try { saveSettings(); }
        catch (Exception error)
        {
            try { writeKey(previousKey); }
            catch (Exception rollbackError)
            {
                throw new AggregateException(L10n.Get("Settings.KeyRollbackFailed"), error, rollbackError);
            }
            throw;
        }
    }
}

// Platform credential storage. Load returns null for an absent key; with throwOnError,
// a failed read throws instead so a rollback snapshot is never mistaken for absence.
// Save(null) deletes the stored key and treats an already absent key as success.
public interface IKeyStore
{
    string? Load(bool throwOnError = false);
    void Save(string? key);
}
