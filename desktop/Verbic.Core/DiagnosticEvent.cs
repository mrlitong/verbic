using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Verbic;

internal enum DiagnosticArea { Runtime, Shortcut, Microphone, Recognition, Correction, Delivery, History, Settings, Connection, Permission }
internal enum DiagnosticCode { Started, Stage, Completed, Cancelled, Failed, PreviousSessionUnclean, NormalExit, FatalException, UnobservedTaskException, StandbyChanged, Summary, MissingCredential, StreamFallback, ActivationDisposition }
internal enum ActivationDisposition { Rejected, Deferred, Replaced, Consumed, Expired }
internal enum ActivationReason { Processing, AudioReleasePending, CandidateCancelled, Escape, Superseded, CleanupDeadline, BridgePaused, FailureCleanup, CandidateMismatch }
internal enum DiagnosticError { None, Cancelled, Timeout, AccessDenied, Io, Http, Transport, InvalidData, InvalidOperation, Disposed, Other }
internal enum ProviderCode { Unknown, InvalidApiKey, AccessDenied, Throttled, InternalError, InvalidParameter, NoWords }
internal enum InputReason { None, ShortcutHeld, NoTarget, OwnApplication, TargetClosed, TargetChanged, RestrictedTarget, ClipboardChanged, ClipboardSnapshotFailed, ClipboardBusy, PasteRejected, PasteDispatched, RetryCard, Streaming, StreamingFallback, InputException }
internal enum AccessibilityStatus { NotInspected, Editable, Unknown, Restricted, Timeout, Failed }
internal enum StreamingInputFailure { ModifierHeld, FocusChanged, SelectionChanged, OriginChanged, PrefixChanged, ReplacementChanged, Inactive, DispatchRejected, EchoNotObserved, Unavailable, InputChanged }
internal enum ClipboardOperation { Snapshot, Write, Retain, Restore, Transfer }
internal enum ClipboardRestoreStatus { NotNeeded, Restored, Changed, Failed, Partial, Unavailable, Transferred }

// Closed categories and individually validated identifiers only. No arbitrary text field exists.
internal sealed record DiagnosticEvent(DiagnosticArea Area, DiagnosticCode Code)
{
    public string? ExceptionType { get; init; }
    public IReadOnlyList<string>? Stack { get; init; }
    public ShortcutDiagnosticKind? Shortcut { get; init; }
    public ShortcutDiagnosticReason? ShortcutReason { get; init; }
    public ShortcutDiagnosticSource? ShortcutSource { get; init; }
    public bool? ShortcutHeld { get; init; }
    public ShortcutActivationKind? ShortcutStage { get; init; }
    public ShortcutDiagnosticMode? ShortcutMode { get; init; }
    public ActivationDisposition? Activation { get; init; }
    public ActivationReason? ActivationReason { get; init; }
    public DateTimeOffset? SourceAt { get; init; }
    public long? Candidate { get; init; }
    public Guid? Operation { get; init; }
    public AttemptStage? Stage { get; init; }
    public long? ElapsedMs { get; init; }
    public DiagnosticError Error { get; init; }
    public int? HResult { get; init; }
    public int? HttpStatus { get; init; }
    public ProviderCode? Provider { get; init; }
    public string? RequestId { get; init; }
    public InputReason? Input { get; init; }
    public AccessibilityStatus? Accessibility { get; init; }
    public int? AccessibilityNativeStatus { get; init; }
    public int? ControlType { get; init; }
    public int? FocusFlags { get; init; }
    public bool? KeyboardFocus { get; init; }
    public ClipboardRestoreStatus? ClipboardRestore { get; init; }
    public ClipboardOperation? ClipboardOperation { get; init; }
    public int? ClipboardBudgetMs { get; init; }
    public long? ClipboardElapsedMs { get; init; }
    public bool? PasteDispatched { get; init; }
    public bool? ResultPanel { get; init; }
    public bool? StreamingWriteAttempted { get; init; }
    public StreamingInputFailure? StreamingFailure { get; init; }
    public bool? StreamingTerminal { get; init; }
    public bool? HistoryWarning { get; init; }
    public bool? AudioWarning { get; init; }
    public string? Application { get; init; }
    public bool? Streaming { get; init; }
    public bool? Retry { get; init; }
    public long? Bytes { get; init; }
    public long? Frames { get; init; }
    public AttemptOutcome? Outcome { get; init; }
    public FailureKind? Failure { get; init; }
    public CorrectionOutcome? Correction { get; init; }
    public StandbyState? Connection { get; init; }
    public int? Phase { get; init; }
    public AttemptConfiguration? Configuration { get; init; }
    public AttemptSummary? Summary { get; init; }
    public Guid? PreviousSession { get; init; }
    public static DiagnosticEvent FailureEvent(DiagnosticArea area, Exception error) => new(area, DiagnosticCode.Failed)
    {
        Error = Classify(error), HResult = error.HResult,
        ExceptionType = DiagnosticSafety.Symbol(error.GetType().FullName), Stack = DiagnosticSafety.Stack(error),
        HttpStatus = error is ICloudFailure cloud ? cloud.HttpStatus : error is HttpRequestException { StatusCode: { } status } ? (int)status : null,
        Provider = (error as ICloudFailure)?.Provider, RequestId = DiagnosticSafety.RequestId((error as ICloudFailure)?.RequestId)
    };
    internal static DiagnosticError Classify(Exception error) => error switch
    {
        OperationCanceledException => DiagnosticError.Cancelled,
        TimeoutException => DiagnosticError.Timeout,
        UnauthorizedAccessException => DiagnosticError.AccessDenied,
        HttpRequestException => DiagnosticError.Http,
        WebSocketException => DiagnosticError.Transport,
        JsonException or InvalidDataException => DiagnosticError.InvalidData,
        IOException => DiagnosticError.Io,
        ObjectDisposedException => DiagnosticError.Disposed,
        InvalidOperationException => DiagnosticError.InvalidOperation,
        _ => DiagnosticError.Other,
    };
}

