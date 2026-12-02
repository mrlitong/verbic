namespace Verbic;

// Compare the suffix ending at the caret, not arbitrary text elsewhere in the terminal.
// null means the caller must extend its UIA range farther backwards before deciding.
internal static class TerminalText
{
    internal static bool? MatchesSuffix(string observed, string expected)
    {
        // A rendered row boundary cannot establish ownership of a logical Return.
        if (expected.IndexOfAny(['\r', '\n']) >= 0) return false;
        if (observed.EndsWith(expected, StringComparison.Ordinal)) return true;
        int actual = observed.Length - 1, wanted = expected.Length - 1;
        while (wanted >= 0)
        {
            if (actual < 0) return null;
            if (LayoutWhitespace(observed[actual]))
            {
                // A whitespace-only anchor can be fully present at the start of the document.
                if (observed.AsSpan(0, actual + 1).EndsWith(expected.AsSpan(0, wanted + 1), StringComparison.Ordinal)) return true;
                int end = actual, boundaries = 0;
                while (actual >= 0 && LayoutWhitespace(observed[actual]))
                {
                    if (observed[actual] == '\n')
                    {
                        boundaries++;
                        if (actual > 0 && observed[actual - 1] == '\r') actual--;
                    }
                    else if (observed[actual] == '\r') boundaries++;
                    actual--;
                }
                // Do not collapse blank lines: they can separate different terminal input/output.
                if (boundaries > 1) return false;
                // The range may start inside padding (or between CR and LF). Read its beginning.
                if (actual < 0) return null;
                if (boundaries == 1)
                {
                    // Only the whitespace adjoining this row boundary is presentation. A logical
                    // space at the wrap may be rendered in either margin, or consumed by wrapping.
                    while (wanted >= 0 && expected[wanted] == ' ') wanted--;
                    continue;
                }
                actual = end;
            }
            if (observed[actual] != expected[wanted]) return false;
            actual--; wanted--;
        }
        return true;
    }

    static bool LayoutWhitespace(char value) => value is ' ' or '\r' or '\n';
}
