namespace Verbic;

public enum RecognitionStrategy { Unknown, Batch, Continuous, Sentences }
public sealed record AttemptConfiguration(bool Streaming, bool Polish, bool ContextEnhancement, Guid? CredentialRevision, RecognitionStrategy Strategy)
{
    public string? CorrectionModel { get; init; } = !Streaming && Polish ? TranscriptCorrection.Model : null;
    public string Model { get; init; } = Streaming ? DashScopeSession.Model : BatchRecognition.Model;
}

internal enum PerformanceOutcome { Completed, Failed, Cancelled, Active, Incomplete }
internal enum AudioDurationGroup { All, Short, Medium, Long, Unknown }
internal sealed record PerformanceRecord(int Schema, Guid Session, Guid Id, DateTimeOffset At, string Build,
    AttemptConfiguration Configuration, bool Retry, AttemptSummary? Summary)
{
    public long Dropped { get; init; }
    public long WriteFailures { get; init; }
}
internal sealed record PerformanceEntry(PerformanceRecord Record, bool Active = false)
{
    public Guid Id => Record.Id;
    public AttemptSummary? Summary => Record.Summary;
    public PerformanceOutcome Outcome => Summary?.Outcome switch
    {
        AttemptOutcome.Success => PerformanceOutcome.Completed,
        AttemptOutcome.Failure => PerformanceOutcome.Failed,
        AttemptOutcome.Cancelled => PerformanceOutcome.Cancelled,
        _ => Active ? PerformanceOutcome.Active : PerformanceOutcome.Incomplete
    };
    public double? AudioSeconds => Summary is { CapturedBytes: > 0 } s ? s.CapturedBytes / (double)BatchRecognition.BytesPerSecond : null;
    public double? Stage(AttemptStage from, AttemptStage to) => Summary is { } s
        && s.Stages.TryGetValue(from, out long start) && s.Stages.TryGetValue(to, out long end) && end >= start ? end - start : null;
    internal AttemptStage DeliveryEnd => Summary?.Stages.ContainsKey(AttemptStage.PasteDispatched) == true ? AttemptStage.PasteDispatched : AttemptStage.DeliveryFinished;
    public double? DeliveryWait => Stage(AttemptStage.DeliveryStarted, DeliveryEnd);
    public double? FinishWait => Outcome == PerformanceOutcome.Completed && !Record.Retry ? Stage(AttemptStage.StopRequested, DeliveryEnd) : null;
    public double? RecognitionWait => Record.Configuration.Streaming ? Stage(AttemptStage.StopRequested, AttemptStage.Recognized) : Summary?.RecognitionWaitMs;
    public double? FirstResultWait => Stage(AttemptStage.Confirmed, AttemptStage.FirstResult);
    public double? CorrectionWait => Stage(AttemptStage.CorrectionStarted, AttemptStage.CorrectionFinished);
    public bool CorrectionFallback => Summary?.Correction is { } correction && correction != CorrectionOutcome.Success;
    public bool InputError => Summary?.DeliveryReason is nameof(InputReason.ClipboardSnapshotFailed) or nameof(InputReason.ClipboardBusy) or nameof(InputReason.PasteRejected) or nameof(InputReason.InputException);
    public AudioDurationGroup DurationGroup => AudioSeconds is not { } seconds ? AudioDurationGroup.Unknown : seconds < 10 ? AudioDurationGroup.Short : seconds < 30 ? AudioDurationGroup.Medium : AudioDurationGroup.Long;
}
internal sealed record PerformanceSnapshot(IReadOnlyList<PerformanceEntry> Entries, int Rejected = 0, int Unreadable = 0,
    long Dropped = 0, long WriteFailures = 0, bool CapacityLimited = false)
{
    public bool HasGaps => Rejected > 0 || Unreadable > 0 || Dropped > 0 || WriteFailures > 0 || CapacityLimited;
    public DateTimeOffset? Oldest => Entries.Count == 0 ? null : Entries.Min(e => e.Record.At);
    public DateTimeOffset? Newest => Entries.Count == 0 ? null : Entries.Max(e => e.Record.At);
}
internal sealed record PerformanceMetrics(int Total, int Completed, int Failed, int Cancelled, int Active, int Incomplete,
    int Timeouts, int CorrectionFallbacks, int InputErrors, int Cards, int WaitSamples, double? Median, double? P95)
{
    public double? CompletionRate => Completed + Failed == 0 ? null : Completed * 100d / (Completed + Failed);
}
internal static class PerformanceStatistics
{
    internal static PerformanceEntry[] Filter(PerformanceSnapshot snapshot, DateTimeOffset now, int days, bool streaming,
        AudioDurationGroup duration = AudioDurationGroup.All, bool includeRetries = false) => snapshot.Entries.Where(e =>
            e.Record.At.LocalDateTime.Date >= now.LocalDateTime.Date.AddDays(1 - days) && e.Record.At <= now
            && e.Record.Configuration.Streaming == streaming && (includeRetries || !e.Record.Retry)
            && (duration == AudioDurationGroup.All || e.DurationGroup == duration)).OrderByDescending(e => e.Record.At).ToArray();
    internal static double? Percentile(IEnumerable<double?> source, double fraction, int minimum = 1)
    {
        var values = source.OfType<double>().Where(v => double.IsFinite(v) && v >= 0).Order().ToArray();
        if (values.Length < minimum) return null;
        if (fraction == .5) return (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
        return values[Math.Max(0, (int)Math.Ceiling(values.Length * fraction) - 1)];
    }
    internal static PerformanceMetrics Metrics(IReadOnlyList<PerformanceEntry> entries) => new(entries.Count,
        entries.Count(e => e.Outcome == PerformanceOutcome.Completed), entries.Count(e => e.Outcome == PerformanceOutcome.Failed),
        entries.Count(e => e.Outcome == PerformanceOutcome.Cancelled), entries.Count(e => e.Outcome == PerformanceOutcome.Active),
        entries.Count(e => e.Outcome == PerformanceOutcome.Incomplete), entries.Count(e => e.Summary?.Failure == FailureKind.Timeout),
        entries.Count(e => e.CorrectionFallback), entries.Count(e => e.InputError), entries.Count(e => e.Summary?.DeliveryFallback == true),
        entries.Count(e => e.FinishWait is not null), Percentile(entries.Select(e => e.FinishWait), .5), Percentile(entries.Select(e => e.FinishWait), .95, 20));
}
