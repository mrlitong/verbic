using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Verbic;

public enum HistoryStatus { Processing, Completed, Failed }

public sealed record HistoryEntry(Guid Id, DateTimeOffset CreatedAt, HistoryStatus Status,
    string Text = "", string? Error = null);

// Owns only history.json and GUID-named PCM files in its private directory.
// Called on the application's dispatcher; no microphone callback writes this store.
public sealed class HistoryStore(string folder, Func<DateTimeOffset>? clock = null)
{
    sealed record Document(int RetentionDays, List<HistoryEntry> Entries);
    static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    List<HistoryEntry> entries = [];
    public int RetentionDays { get; private set; } = 7;
    public bool IsAvailable { get; private set; } = true;
    internal Action<DiagnosticEvent>? Diagnostic { get; set; }
    public bool MaintenanceFailed { get; internal set; }
    public string Warning => !IsAvailable ? L10n.Get("HistoryStore.Unavailable")
        : MaintenanceFailed ? L10n.Get("HistoryStore.MaintenanceFailed") : "";
    public IReadOnlyList<HistoryEntry> Entries => entries.AsReadOnly();
    public event Action? Changed;
    string IndexPath => Path.Combine(folder, "history.json");
    string AudioPath(Guid id) => Path.Combine(folder, id.ToString("N") + ".pcm");

