using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Verbic;

public sealed record BackupData
{
    public required int Version { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required Settings Settings { get; init; }
    public required string[] Words { get; init; }
    public required int RetentionDays { get; init; }
    public required List<HistoryEntry> Entries { get; init; }
    public required Dictionary<Guid, byte[]> Audio { get; init; }
}

// A password-protected, versioned data document. No credentials, logs or application files.
public static class BackupStore
{
    const int MaxBytes = 128 * 1024 * 1024;
    const int HeaderBytes = 8 + 16 + 12 + 16;
    static readonly byte[] Magic = Encoding.ASCII.GetBytes("VERBIC01");
    static readonly string[] DataNames = ["settings.json", "dictionary.json", "history"];
    static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static BackupData Capture(Settings settings, VocabularyStore vocabulary, HistoryStore history, bool includeAudio)
    {
        history.RequireAvailable();
        var entries = history.Entries.Where(e => IsRetained(e, history.RetentionDays)).ToList();
        var audio = new Dictionary<Guid, byte[]>();
        long bytes = 0;
        if (includeAudio)
            foreach (var entry in entries.Where(history.CanRetry))
            {
                var pcm = history.ReadAudio(entry.Id);
                bytes += pcm.Length;
                if (bytes > MaxBytes / 2) throw new InvalidDataException(L10n.Get("BackupStore.AudioTooLarge"));
                audio.Add(entry.Id, pcm);
            }
        return new()
        {
            Version = 1, CreatedAt = DateTimeOffset.UtcNow,
            Settings = settings with { },
            Words = vocabulary.Words.ToArray(), RetentionDays = history.RetentionDays, Entries = entries, Audio = audio
        };
    }

    public static void Export(string path, string password, BackupData data)
    {
        if (password.Length < 8) throw new InvalidDataException(L10n.Get("BackupStore.PasswordTooShort"));
        Validate(data);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(data, Json);
        byte[]? key = null;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (plain.Length > MaxBytes - HeaderBytes) throw new InvalidDataException(L10n.Get("BackupStore.BackupTooLarge"));
            byte[] output = new byte[HeaderBytes + plain.Length];
            Magic.CopyTo(output, 0);
            RandomNumberGenerator.Fill(output.AsSpan(8, 16));
            RandomNumberGenerator.Fill(output.AsSpan(24, 12));
            key = DeriveKey(password, output.AsSpan(8, 16));
            using (var aes = new AesGcm(key, 16))
                aes.Encrypt(output.AsSpan(24, 12), plain, output.AsSpan(HeaderBytes), output.AsSpan(36, 16), output.AsSpan(0, 36));
            File.WriteAllBytes(temp, output);
            File.Move(temp, path, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static BackupData Read(string path, string password)
    {
        using var input = File.OpenRead(path);
        if (input.Length <= HeaderBytes || input.Length > MaxBytes) throw new InvalidDataException(L10n.Get("BackupStore.InvalidSize"));
        byte[] file = new byte[(int)input.Length]; input.ReadExactly(file);
        if (!file.AsSpan(0, 8).SequenceEqual(Magic)) throw new InvalidDataException(L10n.Get("BackupStore.UnsupportedFile"));
        byte[] plain = new byte[file.Length - HeaderBytes];
        byte[] key = DeriveKey(password, file.AsSpan(8, 16));
        try
        {
            using (var aes = new AesGcm(key, 16))
                aes.Decrypt(file.AsSpan(24, 12), file.AsSpan(HeaderBytes), file.AsSpan(36, 16), plain, file.AsSpan(0, 36));
            var data = JsonSerializer.Deserialize<BackupData>(plain, Json) ?? throw new InvalidDataException(L10n.Get("BackupStore.EmptyBackup"));
            Validate(data, restoring: true);
            return Retained(data);
        }
        catch (AuthenticationTagMismatchException error) { throw new InvalidDataException(L10n.Get("BackupStore.WrongPassword"), error); }
        catch (JsonException error) { throw new InvalidDataException(L10n.Get("BackupStore.InvalidFormat"), error); }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(key); }
    }

    static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt)
        => Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32);

    static bool IsRetained(HistoryEntry entry, int days)
        => days != 0 && (days < 0 || entry.CreatedAt > DateTimeOffset.UtcNow.AddDays(-days));

    static BackupData Retained(BackupData data)
    {
        var entries = data.Entries.Where(e => IsRetained(e, data.RetentionDays)).ToList();
        var ids = entries.Select(e => e.Id).ToHashSet();
        return data with { Entries = entries, Audio = data.Audio.Where(a => ids.Contains(a.Key)).ToDictionary() };
    }

    // A Mac capture writes Fn first, followed by the distinct, sided modifiers.
    internal static bool KeepLocalShortcut(string? shortcut)
    {
        if (!OperatingSystem.IsWindows() || shortcut is null) return false;
        var parts = shortcut.Split('+');
        if (parts.Length < 2 || parts[0] != ShortcutBinding.Fn.ToString()) return false;
        var keys = new HashSet<int>();
        foreach (string part in parts.Skip(1))
        {
            if (!int.TryParse(part, out int key) || key.ToString() != part
                || key is not (0x5B or 0x5C or >= 0xA0 and <= 0xA5) || !keys.Add(key)) return false;
        }
        return true;
    }

