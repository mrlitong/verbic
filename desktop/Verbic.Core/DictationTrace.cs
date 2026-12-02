using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace Verbic;

public enum AttemptStage { Started, Connected, Stopped, Recognized, Failed, AudioStopped, HistoryHandled, ResourcesReleased, DeliveryFinished, Finished, CorrectionStarted, CorrectionFinished, Candidate, Confirmed, MicrophoneOpening, MicrophoneStarted, FirstAudio, CancelRequested, CleanupStarted, RecognitionStarted, DeliveryStarted, StopRequested, FirstResult, PasteDispatched }
public enum AttemptOutcome { Success, Failure, Cancelled }
public enum FailureKind { None, Cancelled, Timeout, Transport, Delivery, Other }

public sealed record RecognitionTiming(string TaskId)
{
    public string? RequestId { get; set; }
    public int? HttpStatus { get; set; }
    public long? RequestedMs { get; set; }
    public long? ReadyMs { get; set; }
    public long? UploadFinishedMs { get; set; }
    public long? ResultMs { get; set; }
    public long Frames { get; set; }
    public long Bytes { get; set; }
    public double SendWaitMs { get; set; }
}

// Only numeric timings, generated IDs and closed categories enter this record.
public sealed record AttemptSummary(Guid Id, DateTimeOffset StartedAt, string Build, bool Streaming, bool Retry,
    AttemptOutcome Outcome, FailureKind Failure, bool HistoryWarning, bool DeliveryFallback, double HistoryWaitMs,
    IReadOnlyDictionary<AttemptStage, long> Stages, int Tasks, IReadOnlyList<RecognitionTiming> Recognition)
{
    public AttemptConfiguration? Configuration { get; init; }
    public double? RecognitionWaitMs { get; init; }
    public string? CorrectionRequestId { get; init; }
    public string? DeliveryReason { get; init; }
    public long CapturedFrames { get; init; }
    public long CapturedBytes { get; init; }
    public double? PressToConfirmationMs { get; init; }
    public double? PressToFirstAudioMs { get; init; }
    public CorrectionOutcome? Correction { get; init; }
    public int? CorrectionInputTokens { get; init; }
    public int? CorrectionOutputTokens { get; init; }
    public string? CorrectionModel { get; init; }
    public string Model { get; init; } = Streaming ? DashScopeSession.Model : BatchRecognition.Model;
}

