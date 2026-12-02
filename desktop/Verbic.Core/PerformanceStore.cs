using System.IO;
using System.Text;
using System.Text.Json;

namespace Verbic;

// Called only by DiagnosticWriter's worker. Reads and clear share the write queue, so a clear
// cannot race a queued completion and resurrect old data. No audio/dispatcher disk writes.
internal sealed class PerformanceStore(string root, int fileBytes = 1024 * 1024, int fileCount = 16, Func<DateTimeOffset>? clock = null)
{
    internal const int RetentionDays = 90;
    readonly string directory = Path.Combine(root, "performance");
    DateTime lastPruned;
    DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;
    string PathAt(int index) => Path.Combine(directory, $"attempts-{index}.jsonl");
    internal void Append(DiagnosticEnvelope envelope)
    {
        var e = envelope.Event;
        var config = e.Summary?.Configuration ?? e.Configuration;
        if (config is null || e.Operation is not { } id) return;
        var record = new PerformanceRecord(1, envelope.Session, id, e.Summary?.StartedAt ?? e.SourceAt ?? envelope.At,
            envelope.Build, config, e.Summary?.Retry ?? e.Retry ?? false, e.Summary) { Dropped = envelope.Dropped, WriteFailures = envelope.WriteFailures };
        string line = JsonSerializer.Serialize(record, LocalDiagnostics.Json) + "\n";
        if (Encoding.UTF8.GetByteCount(line) > DiagnosticWriter.MaxRecordBytes) throw new InvalidDataException();
        Directory.CreateDirectory(directory);
        Prune();
        if (File.Exists(PathAt(0)) && new FileInfo(PathAt(0)).Length + Encoding.UTF8.GetByteCount(line) > fileBytes)
        {
            if (File.Exists(PathAt(fileCount - 1))) File.WriteAllText(Path.Combine(directory, "capacity.txt"), Now.ToString("O"));
            for (int i = fileCount - 1; i >= 1; i--)
                if (File.Exists(PathAt(i - 1))) File.Move(PathAt(i - 1), PathAt(i), true);
            File.Delete(PathAt(0));
        }
        File.AppendAllText(PathAt(0), line, new UTF8Encoding(false));
    }
    internal void Prune()
    {
        if (lastPruned == Now.UtcDateTime.Date) return;
        for (int i = 0; i < fileCount; i++)
        {
            string path = PathAt(i);
            if (!File.Exists(path)) continue;
            if (File.GetLastWriteTimeUtc(path) < Now.UtcDateTime.AddDays(-RetentionDays)) { File.Delete(path); continue; }
            if (new FileInfo(path).Length > fileBytes + DiagnosticWriter.MaxRecordBytes) continue;
            var retained = new List<string>(); bool changed = false;
            foreach (string line in File.ReadLines(path))
            {
                try
                {
                    var row = JsonSerializer.Deserialize<PerformanceRecord>(line, LocalDiagnostics.Json);
                    if (row is not null && row.At < Now.AddDays(-RetentionDays)) { changed = true; continue; }
                }
                catch (JsonException) { } // Retain damaged rows for the coverage report.
                retained.Add(line);
            }
            if (changed)
            {
                File.WriteAllLines(path + ".tmp", retained, new UTF8Encoding(false));
                File.Move(path + ".tmp", path, true);
            }
        }
        string capacity = Path.Combine(directory, "capacity.txt");
        if (File.Exists(capacity) && File.GetLastWriteTimeUtc(capacity) < Now.UtcDateTime.AddDays(-RetentionDays)) File.Delete(capacity);
        lastPruned = Now.UtcDateTime.Date;
    }
    internal void Clear()
    {
        for (int i = 0; i < fileCount; i++) File.Delete(PathAt(i));
        File.Delete(Path.Combine(directory, "capacity.txt"));
    }
    internal PerformanceSnapshot Read(IReadOnlySet<Guid>? active = null, Guid? liveSession = null)
    {
        var entries = new Dictionary<Guid, PerformanceEntry>();
        var health = new Dictionary<Guid, (long Dropped, long Failures)>(); int rejected = 0, unreadable = 0;
        for (int i = fileCount - 1; i >= 0; i--)
        {
            string path = PathAt(i);
            try
            {
                if (!File.Exists(path)) continue;
                if (new FileInfo(path).Length > fileBytes + DiagnosticWriter.MaxRecordBytes) { unreadable++; continue; }
                foreach (string line in File.ReadLines(path))
                {
                    try
                    {
                        var r = JsonSerializer.Deserialize<PerformanceRecord>(line, LocalDiagnostics.Json);
                        if (!Valid(r)) { rejected++; continue; }
                        if (r!.At < Now.AddDays(-RetentionDays)) continue;
                        if (r.Session != liveSession)
                        {
                            var previous = health.GetValueOrDefault(r.Session);
                            health[r.Session] = (Math.Max(previous.Dropped, r.Dropped), Math.Max(previous.Failures, r.WriteFailures));
                        }
                        // Completion is authoritative even if a disk snapshot sees a late start row.
                        if (r.Summary is not null || !entries.TryGetValue(r.Id, out var existing) || existing.Summary is null)
                            entries[r.Id] = new(r, r.Summary is null && active?.Contains(r.Id) == true);
                    }
                    catch (JsonException) { rejected++; }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { unreadable++; }
        }
        return new(entries.Values.OrderByDescending(e => e.Record.At).ToArray(), rejected, unreadable,
            Dropped: health.Values.Sum(h => h.Dropped), WriteFailures: health.Values.Sum(h => h.Failures),
            CapacityLimited: File.Exists(Path.Combine(directory, "capacity.txt")));
    }
    static bool Valid(PerformanceRecord? r) => r is { Schema: 1, Configuration: not null } && r.Id != Guid.Empty && r.Session != Guid.Empty
        && r.Dropped >= 0 && r.WriteFailures >= 0 && r.At != default && DiagnosticSafety.Identifier(r.Build) is not null && DiagnosticSafety.ValidConfiguration(r.Configuration)
        && (r.Summary is null || r.Summary.Id == r.Id && r.Summary.StartedAt == r.At && r.Summary.Configuration == r.Configuration
            && DiagnosticSafety.ValidSummary(r.Summary));
}
