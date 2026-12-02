namespace Verbic;

internal sealed record ConnectionCheckResult(bool CorrectionAvailable);

internal static class ConnectionCheck
{
    // Both probes own and release their resources before this task completes, including failure
    // and cancellation. ASR errors propagate to the settings page's existing detailed error path.
    public static async Task<ConnectionCheckResult> RunAsync(Func<CancellationToken, Task> recognition,
        Func<CancellationToken, Task<CorrectionResult>> correction, CancellationToken token)
    {
        Task asr = recognition(token);
        Task<CorrectionResult> text = correction(token);
        try { await Task.WhenAll(asr, text); }
        finally
        {
            // Closing settings can cancel while ASR has already failed and text is still releasing.
            // Keep caller cancellation authoritative, after both resource owners have finished.
            token.ThrowIfCancellationRequested();
        }
        return new((await text).Outcome == CorrectionOutcome.Success);
    }
}