public sealed class DictationTrace(bool streaming, bool retry)
{
    internal Action<DiagnosticEvent>? Sink { get; set; }
    internal Guid Id => id;
    internal void Emit(DiagnosticEvent value) => Sink?.Invoke(value with { Operation = id, ElapsedMs = ElapsedMs });
    internal void Error(DiagnosticArea area, Exception error) => Emit(DiagnosticEvent.FailureEvent(area, error));
    internal void Cloud(DiagnosticArea area, int? status, ProviderCode? code = null, string? requestId = null, DiagnosticError error = DiagnosticError.None)
        => Emit(new(area, error == DiagnosticError.None && (status is null or >= 200 and < 300) ? DiagnosticCode.Stage : DiagnosticCode.Failed)
        { HttpStatus = status, Provider = code, RequestId = DiagnosticSafety.RequestId(requestId), Error = error });
    public AttemptConfiguration? Configuration { get; set; }
    public double? RecognitionWaitMs { get; set; }
    public string? CorrectionRequestId { get; set; }
    public string? DeliveryReason { get; set; }
    public void Begin(AttemptConfiguration configuration)
    {
        Configuration = configuration;
        Emit(new(DiagnosticArea.Runtime, DiagnosticCode.Started) { Configuration = configuration, SourceAt = started, Streaming = streaming, Retry = retry });
    }
    public void RetryAudio(int bytes) => Interlocked.Exchange(ref capturedBytes, bytes);
    readonly long start = Stopwatch.GetTimestamp();
    readonly Guid id = Guid.NewGuid();
    readonly DateTimeOffset started = DateTimeOffset.UtcNow;
    readonly Dictionary<AttemptStage, long> stages = new() { [AttemptStage.Started] = 0 };
    readonly List<RecognitionTiming> recognition = [];
    int tasks;
    public double HistoryWaitMs { get; set; }
    public CorrectionOutcome? Correction { get; set; }
    public int? CorrectionInputTokens { get; set; }
    public int? CorrectionOutputTokens { get; set; }
    internal bool Finished { get; set; }
    long firstAudioAt, capturedFrames, capturedBytes;
    internal void AudioFrame(int bytes) { Interlocked.Increment(ref capturedFrames); Interlocked.Add(ref capturedBytes, bytes); }
    double? pressToConfirmationMs;
    long pressedAt;
    public void Confirm(long pressed, long confirmed)
    {
        pressedAt = pressed;
        if (pressed != 0) pressToConfirmationMs = Stopwatch.GetElapsedTime(pressed, confirmed).TotalMilliseconds;
        Mark(AttemptStage.Confirmed);
    }
    public void FirstAudio(long pressed, long at)
    {
        if (Interlocked.CompareExchange(ref firstAudioAt, at, 0) == 0) Emit(new(DiagnosticArea.Microphone, DiagnosticCode.Stage) { Stage = AttemptStage.FirstAudio });
    }
    public long ElapsedMs => (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    public void Mark(AttemptStage stage)
    {
        lock (stages) if (!stages.TryAdd(stage, ElapsedMs)) return;
        Emit(new(stage is AttemptStage.MicrophoneOpening or AttemptStage.MicrophoneStarted or AttemptStage.FirstAudio or AttemptStage.AudioStopped
            ? DiagnosticArea.Microphone : stage is AttemptStage.CorrectionStarted or AttemptStage.CorrectionFinished ? DiagnosticArea.Correction
            : stage is AttemptStage.DeliveryStarted or AttemptStage.DeliveryFinished or AttemptStage.PasteDispatched ? DiagnosticArea.Delivery : DiagnosticArea.Runtime, DiagnosticCode.Stage) { Stage = stage });
    }
    public RecognitionTiming AddTask(string taskId)
    {
        var timing = new RecognitionTiming(taskId);
        Emit(new(DiagnosticArea.Recognition, DiagnosticCode.Started) { RequestId = DiagnosticSafety.RequestId(taskId) });
        tasks++;
        // Bound a long dictation's diagnostic detail independently of its audio.
        if (recognition.Count < 64) recognition.Add(timing);
        return timing;
    }
    public AttemptSummary Complete(AttemptOutcome outcome, FailureKind failure, bool historyWarning, bool deliveryFallback)
    {
        Mark(AttemptStage.Finished);
        return new(id, started, BuildIdentity, streaming, retry, outcome, failure, historyWarning, deliveryFallback, HistoryWaitMs,
            new Dictionary<AttemptStage, long>(stages), tasks, recognition.Select(t => t with { }).ToArray())
        {
            Model = Configuration?.Model ?? (streaming ? DashScopeSession.Model : BatchRecognition.Model),
            Configuration = Configuration, RecognitionWaitMs = RecognitionWaitMs, CorrectionRequestId = CorrectionRequestId, DeliveryReason = DeliveryReason,
            CapturedFrames = Interlocked.Read(ref capturedFrames), CapturedBytes = Interlocked.Read(ref capturedBytes),
            PressToConfirmationMs = pressToConfirmationMs,
            Correction = Correction,
            CorrectionModel = Correction is null ? null : TranscriptCorrection.Model,
            CorrectionInputTokens = CorrectionInputTokens,
            CorrectionOutputTokens = CorrectionOutputTokens,
            PressToFirstAudioMs = pressedAt != 0 && Interlocked.Read(ref firstAudioAt) is var first && first != 0
                ? Stopwatch.GetElapsedTime(pressedAt, first).TotalMilliseconds : null
        };
    }
    public static FailureKind Classify(Exception error) => error switch
    {
        OperationCanceledException => FailureKind.Cancelled,
        TimeoutException => FailureKind.Timeout,
        System.Net.WebSockets.WebSocketException or System.Net.Http.HttpRequestException or IOException => FailureKind.Transport,
        _ => FailureKind.Other
    };
    internal static string BuildIdentity => typeof(DictationTrace).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
}