    static void Validate(BackupData data, bool restoring = false)
    {
        if (data.Version != 1) throw new InvalidDataException(L10n.Get("BackupStore.UnsupportedVersion"));
        if (data.CreatedAt == default || data.Settings is null || data.Words is null || data.Entries is null || data.Audio is null)
            throw new InvalidDataException(L10n.Get("BackupStore.MissingData"));
        string shortcut = data.Settings.Shortcut;
        if (string.IsNullOrEmpty(shortcut) || (shortcut is not ("CtrlAltSpace" or "CtrlShiftSpace") && ShortcutBinding.Parse(shortcut).Encoded != shortcut
            && !(restoring && KeepLocalShortcut(shortcut))))
            throw new InvalidDataException(L10n.Get("BackupStore.InvalidShortcut"));
        if (data.Words.Any(w => w is null) || VocabularyStore.ValidatedWords(data.Words).Length != data.Words.Length)
            throw new InvalidDataException(L10n.Get("BackupStore.InvalidDictionary"));
        HistoryStore.ValidateDocument(data.RetentionDays, data.Entries);
        if (data.Entries.Any(e => e.CreatedAt == default || e.Status == HistoryStatus.Processing))
            throw new InvalidDataException(L10n.Get("BackupStore.InvalidHistory"));
        foreach (var (id, audio) in data.Audio)
            if (audio is null || audio.Length == 0 || audio.Length % 2 != 0 || !data.Entries.Any(e => e.Id == id && e.Status == HistoryStatus.Failed))
                throw new InvalidDataException(L10n.Get("BackupStore.AudioMismatch"));
    }

    // Validate and stage everything before touching live data. The journal permits rollback after a crash.
    public static string Restore(string root, BackupData data, BackupData current, string password, IReadOnlyCollection<string> microphoneIds)
    {
        Validate(data, restoring: true);
        data = Retained(data);
        data = data with { Settings = data.Settings with
        {
            Shortcut = KeepLocalShortcut(data.Settings.Shortcut) ? current.Settings.Shortcut : data.Settings.Shortcut,
            Language = L10n.ResolveLanguage(data.Settings.Language),
            MicrophoneId = data.Settings.MicrophoneId is { } id && microphoneIds.Contains(id) ? id : null
        } };
        Directory.CreateDirectory(root);
        RecoverInterruptedRestore(root);
        string stage = Path.Combine(root, ".restore");
        if (Directory.Exists(stage)) Directory.Delete(stage, true);
        Directory.CreateDirectory(stage);
        string next = Path.Combine(stage, "new"), old = Path.Combine(stage, "old");
        string rollback = Path.Combine(root, "backups", $"before-restore-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.verbicbackup");
        try
        {
            Directory.CreateDirectory(next); Directory.CreateDirectory(old);
            File.WriteAllText(Path.Combine(next, "settings.json"), JsonSerializer.Serialize(data.Settings));
            File.WriteAllText(Path.Combine(next, "dictionary.json"), JsonSerializer.Serialize(data.Words));
            string history = Path.Combine(next, "history"); Directory.CreateDirectory(history);
            File.WriteAllText(Path.Combine(history, "history.json"), JsonSerializer.Serialize(new { data.RetentionDays, data.Entries }, Json));
            foreach (var (audioId, pcm) in data.Audio) File.WriteAllBytes(Path.Combine(history, audioId.ToString("N") + ".pcm"), pcm);
            var originals = DataNames.Where(n => File.Exists(Path.Combine(root, n)) || Directory.Exists(Path.Combine(root, n))).ToArray();
            foreach (string name in originals) Copy(Path.Combine(root, name), Path.Combine(old, name));
            Directory.CreateDirectory(Path.GetDirectoryName(rollback)!);
            Export(rollback, password, current);
            File.WriteAllText(Path.Combine(stage, "pending.tmp"), JsonSerializer.Serialize(originals));
            File.Move(Path.Combine(stage, "pending.tmp"), Path.Combine(stage, "pending.json"));
            foreach (string name in DataNames) Replace(Path.Combine(next, name), Path.Combine(root, name));
            // Delete the intent first: a crash during subsequent cleanup must not undo a completed restore.
            File.Delete(Path.Combine(stage, "pending.json"));
        }
        catch
        {
            RecoverInterruptedRestore(root);
            throw;
        }
        finally
        {
            if (!File.Exists(Path.Combine(stage, "pending.json"))) CleanCompletedStage(stage);
        }
        return rollback;
    }

    public static void RecoverInterruptedRestore(string root)
    {
        string stage = Path.Combine(root, ".restore"), journal = Path.Combine(stage, "pending.json");
        if (!File.Exists(journal))
        {
            CleanCompletedStage(stage);
            return;
        }
        var originals = JsonSerializer.Deserialize<string[]>(File.ReadAllText(journal)) ?? throw new InvalidDataException(L10n.Get("BackupStore.InvalidJournal"));
        if (originals.Except(DataNames).Any()) throw new InvalidDataException(L10n.Get("BackupStore.UnknownJournalFiles"));
        foreach (string name in DataNames)
        {
            string destination = Path.Combine(root, name);
            if (originals.Contains(name)) Replace(Path.Combine(stage, "old", name), destination);
            else Delete(destination);
        }
        File.Delete(journal);
        CleanCompletedStage(stage);
    }

    static void CleanCompletedStage(string stage)
    {
        // The journal is gone: live data is already committed or rolled back. A scanner's
        // file lock must not turn that outcome into a failed restore and skip the UI reload.
        // Startup attempts cleanup again; a new restore still requires an empty stage.
        try { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    static void Replace(string source, string destination)
    {
        if (Directory.Exists(source)) { Delete(destination); Copy(source, destination); }
        else
        {
            File.Copy(source, destination + ".restore-tmp", true);
            File.Move(destination + ".restore-tmp", destination, true);
        }
    }
    static void Delete(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, true);
        else File.Delete(path);
    }
    static void Copy(string source, string destination)
    {
        if (!Directory.Exists(source)) { File.Copy(source, destination, true); return; }
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
        foreach (string folder in Directory.EnumerateDirectories(source)) Copy(folder, Path.Combine(destination, Path.GetFileName(folder)));
    }
}
