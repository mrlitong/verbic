namespace Verbic;

// Some compatible apps, including Weixin, expose only their top-level window to UIA.
// Append finalized sentences without deleting or selecting text that cannot be inspected.
internal sealed class CompatibleStreamingInput(Func<bool> unchanged, Func<string, InputDispatch>? write = null,
    Func<bool>? held = null, Func<int, Task>? delay = null) : IStreamingInput
{
    public bool MayHaveWritten { get; private set; }
    public bool RequiresSentenceRecognition => true;
    readonly Func<bool> held = held ?? Native.ModifiersHeld;
    readonly Func<string, InputDispatch> write = write ?? (text => Native.TypeText(text, 0));
    string inserted = "";

    public async Task<bool> UpdateAsync(Transcript update, Func<bool> active, CancellationToken token)
    {
        if (!active() || !unchanged()) return false;
        string confirmed = update.ConfirmedText;
        if (!confirmed.StartsWith(inserted, StringComparison.Ordinal)) return false;
        // Chat input receives plain text, never a Return character that could submit it.
        string addition = confirmed[inserted.Length..].Replace("\r\n", "\n").Replace('\r', '\n').Replace('\n', ' ');
        if (addition.Length == 0) return true;
        var keys = new KeyReleaseWait(delay);
        while (true)
        {
            if (!await keys.WaitAsync(held, () => active() && unchanged(), token)) return false;
            token.ThrowIfCancellationRequested();
            if (!active() || !unchanged()) return false;
            var dispatch = write(addition);
            if (dispatch == InputDispatch.Held)
            {
                if (!await keys.PauseAsync(token)) return false;
                continue;
            }
            MayHaveWritten = true;
            if (dispatch != InputDispatch.Sent) return false;
            break;
        }
        inserted = confirmed;
        return true;
    }
}
