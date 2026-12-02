using System.Globalization;
using System.Text;
using System.Windows.Automation;
using System.Windows.Threading;
using Verbic;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    static void TerminalComparisonChecks()
    {
        foreach (var (observed, expected) in new[]
        {
            ("prompt> 中文\r\n继续", "prompt> 中文继续"),
            ("❯ 中文  \r\n  继续 \r\n  输入", "❯ 中文继续输入"),
            ("❯ hello  \r\n  world", "❯ hello world"),
            ("❯ hello\nworld", "❯ hello world"),
            ("❯ hello  \r\n  world", "❯ hello   world"),
            ("❯ 中😀 \r  English words", "❯ 中😀English words"),
            ("scrollback\r\n  ", "  "),
            ("❯ abc  \r\n  ", "❯ abc"),
            ("  中文  \r\n  继续", "  中文继续"),
            ("", "")
        }) Check(TerminalText.MatchesSuffix(observed, expected) == true, "terminal accepts row layout while retaining logical content");
        foreach (var (observed, expected) in new[]
        {
            ("❯ a  b", "❯ a b"),
            ("❯ ab", "❯ a b"),
            ("❯ a b", "❯ ab"),
            ("❯ 中文  \r\n  改字", "❯ 中文原字"),
            ("❯ 中文  \r\n  继续x", "❯ 中文继续"),
            ("❯ a\r\n\r\n b", "❯ ab"),
            ("❯ a\r\n b", "❯ a\nb"),
            ("❯ a\t\r\n b", "❯ ab")
        }) Check(TerminalText.MatchesSuffix(observed, expected) == false, "terminal rejects content changes, interior spaces and ambiguous blank lines");
        Check(TerminalText.MatchesSuffix("  \n  tail", "anchor tail") is null,
            "a range starting in wrap padding must expand before comparison");
        Check(TerminalText.MatchesSuffix("tail", "anchor tail") is null,
            "padding cannot make a short read look like the complete owned prefix");
    }

    static async Task TerminalWrappingAsync(Forms.RichTextBox control, IntPtr handle, Dispatcher dispatcher)
    {
        foreach (int width in new[] { 12, 21, 210 })
        foreach (bool indented in new[] { false, true })
        {
            string prompt = indented ? "❯ " : "$ ";
            string logical = "", suffix = " preserved suffix";
            int dispatches = 0, maxRows = 0;
            bool echo = true;
            void Render()
            {
                var screen = new StringBuilder(prompt);
                int column = prompt.Length;
                int indent = indented ? 2 : 0, right = indented ? 2 : 0;
                foreach (string glyph in Glyphs(logical))
                {
                    int cells = char.IsHighSurrogate(glyph[0]) || glyph[0] >= '\u2e80' ? 2 : 1;
                    if (column + cells > width - right)
                    {
                        screen.Append(' ', width - column).Append("\r\n").Append(' ', indent);
                        column = indent;
                    }
                    screen.Append(glyph); column += cells;
                }
                maxRows = Math.Max(maxRows, screen.ToString().Count(c => c == '\n') + 1);
                dispatcher.Invoke(() =>
                {
                    // A complete redraw also changes output above the prompt. No desktop input.
                    string before = "unrelated redraw " + dispatches + "\r\n" + screen;
                    control.Text = before + suffix;
                    // RichEdit normalizes CRLF to LF; calculate the caret in its actual text.
                    control.Select(control.TextLength - suffix.Length, 0);
                });
            }
            Render();
            var failures = new List<DiagnosticEvent>();
            var target = StreamingInput.ForElement(AutomationElement.FromHandle(handle), IntPtr.Zero, true, failures.Add)!;
            InputDispatch Write(string addition, int backspaces)
            {
                dispatches++;
                if (echo)
                {
                    var glyphs = Glyphs(logical).ToArray();
                    Check(backspaces <= glyphs.Length, "terminal revision never deletes the pre-existing prompt");
                    logical = string.Concat(glyphs.Take(glyphs.Length - backspaces)) + addition;
                    Render();
                }
                return InputDispatch.Sent;
            }
            Task<bool> Update(string value) => target.UpdateAsync(value, () => true, CancellationToken.None, () => true, Write, () => false);
            string longText = string.Concat(Enumerable.Repeat("中文 English words 😀继续输入。", 16));
            foreach (string value in new[] { "你好", "你好世界", longText, "改正" + longText[2..], "改正 hello 😀", "改正 hello 😀 继续" })
            {
                Check(await Update(value), $"terminal width={width}, indent={indented}: wrap and reflow keep streaming");
                Check(logical == value && dispatcher.Invoke(() => control.Text.EndsWith(suffix)),
                    "terminal appends and cross-row revisions neither duplicate text nor change the suffix");
            }
            Check(maxRows >= 3 && failures.Count == 0, "terminal fixture exercises multiple rows without fallback");
            Check(await Update(logical) && logical == "改正 hello 😀 继续", "unchanged transcript never duplicates terminal text");
            logical = logical.Replace("hello", "manual"); Render();
            int sent = dispatches;
            Check(!await Update("new revision") && dispatches == sent && failures[^1].StreamingFailure == StreamingInputFailure.PrefixChanged,
                "manual non-whitespace edit stops terminal revisions before sending keys");

            logical = ""; Render(); failures.Clear();
            target = StreamingInput.ForElement(AutomationElement.FromHandle(handle), IntPtr.Zero, true, failures.Add)!;
            Check(await Update(longText), "caret-movement fixture establishes wrapped ownership");
            dispatcher.Invoke(() => control.Select(control.SelectionStart - 3, 0));
            sent = dispatches;
            Check(!await Update(longText + "next") && dispatches == sent,
                "moving the caret inside wrapped input stops further writes");

            logical = ""; Render(); failures.Clear();
            target = StreamingInput.ForElement(AutomationElement.FromHandle(handle), IntPtr.Zero, true, failures.Add)!;
            echo = false; sent = dispatches;
            Check(!await Update(longText) && dispatches == sent + 1 && target.MayHaveWritten
                && failures.Single().StreamingFailure == StreamingInputFailure.EchoNotObserved,
                "a genuinely missing terminal echo still falls back after one dispatch");
        }
    }

    static async Task TerminalWhitespaceEditAsync(Forms.RichTextBox control, IntPtr handle, Dispatcher dispatcher)
    {
        string logical = "";
        int sends = 0;
        bool unchanged = true;
        var failures = new List<DiagnosticEvent>();
        void Render() => dispatcher.Invoke(() =>
        {
            control.Text = "$ " + (logical.Length <= 6 ? logical : logical[..6] + "\r\n" + logical[6..]);
            control.Select(control.TextLength, 0);
        });
        Render();
        var target = StreamingInput.ForElement(AutomationElement.FromHandle(handle), IntPtr.Zero, true, failures.Add, inputUnchanged: () => unchanged)!;
        Task<bool> Update(string value) => target.UpdateAsync(value, () => true, CancellationToken.None, () => true, (addition, deletes) =>
        {
            sends++;
            logical = logical[..(logical.Length - deletes)] + addition;
            Render();
            return InputDispatch.Sent;
        }, () => false);
        Check(await Update("abcdefghi"), "whitespace-edit fixture establishes a wrapped shell input");
        // User moves to the start of the continuation, inserts Space and returns to the end.
        // UIA now exposes that real space exactly like TUI continuation indentation.
        logical = "abcdef ghi"; Render(); unchanged = false;
        Check(TerminalText.MatchesSuffix("$ abcdef\r\n ghi", "$ abcdefghi") == true,
            "a real user-inserted space at wrap is indistinguishable from layout in UIA text");
        int before = sends;
        Check(!await Update("ZYX") && sends == before && logical == "abcdef ghi"
            && failures.Single().StreamingFailure == StreamingInputFailure.InputChanged,
            "manual wrap-space insertion must stop before old-length backspaces remove the wrong text");
        logical = ""; Render();
        target = StreamingInput.ForElement(AutomationElement.FromHandle(handle), IntPtr.Zero, false, inputUnchanged: () => false)!;
        Check(await Update("ok") && logical == "ok", "the terminal input-revision guard does not alter ordinary editor input");
    }

    static IEnumerable<string> Glyphs(string value)
    {
        var elements = StringInfo.GetTextElementEnumerator(value);
        while (elements.MoveNext()) yield return elements.GetTextElement();
    }
}
