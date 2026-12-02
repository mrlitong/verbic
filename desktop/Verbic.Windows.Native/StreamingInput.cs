using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace Verbic;

// Own only the transcription beside the caret, not the editor's document or terminal scrollback.
internal sealed class StreamingText(string before, string selected)
{
    string? insertedText;
    public string Text => insertedText ?? selected;
    public bool Inserted => insertedText is not null;
    public string ExpectedPrefix => before + (Inserted ? Text : "");
    public bool Matches(string prefix, string selection) => prefix.EndsWith(ExpectedPrefix, StringComparison.Ordinal)
        && selection == (Inserted ? "" : selected);
    public string PrefixAfter(string text) => before + text;
    public void Accept(string text) => insertedText = text;
    public (string Previous, string Next) Revision(string next)
    {
        int keep = 0;
        if (Inserted)
        {
            while (keep < Text.Length && keep < next.Length && Text[keep] == next[keep]) keep++;
            if (keep > 0 && char.IsHighSurrogate(Text[keep - 1])) keep--;
        }
        return (Text[keep..], next[keep..]);
    }
}

internal sealed class StreamingInput(AutomationElement element, TextPattern pattern, IntPtr window,
    StreamingText text, TextPatternRange origin, bool terminal, Action<DiagnosticEvent>? report = null, Func<bool>? inputUnchanged = null) : IStreamingInput
{
    public bool MayHaveWritten { get; private set; }
    internal static async Task<IStreamingInput?> CaptureAsync(Func<bool> inputUnchanged)
    {
        try
        {
            return await Task.Run<IStreamingInput?>(() =>
            {
                var window = Native.GetForegroundWindow();
                Native.GetWindowThreadProcessId(window, out uint process);
                if (window == IntPtr.Zero || process == Environment.ProcessId) return null;
                var element = AutomationElement.FocusedElement;
                using var application = Process.GetProcessById((int)process);
                return ForTarget(element, window, application.ProcessName, inputUnchanged,
                    e => LocalDiagnostics.Record(Settings.Folder, e));
            }).WaitAsync(TimeSpan.FromMilliseconds(800));
        }
        catch (Exception e) when (Unavailable(e)) { return null; }
    }

    Task<bool> IStreamingInput.UpdateAsync(Transcript update, Func<bool> active, CancellationToken token)
        => UpdateAsync(update.Text, active, token);

    internal static IStreamingInput? ForTarget(AutomationElement? element, IntPtr window, string application, Func<bool> inputUnchanged, Action<DiagnosticEvent>? report = null)
    {
        if (element is not null && (element.Current.IsPassword || !element.Current.IsEnabled)) return null;
        if (element?.Current.HasKeyboardFocus == true && ForElement(element, window, report: report, inputUnchanged: inputUnchanged) is { } tracked) return tracked;
        return DesktopInput.SupportsSentenceInput(application) && inputUnchanged()
            ? new CompatibleStreamingInput(() => Native.GetForegroundWindow() == window && inputUnchanged()) : null;
    }

    internal static StreamingInput? ForElement(AutomationElement element, IntPtr window, bool? terminalOverride = null, Action<DiagnosticEvent>? report = null, Func<bool>? inputUnchanged = null)
    {
        if (element.Current.IsPassword || !element.Current.IsEnabled || !DesktopInput.SupportsTextInput(element)
            || !element.TryGetCurrentPattern(TextPattern.Pattern, out var provider)) return null;
        var pattern = (TextPattern)provider;
        var selections = pattern.GetSelection();
        if (selections.Length != 1) return null;
        var selection = selections[0];
        bool terminal = terminalOverride ?? element.Current.ClassName == "TermControl";
        string selected = selection.GetText(-1);
        // Terminal selections highlight output for copying; they are not editing selections.
        if (terminal && selected.Length > 0) return null;
        var before = selection.Clone();
        before.MoveEndpointByRange(TextPatternRangeEndpoint.End, selection, TextPatternRangeEndpoint.Start);
        before.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -64);
        string prefix = before.GetText(-1);
        // A terminal can redraw the output above the prompt while its input stays unchanged.
        if (terminal) prefix = prefix[(prefix.LastIndexOfAny(['\r', '\n']) + 1)..];
        return new(element, pattern, window, new StreamingText(prefix, selected), selection.Clone(), terminal, report, inputUnchanged);
    }

    static string BeforeCaret(TextPatternRange selection, int length)
    {
        var prefix = selection.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, selection, TextPatternRangeEndpoint.Start);
        int missing = length;
        while (missing > 0)
        {
            int moved = prefix.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -missing);
            string value = prefix.GetText(-1);
            missing = length - value.Length;
            if (missing <= 0 || moved == 0) return value;
        }
        return "";
    }

    static bool PrefixMatches(TextPatternRange selection, string expected, bool terminal)
    {
        if (!terminal) return BeforeCaret(selection, expected.Length).EndsWith(expected, StringComparison.Ordinal);
        if (expected.Length == 0) return true;
        var prefix = selection.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, selection, TextPatternRangeEndpoint.Start);
        while (true)
        {
            int moved = prefix.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -Math.Max(64, expected.Length));
            bool? matches = TerminalText.MatchesSuffix(prefix.GetText(-1), expected);
            if (matches is not null) return matches.Value;
            if (moved == 0) return false;
        }
    }

    public async Task<bool> UpdateAsync(string value, Func<bool> active, CancellationToken token,
        Func<bool>? focused = null, Func<string, int, InputDispatch>? typeText = null,
        Func<bool>? held = null, Func<int, Task>? delay = null)
    {
        focused ??= Focused;
        held ??= Native.ModifiersHeld;
        typeText ??= (next, deletes) => Native.TypeText(next, deletes);
        var keys = new KeyReleaseWait(delay);
        bool Stop(StreamingInputFailure reason, Exception? error = null)
        {
            // Only closed categories: never include UIA text, transcript or exception messages.
            report?.Invoke(new(DiagnosticArea.Delivery, DiagnosticCode.StreamFallback)
            {
                StreamingFailure = reason, StreamingTerminal = terminal, StreamingWriteAttempted = MayHaveWritten,
                Error = error is null ? DiagnosticError.None : DiagnosticEvent.Classify(error), HResult = error?.HResult
            });
            return false;
        }
        try
        {
            var revision = text.Revision(value);
            TextPatternRange? selectedRange = null;
            while (true)
            {
                if (!await keys.WaitAsync(held, active, token)) return Stop(active() ? StreamingInputFailure.ModifierHeld : StreamingInputFailure.Inactive);
                var rejection = StreamingInputFailure.FocusChanged;
                var range = await Task.Run(() =>
                {
                    if (!InputUnchanged()) { rejection = StreamingInputFailure.InputChanged; return null; }
                    if (!focused()) return null;
                    var selections = pattern.GetSelection();
                    if (selections.Length != 1) { rejection = StreamingInputFailure.SelectionChanged; return null; }
                    var caret = selections[0];
                    // A late modifier may arrive after our Select. Revalidate that exact selection
                    // and its prefix after waiting, rather than selecting a stale range again.
                    if (selectedRange is not null)
                    {
                        rejection = StreamingInputFailure.ReplacementChanged;
                        string prefix = text.Inserted ? text.ExpectedPrefix[..^revision.Previous.Length] : text.ExpectedPrefix;
                        return caret.CompareEndpoints(TextPatternRangeEndpoint.Start, selectedRange, TextPatternRangeEndpoint.Start) == 0
                            && caret.CompareEndpoints(TextPatternRangeEndpoint.End, selectedRange, TextPatternRangeEndpoint.End) == 0
                            && caret.GetText(-1) == revision.Previous
                            && PrefixMatches(caret, prefix, terminal) ? caret : null;
                    }
                    if (!text.Inserted && text.ExpectedPrefix.Length == 0
                        && caret.CompareEndpoints(TextPatternRangeEndpoint.Start, origin, TextPatternRangeEndpoint.Start) != 0) { rejection = StreamingInputFailure.OriginChanged; return null; }
                    string observedSelection = caret.GetText(-1);
                    if (observedSelection != (text.Inserted ? "" : text.Text)
                        || !PrefixMatches(caret, text.ExpectedPrefix, terminal))
                    {
                        rejection = observedSelection != (text.Inserted ? "" : text.Text)
                            ? StreamingInputFailure.SelectionChanged : StreamingInputFailure.PrefixChanged;
                        return null;
                    }
                    if (terminal) return caret;
                    var replace = caret.Clone();
                    if (replace.GetText(-1).Length == 0)
                        while (replace.GetText(-1).Length < revision.Previous.Length
                            && replace.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -1) != 0) { }
                    rejection = StreamingInputFailure.ReplacementChanged;
                    return replace.GetText(-1) == revision.Previous ? replace : null;
                }).WaitAsync(TimeSpan.FromMilliseconds(800), token);
                if (range is null) return Stop(rejection);
                if (!active()) return Stop(StreamingInputFailure.Inactive);
                if (!focused()) return Stop(StreamingInputFailure.FocusChanged);
                if (!InputUnchanged()) return Stop(StreamingInputFailure.InputChanged);
                token.ThrowIfCancellationRequested();
                if (held())
                {
                    if (!await keys.PauseAsync(token)) return Stop(StreamingInputFailure.ModifierHeld);
                    continue;
                }
                int backspaces = terminal ? StringInfo.ParseCombiningCharacters(revision.Previous).Length
                    : revision.Previous.Length > 0 && revision.Next.Length == 0 ? 1 : 0;
                if (!terminal && revision.Previous.Length > 0 && selectedRange is null)
                {
                    MayHaveWritten = true;
                    range.Select();
                    selectedRange = range.Clone();
                }
                if (!active()) return Stop(StreamingInputFailure.Inactive);
                if (!focused()) return Stop(StreamingInputFailure.FocusChanged);
                if (!InputUnchanged()) return Stop(StreamingInputFailure.InputChanged);
                token.ThrowIfCancellationRequested();
                var dispatch = typeText(revision.Next, backspaces);
                if (dispatch == InputDispatch.Held)
                {
                    if (!await keys.PauseAsync(token)) return Stop(StreamingInputFailure.ModifierHeld);
                    continue;
                }
                if (revision.Next.Length > 0 || backspaces > 0) MayHaveWritten = true;
                if (dispatch != InputDispatch.Sent) return Stop(StreamingInputFailure.DispatchRejected);
                break;
            }
            string expected = text.PrefixAfter(value);
            for (int i = 0; i < 10; i++)
            {
                await Task.Delay(30, token);
                bool echoed = await Task.Run(() =>
                {
                    var selections = pattern.GetSelection();
                    return selections.Length == 1 && selections[0].GetText(-1).Length == 0
                        && PrefixMatches(selections[0], expected, terminal);
                }).WaitAsync(TimeSpan.FromMilliseconds(800), token);
                if (!active()) return Stop(StreamingInputFailure.Inactive);
                if (!focused()) return Stop(StreamingInputFailure.FocusChanged);
                if (!InputUnchanged()) return Stop(StreamingInputFailure.InputChanged);
                if (echoed) { text.Accept(value); return true; }
            }
            return Stop(StreamingInputFailure.EchoNotObserved);
        }
        catch (Exception e) when (Unavailable(e)) { return Stop(StreamingInputFailure.Unavailable, e); }
    }

    // A manual space inserted at a wrap is visually indistinguishable from layout padding.
    // Reuse the existing input observer for terminals only; our tagged keystrokes do not change it.
    bool InputUnchanged() => !terminal || inputUnchanged?.Invoke() != false;

    bool Focused() => Native.GetForegroundWindow() == window && element.Current.HasKeyboardFocus
        && element.Current.IsEnabled && !element.Current.IsPassword;
    static bool Unavailable(Exception e) => e is ElementNotAvailableException or InvalidOperationException
        or COMException or ArgumentException or TimeoutException or NotSupportedException;
}
