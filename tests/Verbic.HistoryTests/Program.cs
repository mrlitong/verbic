using System.Text.Json;
using System.Text;
using Verbic;

// Explicit live mode: public 16 kHz mono PCM, real provider, no desktop interaction.
if (args is ["--cloud-streaming", var streamingAudio, var streamingReport])
{
    Environment.ExitCode = await StreamingCloudChecks.RunAsync(streamingAudio, streamingReport);
    return;
}
if (args is ["--cloud", var audioPath, var reportPath])
{
    Environment.ExitCode = await CloudChecks.RunAsync(audioPath, reportPath);
    return;
}

int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine("PASS " + name); checks++;
}
void Reject(Action action, string name)
{
    try { action(); }
    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or JsonException)
    { Check(true, name); return; }
    throw new Exception("Expected failure: " + name);
}
string root = Path.Combine(Path.GetTempPath(), "verbic-history-" + Guid.NewGuid());
DateTimeOffset time = DateTimeOffset.Parse("2026-11-06T10:00:00+08:00");
HistoryStore Open(string name)
{
    var store = new HistoryStore(Path.Combine(root, name), () => time);
    store.Load(); return store;
}
byte[] pcmA = [1, 2, 3, 4], pcmB = [5, 6, 7, 8];
try
{
    await SentenceChecks.RunAsync(Check);
    await StandbyChecks.RunAsync(Check);
    var mixed = DashScopeSession.Combine([new("first.", true), new("draft", false)], false);
    Check(mixed.Text == "first.draft" && mixed.ConfirmedText == "first.", "confirmed text excludes the unfinished sentence");
    Check(DashScopeSession.Combine([new("draft", false), new("later", true)], true).ConfirmedText == "",
        "out-of-order final sentences never skip an unfinished prefix");
    Check(DashScopeSession.Combine([new("first.", true), new("second.", true)], true).ConfirmedText == "first.second.",
        "finalized sentences form an ordered appendable prefix");
    var contextHistory = Open("context");
    var ids = new List<Guid>();
    for (int i = 0; i < 7; i++)
    {
        time = time.AddSeconds(1);
        var id = contextHistory.Begin(); ids.Add(id); contextHistory.Complete(id, "transcript" + i);
    }
    var failedContext = contextHistory.Begin(); contextHistory.Fail(failedContext, "failed partial", "offline");
    contextHistory.Begin();
    var blank = contextHistory.Begin(); contextHistory.Complete(blank, "  ");
    Check(contextHistory.RecognitionContext(true).SequenceEqual(Enumerable.Range(2, 5).Select(i => "transcript" + i)),
        "context selects five latest successful nonempty transcripts in chronological order");
    Check(contextHistory.RecognitionContext(false).Count == 0, "disabled enhancement exposes no history");
    contextHistory = Open("context");
    Check(contextHistory.RecognitionContext(true).Last() == "transcript6", "context survives history reload");
    contextHistory.Delete(ids[^1]);
    Check(!contextHistory.RecognitionContext(true).Contains("transcript6"), "deleted text excluded from next request");
    time = time.AddDays(7);
    Check(contextHistory.Entries.Count > 0 && contextHistory.RecognitionContext(true).Count == 0,
        "expired context excluded even before timer cleanup");
    contextHistory.SetRetention(0);
    var neverContext = contextHistory.Begin(); contextHistory.Complete(neverContext, "private");
    Check(contextHistory.RecognitionContext(true).Count == 0, "no-history mode provides no context");

    var context = new List<string> { "old0", "old1", "recent2", "recent3", "recent4", "recent5", new string('词', 399) + "😀末尾" };
    await using (var session = new DashScopeSession("test-key", false, new Dictionary<string, int> { ["琢言"] = 4 }, context))
    {
        context.Clear();
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(session.CreateStartPayload()));
        var messages = payload.RootElement.GetProperty("input").GetProperty("context");
        Check(messages.GetArrayLength() == 5 && messages[0].GetProperty("content")[0].GetProperty("text").GetString() == "recent2",
            "request snapshots only the most recent five context messages");
        Check(messages.EnumerateArray().All(m => m.GetProperty("role").GetString() == "user"
            && m.GetProperty("content")[0].GetProperty("type").GetString() == "input_text"), "context uses documented user message schema");
        string last = messages[4].GetProperty("content")[0].GetProperty("text").GetString()!;
        Check(last.EnumerateRunes().Count() == 400 && last.EndsWith("😀"), "400-character truncation preserves Unicode characters");
        Check(payload.RootElement.GetProperty("parameters").GetProperty("vocabulary").GetProperty("琢言").GetInt32() == 4
            && !payload.RootElement.GetProperty("parameters").GetProperty("disfluency_removal_enabled").GetBoolean(),
            "context hotwords and polish coexist independently");
    }
    await using (var session = new DashScopeSession("test-key", true, context: contextHistory.RecognitionContext(false)))
    {
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(session.CreateStartPayload()));
        Check(!payload.RootElement.GetProperty("input").EnumerateObject().Any(), "disabled or empty context leaves input empty");
    }

    var store = Open("lifecycle");
    Check(store.RetentionDays == 7 && store.Entries.Count == 0, "new history defaults to seven days");
    Guid a = store.Begin(); store.SaveAudio(a, pcmA); store.Fail(a, "partial A", "network unavailable");
    Guid b = store.Begin(); store.SaveAudio(b, pcmB); store.Fail(b, "partial B", "timeout");
    store = Open("lifecycle");
    Check(store.Entries.Count == 2 && store.Entries.All(store.CanRetry), "multiple failures survive restart");
    Check(store.ReadAudio(a).SequenceEqual(pcmA) && store.ReadAudio(b).SequenceEqual(pcmB), "new recording never overwrites older failure audio");
    DateTimeOffset originalTime = store.Find(a)!.CreatedAt;
    store.BeginRetry(a); store.Complete(a, "final A");
    Check(store.Entries.Count == 2 && store.Find(a)!.CreatedAt == originalTime, "retry updates existing row and keeps original timestamp");
    Check(store.Find(a)!.Status == HistoryStatus.Completed && store.Find(a)!.Text == "final A", "retry stores final text");
    Reject(() => store.BeginRetry(a), "successful records cannot reenter retry processing");
    Check(!File.Exists(Path.Combine(root, "lifecycle", a.ToString("N") + ".pcm")) && store.CanRetry(store.Find(b)!), "success deletes only its own audio");
    store = Open("lifecycle");
    Check(store.Find(a)!.Text == "final A", "successful transcript survives restart");
    store.Delete(b);
    Check(store.Find(b) is null && !File.Exists(Path.Combine(root, "lifecycle", b.ToString("N") + ".pcm")), "deletion removes text and failed recording");
    Reject(() => store.BeginRetry(b), "deleted records cannot be retried");

    Guid interrupted = store.Begin(); store.SaveAudio(interrupted, pcmA);
    Guid noAudio = store.Begin();
    store = Open("lifecycle");
    Check(store.Find(interrupted)!.Status == HistoryStatus.Failed && store.CanRetry(store.Find(interrupted)!), "interrupted processing recovers with its audio");
    Check(store.Find(noAudio)!.Status == HistoryStatus.Failed && !store.CanRetry(store.Find(noAudio)!), "interrupted connection without audio explains missing retry");
    store.Delete(interrupted);
    Check(!File.Exists(Path.Combine(root, "lifecycle", interrupted.ToString("N") + ".pcm")), "cancellation removes pending audio");
    store.Clear();
    Check(Open("lifecycle").Entries.Count == 0 && Directory.GetFiles(Path.Combine(root, "lifecycle"), "*.pcm").Length == 0, "clear persists and removes all recordings");

    var retention = Open("retention"); retention.SetRetention(-1);
    Guid old = retention.Begin(); retention.SaveAudio(old, pcmA); retention.Fail(old, "old", "failure");
    time = time.AddDays(8);
    Guid recent = retention.Begin(); retention.Complete(recent, "recent");
    Check(retention.CountExpired(7) == 1 && retention.Entries.Count == 2, "retention preview is read-only");
    retention.SetRetention(7);
    Check(retention.Find(old) is null && retention.Find(recent) is not null, "shorter retention removes only expired entries");
    Check(!File.Exists(Path.Combine(root, "retention", old.ToString("N") + ".pcm")), "expiration deletes failure audio");
    time = time.AddDays(7);
    retention.Prune();
    Check(retention.Entries.Count == 0, "expiry boundary is inclusive");
    retention.SetRetention(1); Guid overnight = retention.Begin(); retention.SaveAudio(overnight, pcmB); retention.Fail(overnight, "pending", "offline");
    time = time.AddHours(25);
    Check(Open("retention").Entries.Count == 0, "startup removes history expired while application was closed");
    retention = Open("retention"); retention.SetRetention(-1); Guid forever = retention.Begin(); retention.Complete(forever, "keep");
    time = time.AddYears(2); retention.Prune();
    Check(retention.Find(forever) is not null, "forever retention has no age cutoff");
    Reject(() => retention.SetRetention(99), "invalid retention is rejected");

    var disabled = Open("disabled");
    Guid prior = disabled.Begin(); disabled.SaveAudio(prior, pcmA); disabled.Fail(prior, "prior text", "failed");
    disabled.SetRetention(0);
    Guid ephemeral = disabled.Begin(); disabled.SaveAudio(ephemeral, pcmB); disabled.Fail(ephemeral, "private text", "failure"); disabled.Complete(ephemeral, "private final");
    Check(disabled.Entries.Count == 0 && Directory.GetFiles(Path.Combine(root, "disabled"), "*.pcm").Length == 0, "never mode stores neither text nor audio");
    Check(!File.ReadAllText(Path.Combine(root, "disabled", "history.json")).Contains("private"), "never mode keeps content out of its index");
    Check(Open("disabled").RetentionDays == 0, "never mode survives restart");
    disabled.SetRetention(7); Guid enabled = disabled.Begin(); disabled.Complete(enabled, "new text");
    Check(disabled.Entries.Count == 1, "re-enabling history saves only new results");

    var migration = Open("migration");
    migration.ImportRecovery(pcmA, time);
    migration.ImportRecovery(pcmA, time);
    Check(migration.Entries.Count == 1 && migration.ReadAudio(migration.Entries[0].Id).SequenceEqual(pcmA), "legacy recovery import is idempotent");
    var expiredImport = Open("expired-import"); expiredImport.ImportRecovery(pcmA, time.AddDays(-8));
    Check(expiredImport.Entries.Count == 0, "legacy import respects retention");
    var noImport = Open("no-import"); noImport.SetRetention(0); noImport.ImportRecovery(pcmA, time);
    Check(noImport.Entries.Count == 0 && Directory.GetFiles(Path.Combine(root, "no-import"), "*.pcm").Length == 0, "legacy import respects never mode");

    var cleanup = Open("cleanup"); Guid done = cleanup.Begin(); cleanup.Complete(done, "done");
    string cleanupFolder = Path.Combine(root, "cleanup");
    File.WriteAllBytes(Path.Combine(cleanupFolder, done.ToString("N") + ".pcm"), pcmA);
    File.WriteAllBytes(Path.Combine(cleanupFolder, Guid.NewGuid().ToString("N") + ".pcm"), pcmB);
    File.WriteAllBytes(Path.Combine(cleanupFolder, Guid.NewGuid().ToString("N") + ".pcm.tmp"), pcmB);
    File.WriteAllText(Path.Combine(cleanupFolder, "unrelated.txt"), "keep");
    cleanup = Open("cleanup");
    Check(Directory.GetFiles(cleanupFolder, "*.pcm*").Length == 0 && File.Exists(Path.Combine(cleanupFolder, "unrelated.txt")), "startup cleans only owned orphan and completed audio files");

    // Windows sharing modes block replacing an open file; POSIX systems have no equivalent lock.
    if (OperatingSystem.IsWindows())
    {
        var failure = Open("write-failure"); Guid failId = failure.Begin(); failure.SaveAudio(failId, pcmA); failure.Fail(failId, "original", "offline");
        string failedIndex = Path.Combine(root, "write-failure", "history.json");
        string original = File.ReadAllText(failedIndex);
        using (var locked = new FileStream(failedIndex, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Reject(() => failure.Complete(failId, "new result"), "locked index reports failed persistence");
            Check(failure.Find(failId)!.Status == HistoryStatus.Failed, "failed persistence never publishes a false saved state");
            Check(!File.Exists(Path.Combine(root, "write-failure", failId.ToString("N") + ".pcm")), "successful recognition erases audio even if history write fails");
        }
        Check(File.ReadAllText(failedIndex) == original, "failed replace preserves the previous index");
        failure = Open("write-failure");
        Check(!failure.CanRetry(failure.Find(failId)!), "restart does not offer retry for removed audio");
    }
    else Console.WriteLine("SKIP locked index write failure (5 checks): requires Windows file sharing locks");

    string corrupt = Path.Combine(root, "corrupt"); Directory.CreateDirectory(corrupt);
    File.WriteAllText(Path.Combine(corrupt, "history.json"), "{broken");
    Reject(() => Open("corrupt"), "corrupt history is reported rather than replaced with empty data");
    Check(File.ReadAllText(Path.Combine(corrupt, "history.json")) == "{broken", "corrupt original is retained for recovery");
    foreach (string invalid in new[] { "null", "{\"RetentionDays\":2,\"Entries\":[]}", "{\"RetentionDays\":7,\"Entries\":null}" })
    {
        File.WriteAllText(Path.Combine(corrupt, "history.json"), invalid);
        var invalidStore = new HistoryStore(corrupt); invalidStore.LoadForRecording();
        Check(!invalidStore.IsAvailable && File.ReadAllText(Path.Combine(corrupt, "history.json")) == invalid,
            "syntactically valid but invalid history documents degrade without overwriting originals");
    }
    File.WriteAllText(Path.Combine(corrupt, "history.json"), "{broken");
    var unavailable = new HistoryStore(corrupt); unavailable.LoadForRecording();
    Check(!unavailable.IsAvailable && unavailable.RecognitionContext(true).Count == 0, "corrupt history is explicitly unavailable and cannot supply context");
    Reject(() => unavailable.Begin(), "unavailable history rejects writes");
    Reject(() => unavailable.Clear(), "unavailable history rejects destructive clear");
    Check(File.ReadAllText(Path.Combine(corrupt, "history.json")) == "{broken", "degraded load preserves the original corrupt file");
    string occupied = Path.Combine(root, "occupied"); Directory.CreateDirectory(Path.Combine(occupied, "history.json"));
    var occupiedStore = new HistoryStore(occupied); occupiedStore.LoadForRecording();
    Check(!occupiedStore.IsAvailable && Directory.Exists(Path.Combine(occupied, "history.json")), "index path occupied by a directory is not treated as a missing file");
    string blockedParent = Path.Combine(root, "file-parent"); File.WriteAllText(blockedParent, "keep");
    var blockedStore = new HistoryStore(Path.Combine(blockedParent, "nested")); blockedStore.LoadForRecording();
    Check(!blockedStore.IsAvailable && File.ReadAllText(blockedParent) == "keep", "non-directory parent is not treated as a fresh store");
    // Uses the Windows-only write-failure store above; POSIX has no read-sharing denial or replace lock.
    if (OperatingSystem.IsWindows())
    {
        string failedIndex = Path.Combine(root, "write-failure", "history.json");
        using (var locked = new FileStream(failedIndex, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var unreadable = new HistoryStore(Path.GetDirectoryName(failedIndex)!); unreadable.LoadForRecording();
            Check(!unreadable.IsAvailable, "read sharing denial is not treated as absence");
        }
        using (var locked = new FileStream(failedIndex, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var maintenance = new HistoryStore(Path.GetDirectoryName(failedIndex)!); maintenance.LoadForRecording();
            Check(maintenance.IsAvailable && maintenance.MaintenanceFailed && maintenance.Entries.Count == 1,
                "readable history remains loaded when startup maintenance cannot write");
        }
    }
    else Console.WriteLine("SKIP locked index read and maintenance failure (2 checks): requires Windows file sharing locks");
    Console.WriteLine($"{checks} checks passed.");
}
finally { Directory.Delete(root, true); }
