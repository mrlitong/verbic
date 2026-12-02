using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Verbic;

string root = Path.Combine(Path.GetTempPath(), "Verbic.BackupTests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int passed = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS " + label); passed++; }
void Reject(Action action, string label)
{
    try { action(); }
    catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { Check(true, label); return; }
    throw new Exception("Expected rejection: " + label);
}
const string password = "a test 密码 123";
string source = Path.Combine(root, "source"), target = Path.Combine(root, "target");
Directory.CreateDirectory(source); Directory.CreateDirectory(target);
string archive = Path.Combine(root, "export.verbicbackup");
var settings = new Settings { Theme = AppearanceMode.Dark, Language = "zh-Hant", Shortcut = "165", Polish = false, ContextEnhancement = true, StreamingOutput = true, LowerOtherAudio = true, MicrophoneId = "old-microphone" };
var words = new VocabularyStore(Path.Combine(source, "dictionary.json")); words.Add(["琢言", "项目词条"]);
var history = new HistoryStore(Path.Combine(source, "history")); history.Load();
Guid success = history.Begin(); history.Complete(success, "private transcript 中文😀");
Guid failed = history.Begin(); history.SaveAudio(failed, [1, 2, 3, 4]); history.Fail(failed, "partial", "timeout");
try
{
    var snapshot = BackupStore.Capture(settings, words, history, true);
    Check(snapshot.Settings == settings && !ReferenceEquals(snapshot.Settings, settings), "backup captures every setting in an independent snapshot");
    BackupStore.Export(archive, password, snapshot);
    byte[] first = File.ReadAllBytes(archive);
    Check(!Encoding.UTF8.GetString(first).Contains("private transcript"), "archive does not expose transcripts");
    var read = BackupStore.Read(archive, password);
    Check(read.Settings == settings, "encrypted round trip preserves the complete settings snapshot");
    Check(read.Settings.Language == "zh-Hant" && read.Settings.Shortcut == "165" && !read.Settings.Polish && read.Settings.ContextEnhancement && read.Settings.MicrophoneId == "old-microphone", "settings round trip");
    Check(read.Settings.StreamingOutput, "streaming output survives backup capture and read");
    Check(read.Settings.Theme == AppearanceMode.Dark, "backup preserves appearance");
    Check(read.Words.SequenceEqual(words.Words) && read.Entries.Single(e => e.Id == success).Text == "private transcript 中文😀", "dictionary and Unicode history round trip");
    Check(read.Audio[failed].SequenceEqual(new byte[] { 1, 2, 3, 4 }), "retry audio round trip");
    BackupStore.Export(archive, password, snapshot);
    Check(!first.SequenceEqual(File.ReadAllBytes(archive)), "each export uses new salt and nonce");
    Reject(() => BackupStore.Read(archive, "wrong-password"), "wrong password rejected");
    byte[] tampered = File.ReadAllBytes(archive); tampered[^1] ^= 1;
    string bad = Path.Combine(root, "bad.verbicbackup"); File.WriteAllBytes(bad, tampered);
    Reject(() => BackupStore.Read(bad, password), "tampered ciphertext rejected");
    File.WriteAllBytes(bad, first[..20]); Reject(() => BackupStore.Read(bad, password), "truncated backup rejected");
    byte[] wrongHeader = (byte[])first.Clone(); wrongHeader[0] ^= 1; File.WriteAllBytes(bad, wrongHeader);
    Reject(() => BackupStore.Read(bad, password), "unknown envelope rejected");
    Reject(() => BackupStore.Export(archive, "short", snapshot), "short export password rejected");
    Check(File.ReadAllBytes(archive).Length == first.Length, "failed export preserves existing file");

    // Construct authenticated but unsupported documents to exercise the external format boundary.
    void Seal(object payload)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } });
        byte[] file = new byte[52 + plain.Length]; Encoding.ASCII.GetBytes("VERBIC01").CopyTo(file, 0);
        RandomNumberGenerator.Fill(file.AsSpan(8, 28));
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(password, file.AsSpan(8, 16), 600_000, HashAlgorithmName.SHA256, 32);
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(file.AsSpan(24, 12), plain, file.AsSpan(52), file.AsSpan(36, 16), file.AsSpan(0, 36));
        File.WriteAllBytes(bad, file);
    }
    Seal(snapshot with { Settings = settings with { Shortcut = "256+165" } });
    var macBackup = BackupStore.Read(bad, password);
    Check(macBackup.Settings.Shortcut == "256+165", "valid Mac Fn backup opens for inspection");
    if (OperatingSystem.IsWindows())
    {
        foreach (var invalid in new[] { "256", "256+65", "256+165+165", "256+165+x", "0256+165" })
        {
            Seal(snapshot with { Settings = settings with { Shortcut = invalid } });
            Reject(() => BackupStore.Read(bad, password), "invalid Fn binding still rejects the backup: " + invalid);
        }
    }
    Seal(snapshot with { Version = 2 }); Reject(() => BackupStore.Read(bad, password), "future format rejected before restore");
    Seal(new { Version = 1 }); Reject(() => BackupStore.Read(bad, password), "missing fields rejected");
    Seal(snapshot with { Words = ["duplicate", "duplicate"] }); Reject(() => BackupStore.Read(bad, password), "invalid dictionary rejected");
    Seal(snapshot with { RetentionDays = 99 }); Reject(() => BackupStore.Read(bad, password), "invalid retention rejected");
    Seal(snapshot with { Entries = [snapshot.Entries[0], snapshot.Entries[0]] }); Reject(() => BackupStore.Read(bad, password), "duplicate history IDs rejected");
    Seal(snapshot with { Audio = new() { [Guid.NewGuid()] = [1, 2] } }); Reject(() => BackupStore.Read(bad, password), "orphan audio rejected");
    Seal(snapshot with { Entries = snapshot.Entries.Select(e => e with { CreatedAt = DateTimeOffset.UtcNow.AddDays(-9) }).ToList() });
    var expired = BackupStore.Read(bad, password);
    Check(expired.Entries.Count == 0 && expired.Audio.Count == 0, "expired text and audio excluded on import");
    Check(BackupStore.Capture(settings, words, history, false).Audio.Count == 0, "audio is optional");

    var previousSettings = new Settings();
    File.WriteAllText(Path.Combine(target, "settings.json"), JsonSerializer.Serialize(previousSettings));
    var oldWords = new VocabularyStore(Path.Combine(target, "dictionary.json")); oldWords.Add(["原词典"]);
    var oldHistory = new HistoryStore(Path.Combine(target, "history")); oldHistory.Load();
    Guid oldId = oldHistory.Begin(); oldHistory.Complete(oldId, "original history");
    var current = BackupStore.Capture(previousSettings, oldWords, oldHistory, true);
    File.WriteAllText(Path.Combine(target, "unrelated.txt"), "leave intact");
    string rollback = BackupStore.Restore(target, read, current, password, []);
    var restoredSettings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(target, "settings.json")))!;
    Check(restoredSettings == (settings with { MicrophoneId = null }), "restore changes only the unavailable device in the settings snapshot");
    Check(restoredSettings.StreamingOutput, "streaming output survives backup restore");
    Check(restoredSettings.Theme == AppearanceMode.Dark, "restore preserves appearance");
    oldWords.Load(); oldHistory.Load();
    Check(restoredSettings.Language == "zh-Hant" && restoredSettings.MicrophoneId is null && restoredSettings.Shortcut == "165", "missing device resets to system default");
    Check(oldWords.Words.SequenceEqual(words.Words) && oldHistory.Find(oldId) is null && oldHistory.Find(success) is not null, "restore replaces rather than merges data");
    Check(oldHistory.CanRetry(oldHistory.Find(failed)!) && oldHistory.ReadAudio(failed).SequenceEqual(snapshot.Audio[failed]), "restored audio is retryable after reload");
    Check(File.ReadAllText(Path.Combine(target, "unrelated.txt")) == "leave intact", "application and unrelated files untouched");
    var before = BackupStore.Read(rollback, password);
    Check(before.Words.SequenceEqual(new[] { "原词典" }) && before.Entries.Single().Id == oldId, "automatic encrypted backup restores previous data");
    Check(!Directory.Exists(Path.Combine(target, ".restore")), "successful restore removes plaintext staging");

    string fnRoot = Path.Combine(root, "fn-target");
    var local = current with { Settings = previousSettings with { Shortcut = "34" } };
    BackupStore.Restore(fnRoot, macBackup, local, password, ["old-microphone"]);
    var fnSettings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(fnRoot, "settings.json")));
    Check(fnSettings == (settings with { Shortcut = OperatingSystem.IsWindows() ? "34" : "256+165" }),
        "Mac Fn backup restores all settings with the local shortcut on Windows");
    Check(JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(fnRoot, "dictionary.json")))!.SequenceEqual(snapshot.Words),
        "Mac Fn backup restores its dictionary");
    var fnHistory = new HistoryStore(Path.Combine(fnRoot, "history")); fnHistory.Load();
    Check(fnHistory.Find(success) is not null && fnHistory.ReadAudio(failed).SequenceEqual(snapshot.Audio[failed]),
        "Mac Fn backup restores history and retry audio");

    string fresh = Path.Combine(root, "fresh");
    var noAudio = snapshot with { Audio = new() };
    BackupStore.Restore(fresh, noAudio, current, password, ["old-microphone"]);
    var freshSettings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(fresh, "settings.json")))!;
    Check(freshSettings == settings, "restore preserves all settings when the selected device exists");
    var freshHistory = new HistoryStore(Path.Combine(fresh, "history")); freshHistory.Load();
    Check(freshSettings.MicrophoneId == "old-microphone" && !freshHistory.CanRetry(freshHistory.Find(failed)!), "fresh machine restore and optional audio omission");

    // Windows sharing modes block replacing or deleting an open file; POSIX systems have no equivalent lock.
    if (OperatingSystem.IsWindows())
    {
        // A Windows file lock allows staging the old history but prevents its replacement.
        using (var locked = new FileStream(Path.Combine(fresh, "history", "history.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Reject(() => BackupStore.Restore(fresh, current, noAudio, password, []), "replacement failure is reported");
        BackupStore.RecoverInterruptedRestore(fresh);
        freshHistory.Load();
        freshSettings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(fresh, "settings.json")))!;
        Check(freshHistory.Find(success) is not null && freshSettings.Shortcut == "165", "interrupted restore rolls back all files on next startup");
        Check(!Directory.Exists(Path.Combine(fresh, ".restore")), "rollback clears journal and plaintext copies");

        // Permit staging reads/writes while denying deletion, as a file reader on Windows can do.
        // The password derivation gives the already-running observer time to open the staged file.
        using (var ready = new ManualResetEventSlim())
        using (var held = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        {
            var locker = Task.Run(() =>
            {
                string path = Path.Combine(fresh, ".restore", "new", "settings.json");
                ready.Set();
                if (!SpinWait.SpinUntil(() => File.Exists(path), TimeSpan.FromSeconds(10))) throw new Exception("Staging file not observed");
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                held.Set(); release.Wait();
            });
            ready.Wait();
            try
            {
                string previous = BackupStore.Restore(fresh, current, noAudio, password, []);
                Check(held.IsSet && File.Exists(previous), "cleanup file lock does not report committed restore as failure");
                freshHistory.Load();
                Check(freshHistory.Find(oldId) is not null && freshHistory.Find(success) is null,
                    "successful return allows runtime to reload the committed history");
                Check(!File.Exists(Path.Combine(fresh, ".restore", "pending.json")), "cleanup failure does not leave rollback intent");
                BackupStore.RecoverInterruptedRestore(fresh);
                Check(freshHistory.Find(oldId) is not null, "startup proceeds with committed data while cleanup remains locked");
            }
            finally { release.Set(); locker.GetAwaiter().GetResult(); }
            BackupStore.RecoverInterruptedRestore(fresh);
            Check(!Directory.Exists(Path.Combine(fresh, ".restore")), "next startup cleans staged data after file lock is released");
        }
    }
    else Console.WriteLine("SKIP restore file lock failures (8 checks): requires Windows file sharing locks");

    history.SetRetention(0);
    var disabled = BackupStore.Capture(settings, words, history, true);
    Check(disabled.Entries.Count == 0 && disabled.Audio.Count == 0 && disabled.RetentionDays == 0, "do-not-save policy survives migration");
    Console.WriteLine($"{passed} checks passed.");
}
finally { Directory.Delete(root, true); }