internal static partial class DiagnosticSafety
{
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9 ._+-]{0,127}\z", RegexOptions.CultureInvariant)] private static partial Regex IdentifierPattern();
    [GeneratedRegex(@"\A(?:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F]{16,64})\z", RegexOptions.CultureInvariant)] private static partial Regex RequestPattern();
    internal static string? Symbol(string? value) => value is { Length: > 0 and <= 200 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '`' or '<' or '>') ? value : null;
    internal static IReadOnlyList<string> Stack(Exception error) => new System.Diagnostics.StackTrace(error, false).GetFrames()
        .Select(f => f.GetMethod()).Where(m => m?.DeclaringType?.Assembly.GetName().Name is { } a && (a == "Verbic" || a.StartsWith("Verbic.", StringComparison.Ordinal)))
        .Select(m => Symbol(m!.DeclaringType!.FullName + "." + m.Name)).OfType<string>().Take(8).ToArray();
    internal static string? Identifier(string? value) => value is not null && IdentifierPattern().IsMatch(value) ? value : null;
    internal static string? RequestId(string? value) => value is not null && RequestPattern().IsMatch(value) ? value : null;
    internal static ProviderCode Provider(string? code) => code switch
    {
        "InvalidApiKey" or "invalid_api_key" => ProviderCode.InvalidApiKey,
        "AccessDenied" or "access_denied" or "AccessDenied.Unpurchased" => ProviderCode.AccessDenied,
        "Throttling" or "Throttling.RateQuota" or "Throttling.AllocationQuota" or "rate_limit_exceeded" => ProviderCode.Throttled,
        "InternalError" or "InternalError.Algo" or "internal_error" => ProviderCode.InternalError,
        "InvalidParameter" or "InvalidParameter.Length" => ProviderCode.InvalidParameter,
        _ => ProviderCode.Unknown,
    };
    internal static ProviderCode Provider(JsonElement root) => root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? Provider(code.GetString()) : ProviderCode.Unknown;
    internal static string? RequestId(JsonElement root) => root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("request_id", out var id) && id.ValueKind == JsonValueKind.String ? RequestId(id.GetString()) : null;
    internal static bool Valid(DiagnosticEvent? e) => e is not null && Enum.IsDefined(e.Area) && Enum.IsDefined(e.Code) && Enum.IsDefined(e.Error)
        && Valid(e.StreamingFailure) && Valid(e.Stage) && Valid(e.Provider) && Valid(e.Input) && Valid(e.Accessibility) && Valid(e.ClipboardRestore) && Valid(e.ClipboardOperation) && (e.ClipboardBudgetMs is null or >= 0 and <= 10000) && (e.ClipboardElapsedMs is null or >= 0)
        && Valid(e.Activation) && Valid(e.ActivationReason) && Valid(e.Shortcut) && Valid(e.ShortcutReason) && Valid(e.ShortcutSource) && Valid(e.ShortcutStage) && Valid(e.ShortcutMode)
        && (e.ExceptionType is null || Symbol(e.ExceptionType) is not null) && (e.Stack is null || e.Stack.Count <= 8 && e.Stack.All(s => Symbol(s) is not null))
        && Valid(e.Outcome) && Valid(e.Failure) && Valid(e.Correction) && Valid(e.Connection)
        && (e.RequestId is null || RequestId(e.RequestId) is not null)
        && (e.Application is null || Identifier(e.Application) is not null)
        && (e.HttpStatus is null or >= 100 and <= 599)
        && (e.Configuration is null || ValidConfiguration(e.Configuration))
        && (e.Summary is null || ValidSummary(e.Summary));
    internal static bool ValidConfiguration(AttemptConfiguration c) => Enum.IsDefined(c.Strategy) && Identifier(c.Model) is not null && (c.CorrectionModel is null || Identifier(c.CorrectionModel) is not null);
    internal static bool ValidSummary(AttemptSummary s) => Identifier(s.Build) is not null && Enum.IsDefined(s.Outcome) && Enum.IsDefined(s.Failure)
        && Identifier(s.Model) is not null && (s.CorrectionModel is null || Identifier(s.CorrectionModel) is not null)
        && (s.Configuration is null || ValidConfiguration(s.Configuration))
        && (s.CorrectionRequestId is null || RequestId(s.CorrectionRequestId) is not null)
        && (s.DeliveryReason is null || Enum.TryParse<InputReason>(s.DeliveryReason, out var reason) && Enum.IsDefined(reason))
        && Valid(s.Correction) && s.Stages is not null && s.Stages.Count <= 64 && s.Stages.Keys.All(k => Enum.IsDefined(k))
        && s.Recognition is not null && s.Recognition.Count <= 64 && s.Recognition.All(t => t is not null && RequestId(t.TaskId) is not null
            && (t.RequestId is null || RequestId(t.RequestId) is not null) && (t.HttpStatus is null or >= 100 and <= 599));
    static bool Valid<T>(T? value) where T : struct, Enum => value is null || Enum.IsDefined(value.Value);
}
