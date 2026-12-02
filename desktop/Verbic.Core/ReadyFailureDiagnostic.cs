namespace Verbic;

internal enum ReadyFailureEvent { ReadyFailed }
internal enum ReadyFailureCategory { InvalidOperation, Disposed, Timeout, Io, AccessDenied, Other }

// The detached microphone-ready continuation records categories, never exception text.
internal sealed record ReadyFailureDiagnostic(int Phase, ReadyFailureCategory Error, int HResult)
{
    public ReadyFailureEvent Event => ReadyFailureEvent.ReadyFailed;
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
    public int Process { get; init; } = Environment.ProcessId;
    public string Build => DictationTrace.BuildIdentity;
    internal static ReadyFailureDiagnostic From(int phase, Exception error) => new(phase, error switch
    {
        ObjectDisposedException => ReadyFailureCategory.Disposed,
        InvalidOperationException => ReadyFailureCategory.InvalidOperation,
        TimeoutException => ReadyFailureCategory.Timeout,
        System.IO.IOException => ReadyFailureCategory.Io,
        UnauthorizedAccessException => ReadyFailureCategory.AccessDenied,
        _ => ReadyFailureCategory.Other
    }, error.HResult);
}
