using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Verbic;

internal sealed record DiagnosticEnvelope(int Schema, Guid Session, long Sequence, DateTimeOffset At, string Build, DiagnosticEvent Event, long Dropped, long WriteFailures);
internal sealed record DiagnosticHealth(long Dropped, long WriteFailures, DiagnosticError LastWriteError);
internal sealed record DiagnosticExportResult(bool Complete, int Events, int Rejected, bool Flushed);
internal enum DiagnosticPermission { NotCollected, Granted, Missing, NotDetermined }
internal sealed record DiagnosticContext(bool? Streaming = null, bool? Polish = null, bool? ContextEnhancement = null,
    DiagnosticPermission MicrophonePermission = DiagnosticPermission.NotCollected, DiagnosticPermission AccessibilityPermission = DiagnosticPermission.NotCollected, DiagnosticPermission InputPermission = DiagnosticPermission.NotCollected);

// One bounded writer per data folder. Producers only enqueue; audio callbacks never touch disk.
internal static class LocalDiagnostics
{
    static readonly ConcurrentDictionary<string, DiagnosticWriter> writers = new();
    internal static readonly JsonSerializerOptions Json = new()
    { Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    internal static Task<bool> FlushAsync(string folder) => writers.TryGetValue(Path.GetFullPath(folder), out var writer) ? writer.FlushAsync() : Task.FromResult(true);
    internal static DiagnosticWriter For(string folder) => writers.GetOrAdd(Path.GetFullPath(folder), f => new DiagnosticWriter(f));
    internal static void Record(string folder, DiagnosticEvent value) => For(folder).Record(value);
    internal static Task WriteAsync(string folder, AttemptSummary summary)
    {
        Record(folder, new(DiagnosticArea.Runtime, DiagnosticCode.Summary) { Operation = summary.Id, Streaming = summary.Streaming,
            Retry = summary.Retry, Outcome = summary.Outcome, Failure = summary.Failure, ResultPanel = summary.DeliveryFallback,
            ElapsedMs = summary.Stages.GetValueOrDefault(AttemptStage.Finished), Correction = summary.Correction, Summary = summary });
        return For(folder).FlushAsync();
    }
    internal static Task WriteReadyFailureAsync(string folder, ReadyFailureDiagnostic d)
    { Record(folder, new(DiagnosticArea.Microphone, DiagnosticCode.Failed) { Phase = d.Phase, HResult = d.HResult, Error = d.Error switch { ReadyFailureCategory.InvalidOperation => DiagnosticError.InvalidOperation, ReadyFailureCategory.Disposed => DiagnosticError.Disposed,
        ReadyFailureCategory.Timeout => DiagnosticError.Timeout, ReadyFailureCategory.Io => DiagnosticError.Io, ReadyFailureCategory.AccessDenied => DiagnosticError.AccessDenied, _ => DiagnosticError.Other } }); return For(folder).FlushAsync(); }
    internal static Task WriteConnectionAsync(string folder, StandbyState state)
    { Record(folder, new(DiagnosticArea.Connection, DiagnosticCode.StandbyChanged) { Connection = state }); return Task.CompletedTask; }
    internal static Task<PerformanceSnapshot> PerformanceAsync(string folder, bool clear = false) => For(folder).PerformanceAsync(clear);
    internal static Task<DiagnosticExportResult> ExportAsync(string folder, string destination, DiagnosticContext? context = null)
        => DiagnosticWriter.ExportAsync(folder, destination, writers.GetValueOrDefault(Path.GetFullPath(folder)), context);
    // A CLI export is read-only against diagnostics and never starts a runtime session/marker.
    internal static int RunExport(string[] args)
    {
        if (args.Length != 2 || args[0] != "--export-diagnostics" || string.IsNullOrWhiteSpace(args[1]))
        { Console.Error.WriteLine("Usage: --export-diagnostics <file.zip>"); return 2; }
        try { return ExportAsync(Settings.Folder, args[1]).GetAwaiter().GetResult().Complete ? 0 : 3; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { Console.Error.WriteLine("Diagnostics export failed: " + DiagnosticEvent.Classify(error)); return 1; }
    }
}

internal sealed class DiagnosticWriter
{
    internal const int MaxRecordBytes = 64 * 1024;
    internal const int FileBytes = 1024 * 1024, FileCount = 10, QueueCapacity = 512;
    internal static readonly TimeSpan FlushBudget = TimeSpan.FromSeconds(2);
    readonly string directory;
    readonly Channel<Work> queue;
    readonly Task worker;
    readonly int fileBytes, fileCount;
    readonly object enqueueGate = new();
    readonly Guid session = Guid.NewGuid();
    readonly PerformanceStore performance;
    readonly HashSet<Guid> activeAttempts = [];
    internal sealed class PerformanceQuery(bool clear)
    {
        internal readonly bool Clear = clear;
        internal readonly TaskCompletionSource<PerformanceSnapshot> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int state; // 0 queued, 1 running, 2 expired; executing clear must return a definite result.
        internal bool Start() => Interlocked.CompareExchange(ref state, 1, 0) == 0;
        internal void Expire() { if (Interlocked.CompareExchange(ref state, 2, 0) == 0) Completion.TrySetException(new TimeoutException()); }
    }
    long sequence, dropped, writeFailures;
    DiagnosticError lastWriteError;
    bool sessionStarted, sessionEnded;
    sealed record Work(DiagnosticEnvelope? Envelope = null, TaskCompletionSource<bool>? Barrier = null, bool Start = false, bool End = false, PerformanceQuery? Query = null);
    internal DiagnosticWriter(string folder, int capacity = QueueCapacity, int fileBytes = FileBytes, int fileCount = FileCount)
    {
        performance = new PerformanceStore(folder);
        directory = Path.Combine(folder, "diagnostics"); this.fileBytes = fileBytes; this.fileCount = fileCount;
        queue = Channel.CreateBounded<Work>(new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        worker = Task.Run(WriteLoopAsync);
    }
    internal DiagnosticHealth Health => new(Interlocked.Read(ref dropped), Interlocked.Read(ref writeFailures), lastWriteError);
    internal void StartSession()
    {
        lock (enqueueGate)
        {
            if (sessionStarted) return;
            sessionStarted = true;
            Enqueue(new(DiagnosticArea.Runtime, DiagnosticCode.Started), start: true);
        }
    }
    internal void Record(DiagnosticEvent value)
    {
        if (!DiagnosticSafety.Valid(value)) { Interlocked.Increment(ref dropped); return; }
        lock (enqueueGate)
        {
            if (value.Operation is { } id)
            {
                if (value.Configuration is not null) activeAttempts.Add(id);
                if (value.Summary is not null) activeAttempts.Remove(id);
            }
            Enqueue(value);
        }
    }
    void Enqueue(DiagnosticEvent value, bool start = false, bool end = false)
    {
        var envelope = new DiagnosticEnvelope(1, session, ++sequence, DateTimeOffset.UtcNow,
            DiagnosticSafety.Identifier(DictationTrace.BuildIdentity) ?? "unknown", value, Interlocked.Read(ref dropped), Interlocked.Read(ref writeFailures));
        if (!queue.Writer.TryWrite(new(envelope, Start: start, End: end))) Interlocked.Increment(ref dropped);
    }
    internal async Task<bool> EndSessionAsync()
    {
        lock (enqueueGate)
        {
            if (!sessionEnded && sessionStarted) { sessionEnded = true; Enqueue(new(DiagnosticArea.Runtime, DiagnosticCode.NormalExit), end: true); }
        }
        return await FlushAsync().ConfigureAwait(false);
    }
    internal async Task<bool> FlushAsync()
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var budget = new CancellationTokenSource(FlushBudget);
        try { await queue.Writer.WriteAsync(new(Barrier: completion), budget.Token).ConfigureAwait(false); return await completion.Task.WaitAsync(budget.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }
    internal async Task<PerformanceSnapshot> PerformanceAsync(bool clear = false)
    {
        var query = new PerformanceQuery(clear);
        using var budget = new CancellationTokenSource(FlushBudget);
        using var expiry = budget.Token.Register(query.Expire);
        try { await queue.Writer.WriteAsync(new(Query: query), budget.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { query.Expire(); }
        return await query.Completion.Task.ConfigureAwait(false);
    }
    PerformanceSnapshot ReadPerformance()
    {
        HashSet<Guid> active;
        lock (enqueueGate) active = new(activeAttempts);
        var snapshot = performance.Read(active, session);
        return snapshot with { Dropped = snapshot.Dropped + Health.Dropped, WriteFailures = snapshot.WriteFailures + Health.WriteFailures };
    }
    async Task WriteLoopAsync()
    {
        await foreach (var work in queue.Reader.ReadAllAsync())
        {
            if (work.Query is { } query)
            {
                if (!query.Start()) continue;
                try
                {
                    if (query.Clear) performance.Clear();
                    query.Completion.TrySetResult(ReadPerformance());
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { query.Completion.TrySetException(error); }
                continue;
            }
            if (work.Barrier is { } barrier)
            {
                try { if (Directory.Exists(directory)) File.WriteAllText(Path.Combine(directory, "health.json"), JsonSerializer.Serialize(Health, LocalDiagnostics.Json)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Interlocked.Increment(ref writeFailures); lastWriteError = DiagnosticEvent.Classify(error); }
                barrier.TrySetResult(true); continue;
            }
            // Persist performance independently: a failure in detailed logs must not discard its summary.
            try { performance.Append(work.Envelope!); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Interlocked.Increment(ref writeFailures); lastWriteError = DiagnosticEvent.Classify(error); }
            try
            {
                Directory.CreateDirectory(directory);
                if (work.Start)
                {
                    Prune();
                    performance.Prune();
                    var marker = Path.Combine(directory, "active-session.json");
                    if (File.Exists(marker))
                    {
                        try
                        {
                            var previous = JsonSerializer.Deserialize<Guid>(File.ReadAllText(marker), LocalDiagnostics.Json);
                            Append(work.Envelope! with { Sequence = 0, Event = new(DiagnosticArea.Runtime, DiagnosticCode.PreviousSessionUnclean) { PreviousSession = previous } });
                        }
                        catch (JsonException) { Interlocked.Increment(ref writeFailures); lastWriteError = DiagnosticError.InvalidData; }
                    }
                    File.WriteAllText(marker, JsonSerializer.Serialize(session));
                }
                Append(work.Envelope!);
                if (work.End) File.Delete(Path.Combine(directory, "active-session.json"));
                // Persist counters after a queue overrun or an earlier write failure, so a later CLI export sees them.
                File.WriteAllText(Path.Combine(directory, "health.json"), JsonSerializer.Serialize(Health, LocalDiagnostics.Json));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Interlocked.Increment(ref writeFailures); lastWriteError = DiagnosticEvent.Classify(error); }
        }
    }
    void Prune()
    {
        for (int i = 0; i < fileCount; i++)
        {
            string path = Path.Combine(directory, $"events-{i}.jsonl");
            if (!File.Exists(path)) continue;
            // Owned files are capacity bounded; expired rows are removed even from a quiet current file.
            if (new FileInfo(path).Length > fileBytes + MaxRecordBytes) { File.Delete(path); Interlocked.Increment(ref writeFailures); lastWriteError = DiagnosticError.InvalidData; continue; }
            var retained = new List<string>(); bool changed = false;
            foreach (string line in File.ReadLines(path))
            {
                try
                {
                    var value = JsonSerializer.Deserialize<DiagnosticEnvelope>(line, LocalDiagnostics.Json);
                    if (value is not null && value.At < DateTimeOffset.UtcNow.AddDays(-7)) { changed = true; continue; }
                }
                catch (JsonException) { /* Preserve malformed rows so the export reports them. */ }
                retained.Add(line);
            }
            if (changed) File.WriteAllLines(path, retained, new UTF8Encoding(false));
        }
    }
    void Append(DiagnosticEnvelope envelope)
    {
        string line = JsonSerializer.Serialize(envelope, LocalDiagnostics.Json) + "\n";
        string path = Path.Combine(directory, "events-0.jsonl");
        if (File.Exists(path) && File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-7)) File.Delete(path);
        if (File.Exists(path) && new FileInfo(path).Length + Encoding.UTF8.GetByteCount(line) > fileBytes)
        {
            for (int i = fileCount - 1; i >= 1; i--)
            {
                string previous = Path.Combine(directory, $"events-{i - 1}.jsonl");
                if (File.Exists(previous)) File.Move(previous, Path.Combine(directory, $"events-{i}.jsonl"), true);
            }
            File.Delete(path);
        }
        // Only these exact, owned filenames are retained/cleaned.
        for (int i = 1; i < fileCount; i++)
        {
            string old = Path.Combine(directory, $"events-{i}.jsonl");
            if (File.Exists(old) && File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-7)) File.Delete(old);
        }
        File.AppendAllText(path, line, Encoding.UTF8);
    }
    internal static async Task<DiagnosticExportResult> ExportAsync(string folder, string destination, DiagnosticWriter? writer, DiagnosticContext? context)
    {
        bool flushed = writer is not null && await writer.FlushAsync();
        PerformanceSnapshot stats;
        try { stats = writer is null ? await Task.Run(() => new PerformanceStore(folder).Read()) : await writer.PerformanceAsync(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException)
        { stats = new([], Unreadable: 1); }
        var directory = Path.Combine(folder, "diagnostics");
        int events = 0, rejected = 0, unreadable = 0, files = 0;
        long sequenceGaps = 0;
        var lastSequence = new Dictionary<Guid, long>();
        var observedDropped = new Dictionary<Guid, long>();
        var observedWriteFailures = new Dictionary<Guid, long>();
        DateTimeOffset? oldest = null, newest = null;
        bool retainedWindowStartsMidSession = false;
        var health = writer?.Health;
        bool marker = File.Exists(Path.Combine(directory, "active-session.json"));
        if (health is null)
        {
            try
            {
                string path = Path.Combine(directory, "health.json");
                if (File.Exists(path))
                {
                    if (new FileInfo(path).Length > 4096) { unreadable++; }
                    else
                    {
                        health = JsonSerializer.Deserialize<DiagnosticHealth>(await File.ReadAllTextAsync(path), LocalDiagnostics.Json);
                        if (health is not null && (!Enum.IsDefined(health.LastWriteError) || health.Dropped < 0 || health.WriteFailures < 0)) { health = null; unreadable++; }
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { unreadable++; }
        }
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        DiagnosticExportResult result;
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("events.jsonl", CompressionLevel.Optimal);
                using (var output = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                for (int i = FileCount - 1; i >= 0; i--)
                {
                    string path = Path.Combine(directory, $"events-{i}.jsonl");
                    if (!File.Exists(path)) continue;
                    files++;
                    try
                    {
                        // Read at most the configured capacity. A live CLI snapshot can end with a partial line.
                        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        if (input.Length > FileBytes + MaxRecordBytes) { rejected++; continue; }
                        using var reader = new StreamReader(input);
                        while (await reader.ReadLineAsync() is { } line)
                        {
                            if (Encoding.UTF8.GetByteCount(line) > MaxRecordBytes) { rejected++; continue; }
                            try
                            {
                                var value = JsonSerializer.Deserialize<DiagnosticEnvelope>(line, LocalDiagnostics.Json);
                                if (value is null || value.Schema != 1 || value.Session == Guid.Empty || value.Sequence < 0 || value.Dropped < 0 || value.WriteFailures < 0 || !DiagnosticSafety.Valid(value.Event)
                                    || DiagnosticSafety.Identifier(value.Build) is null) { rejected++; continue; }
                                if (value.At < DateTimeOffset.UtcNow.AddDays(-7)) continue;
                                if (lastSequence.TryGetValue(value.Session, out long previous)) sequenceGaps += Math.Max(0, value.Sequence - previous - 1);
                                else if (value.Sequence > 1) retainedWindowStartsMidSession = true;
                                lastSequence[value.Session] = value.Sequence;
                                observedDropped[value.Session] = Math.Max(observedDropped.GetValueOrDefault(value.Session), value.Dropped);
                                observedWriteFailures[value.Session] = Math.Max(observedWriteFailures.GetValueOrDefault(value.Session), value.WriteFailures);
                                oldest = oldest is null || value.At < oldest ? value.At : oldest;
                                newest = newest is null || value.At > newest ? value.At : newest;
                                await output.WriteLineAsync(JsonSerializer.Serialize(value, LocalDiagnostics.Json)); events++;
                            }
                            catch (JsonException) { rejected++; }
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { unreadable++; }
                }
                var statistics = zip.CreateEntry("performance.jsonl");
                using (var output = new StreamWriter(statistics.Open(), new UTF8Encoding(false)))
                    foreach (var stat in stats.Entries) await output.WriteLineAsync(JsonSerializer.Serialize(stat.Record, LocalDiagnostics.Json));
                bool complete = !stats.HasGaps && !stats.Entries.Any(e => e.Outcome is PerformanceOutcome.Incomplete or PerformanceOutcome.Active) && writer is not null && flushed && health is { Dropped: 0, WriteFailures: 0 } && rejected == 0 && unreadable == 0 && files > 0 && sequenceGaps == 0 && observedDropped.Values.All(v => v == 0) && observedWriteFailures.Values.All(v => v == 0);
                var manifest = zip.CreateEntry("manifest.json");
                using (var output = manifest.Open())
                    await JsonSerializer.SerializeAsync(output, new
                    {
                        Performance = new { Records = stats.Entries.Count, stats.Oldest, stats.Newest, stats.Rejected, stats.Unreadable, stats.Dropped, stats.WriteFailures, stats.CapacityLimited,
                            RetentionDays = PerformanceStore.RetentionDays, MaxLogBytes = 16 * 1024 * 1024,
                            Incomplete = stats.Entries.Count(e => e.Outcome == PerformanceOutcome.Incomplete), Active = stats.Entries.Count(e => e.Outcome == PerformanceOutcome.Active) },
                        Schema = 1, ExportedAt = DateTimeOffset.UtcNow, Build = DiagnosticSafety.Identifier(DictationTrace.BuildIdentity) ?? "unknown",
                        OS = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Other",
                        OSVersion = Environment.OSVersion.Version.ToString(), Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                        Context = context, Collection = writer is null ? "disk_snapshot_no_cross_process_flush" : "current_process",
                        FlushCompleted = flushed, Complete = complete, Events = events, RejectedRecords = rejected,
                        UnreadableFiles = unreadable, LogFiles = files, Health = health, ActiveSessionMarkerPresent = marker,
                        OldestEventAt = oldest, NewestEventAt = newest, SequenceGaps = sequenceGaps,
                        RetainedWindowStartsMidSession = retainedWindowStartsMidSession,
                        ObservedDropped = observedDropped.Values.Sum(), ObservedWriteFailures = observedWriteFailures.Values.Sum(),
                        ContextCollected = context is not null,
                        RetentionDays = 7, MaxLogBytes = FileBytes * FileCount,
                        IncludesSoftwareIdentifiers = true,
                        Limitations = "PasteDispatched records OS event dispatch, not target acceptance. Missing normal exit means unclean termination, not confirmed crash. Native crashes/forced termination may have no final event. Unobserved task exceptions are nonfatal notifications and may be delayed until task collection. Legacy logs and personal data are excluded."
                    }, LocalDiagnostics.Json);
                result = new(complete, events, rejected, flushed);
            }
            File.Move(temporary, destination, true);
            return result;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
