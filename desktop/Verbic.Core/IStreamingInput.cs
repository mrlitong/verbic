namespace Verbic;

// A focused input target that can receive revisions while recognition is still running.
internal interface IStreamingInput
{
    // True before the first native edit attempt, even if dispatch or echo verification fails.
    bool MayHaveWritten { get; }
    bool RequiresSentenceRecognition => false;
    Task<bool> UpdateAsync(Transcript update, Func<bool> active, CancellationToken token);
}