    public void Load()
    {
        IsAvailable = false;
        MaintenanceFailed = false;
        entries = [];
        RetentionDays = 7;
        string? json = null;
        try { json = File.ReadAllText(IndexPath); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { Directory.CreateDirectory(folder); }
        if (json is not null)
        {
            var document = JsonSerializer.Deserialize<Document>(json, Json)
                ?? throw new InvalidDataException(L10n.Get("HistoryStore.EmptyFile"));
            ValidateDocument(document.RetentionDays, document.Entries);
            RetentionDays = document.RetentionDays;
            entries = document.Entries;
        }
        IsAvailable = true;
        var recovered = entries.Select(e => e.Status == HistoryStatus.Processing
            ? e with { Status = HistoryStatus.Failed, Error = L10n.Get("HistoryStore.Interrupted") } : e).ToList();
        Commit(recovered, RetentionDays);
        Prune();
        // Finish cleanup after an interrupted successful recognition or deletion.
        if (Directory.Exists(folder))
            foreach (string file in Directory.EnumerateFiles(folder))
            {
                string name = Path.GetFileName(file);
                if (name == "history.json.tmp") { File.Delete(file); continue; }
                string stem = name.EndsWith(".pcm.tmp", StringComparison.Ordinal) ? name[..^8]
                    : name.EndsWith(".pcm", StringComparison.Ordinal) ? name[..^4] : "";
                if (Guid.TryParseExact(stem, "N", out var id)
                    && (name.EndsWith(".tmp", StringComparison.Ordinal)
                        || !entries.Any(e => e.Id == id && e.Status == HistoryStatus.Failed))) File.Delete(file);
            }
    }

    // App startup can continue without history. Load still throws for callers
    // that need a complete store (tests and backup restoration).
    public void LoadForRecording()
    {
        try { Load(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { Diagnostic?.Invoke(DiagnosticEvent.FailureEvent(DiagnosticArea.History, error)); MaintenanceFailed = IsAvailable; }
    }

    public void RequireAvailable()
    {
        if (!IsAvailable) throw new InvalidOperationException(L10n.Get("HistoryStore.Unavailable"));
    }

    public HistoryEntry? Find(Guid id) => entries.FirstOrDefault(e => e.Id == id);
    public bool CanRetry(HistoryEntry entry) => IsAvailable && !Expired(entry, RetentionDays)
        && entry.Status == HistoryStatus.Failed && File.Exists(AudioPath(entry.Id));

    public IReadOnlyList<string> RecognitionContext(bool enabled)
    {
        if (!enabled || !IsAvailable || RetentionDays == 0) return [];
        return entries.Where(e => e.Status == HistoryStatus.Completed && !Expired(e, RetentionDays)
                && !string.IsNullOrWhiteSpace(e.Text))
            .OrderByDescending(e => e.CreatedAt).Take(5).Reverse().Select(e => e.Text).ToArray();
    }

    public Guid Begin()
    {
        Prune();
        Guid id = Guid.NewGuid();
        if (RetentionDays != 0) Commit([new(id, now(), HistoryStatus.Processing), .. entries], RetentionDays);
        return id;
    }

    public HistoryEntry BeginRetry(Guid id)
    {
        var entry = Find(id) ?? throw new InvalidOperationException(L10n.Get("HistoryStore.EntryGone"));
        // Caller has already loaded either the saved recording or its in-memory copy.
        if (entry.Status != HistoryStatus.Failed) throw new InvalidOperationException(L10n.Get("HistoryStore.RetryNotNeeded"));
        Replace(entry with { Status = HistoryStatus.Processing, Error = null });
        return entry;
    }

    public void CancelRetry(HistoryEntry original)
    {
        RequireAvailable();
        Replace(original);
    }

    public void SaveAudio(Guid id, byte[] pcm)
    {
        RequireAvailable();
        var entry = Find(id);
        if (entry is null || entry.Status == HistoryStatus.Completed || pcm.Length == 0) return;
        Directory.CreateDirectory(folder);
        string path = AudioPath(id);
        File.WriteAllBytes(path + ".tmp", pcm);
        File.Move(path + ".tmp", path, true);
    }

    public byte[] ReadAudio(Guid id) { RequireAvailable(); return File.ReadAllBytes(AudioPath(id)); }

    public void Fail(Guid id, string text, string error)
    {
        RequireAvailable();
        if (Find(id) is { } entry) Replace(entry with { Status = HistoryStatus.Failed,
            Text = string.IsNullOrWhiteSpace(text) ? entry.Text : text, Error = error });
    }

    public void Complete(Guid id, string text)
    {
        // Successful recognition must not leave a retry recording, even if saving text fails.
        DeleteAudio(id);
        if (Find(id) is { } entry) Replace(entry with { Status = HistoryStatus.Completed, Text = text, Error = null });
    }

    public void Delete(Guid id)
    {
        DeleteAudio(id);
        Commit(entries.Where(e => e.Id != id).ToList(), RetentionDays);
    }

    public void Clear()
    {
        foreach (var entry in entries) DeleteAudio(entry.Id);
        Commit([], RetentionDays);
    }

    public int CountExpired(int days) { ValidateRetention(days); return entries.Count(e => Expired(e, days)); }
    public void SetRetention(int days)
    {
        ValidateRetention(days);
        var removed = entries.Where(e => Expired(e, days)).ToList();
        foreach (var entry in removed) DeleteAudio(entry.Id);
        Commit(entries.Except(removed).ToList(), days);
    }

    public void Prune()
    {
        RequireAvailable();
        if (CountExpired(RetentionDays) > 0) SetRetention(RetentionDays);
    }

    // One-time migration of the previous client's single pending-recording.wav.
    public void ImportRecovery(byte[] pcm, DateTimeOffset createdAt)
    {
        RequireAvailable();
        var id = Guid.Parse("70351516-f115-4d5b-bd1c-0c2c11e653ee");
        if (RetentionDays == 0 || Find(id) is not null) return;
        var entry = new HistoryEntry(id, createdAt, HistoryStatus.Failed, Error: L10n.Get("HistoryStore.RecoveredRecording"));
        if (Expired(entry, RetentionDays)) return;
        // Write audio before publishing metadata; an interrupted import can be retried.
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(AudioPath(id), pcm);
        Commit([entry, .. entries], RetentionDays);
    }

    bool Expired(HistoryEntry entry, int days) => days == 0 || (days > 0 && entry.CreatedAt <= now().AddDays(-days));
    static void ValidateRetention(int days)
    {
        if (days is not (-1 or 0 or 1 or 7 or 30 or 365)) throw new InvalidDataException(L10n.Get("HistoryStore.InvalidRetention"));
    }
    internal static void ValidateDocument(int days, IReadOnlyList<HistoryEntry> entries)
    {
        ValidateRetention(days);
        if (entries is null || entries.Any(x => x is null || x.Id == Guid.Empty || x.Text is null || !Enum.IsDefined(x.Status))
            || entries.Select(x => x.Id).Distinct().Count() != entries.Count)
            throw new InvalidDataException(L10n.Get("HistoryStore.InvalidFile"));
    }
    void DeleteAudio(Guid id)
    {
        RequireAvailable();
        File.Delete(AudioPath(id));
        File.Delete(AudioPath(id) + ".tmp");
    }
    void Replace(HistoryEntry entry) => Commit(entries.Select(e => e.Id == entry.Id ? entry : e).ToList(), RetentionDays);
    void Commit(List<HistoryEntry> next, int days)
    {
        RequireAvailable();
        Directory.CreateDirectory(folder);
        File.WriteAllText(IndexPath + ".tmp", JsonSerializer.Serialize(new Document(days, next), Json));
        File.Move(IndexPath + ".tmp", IndexPath, true);
        entries = next;
        RetentionDays = days;
        Changed?.Invoke();
    }
}
