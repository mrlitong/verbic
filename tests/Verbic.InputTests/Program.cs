using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Threading;
using Verbic;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string className, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    static int checks;
    static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS " + label); checks++;
    }

    [STAThread] static int Main(string[] args)
    {
        TerminalComparisonChecks();
        NativeDispatchChecks();
        ClipboardPrivacyChecks();
        var stream = new StreamingText("before ", "selected");
        Check(stream.Matches("before ", "selected"), "stream starts at the original selection");
        Check(stream.Revision("hello") == ("selected", "hello"), "first update replaces only the selected text");
        stream.Accept("hello");
        Check(stream.Matches("before hello", ""), "stream preserves surrounding text and expects caret at inserted text end");
        Check(stream.Revision("hello world") == ("", " world"), "growing transcript appends only new text");
        Check(stream.Revision("help") == ("lo", "p"), "model revision replaces only changed suffix");
        Check(stream.Revision("") == ("hello", ""), "empty revision removes only owned text");
        Check(!stream.Matches("before ", ""), "moving caret ends streaming ownership");
        Check(!stream.Matches("before user edit", ""), "manual editing ends streaming ownership");
        Check(!stream.Matches("before hello", " after"), "changing selection ends streaming ownership");
        stream.Accept("😀");
        Check(stream.Revision("😁") == ("😀", "😁"), "revision never splits a UTF-16 surrogate pair");
        // Create native controls without Show, activation, real input or clipboard access.
        using var host = new Forms.Form();
        using var edit = new Forms.TextBox();
        using var readOnly = new Forms.TextBox { ReadOnly = true };
        using var rich = new Forms.RichTextBox();
        using var combo = new Forms.ComboBox { DropDownStyle = Forms.ComboBoxStyle.DropDown };
        using var password = new Forms.TextBox { UseSystemPasswordChar = true };
        using var disabled = new Forms.TextBox { Enabled = false };
        host.Controls.AddRange([edit, readOnly, rich, combo, password, disabled]);
        IntPtr hostHandle = host.Handle, editHandle = edit.Handle, readOnlyHandle = readOnly.Handle,
            richHandle = rich.Handle, comboHandle = combo.Handle, passwordHandle = password.Handle, disabledHandle = disabled.Handle;
        bool realClipboardChecked = false;
        var dispatcher = Dispatcher.CurrentDispatcher;
        var task = Task.Run(async () =>
        {
            Check(!IsWindowVisible(hostHandle), "native test host stays hidden");
            var root = AutomationElement.FromHandle(hostHandle);
            Check(StreamingInput.ForTarget(root, hostHandle, "Weixin", () => true) is CompatibleStreamingInput,
                "Weixin with only a window provider gets sentence input instead of a card");
            Check(StreamingInput.ForTarget(root, hostHandle, "UnknownApp", () => true) is null,
                "unknown windows do not receive unverified text input");
            Check(StreamingInput.ForTarget(root, hostHandle, "Weixin", () => false) is null,
                "changed input prevents compatibility capture");
            await ClipboardApartmentChecks();
            realClipboardChecked = await ClipboardRoundtripChecks();
            await CompatibleInputAsync();
            await ModifierChecksAsync(edit, editHandle, dispatcher);
            Check(DesktopInput.SupportsTextInput(AutomationElement.FromHandle(editHandle)), "editable native text field is recognized");
            Check(!DesktopInput.SupportsTextInput(AutomationElement.FromHandle(readOnlyHandle)), "read-only native text field is not reported editable");
            Check(DesktopInput.SupportsTextInput(AutomationElement.FromHandle(richHandle)), "native document editor is recognized");
            Check(DesktopInput.SupportsTextInput(AutomationElement.FromHandle(comboHandle)), "editable combo box is recognized");
            // README red line: text never goes into a password field (WPF Diagnostics.cs:213 did this with a
            // focused window). InsertAsync applies this verdict to the focused element and keeps a card.
            Check(DesktopInput.Inspect(AutomationElement.FromHandle(passwordHandle)) == (false, true), "password field is refused for text input");
            Check(DesktopInput.Inspect(AutomationElement.FromHandle(disabledHandle)) == (false, true), "disabled text field is refused for text input");
            Check(DesktopInput.Inspect(AutomationElement.FromHandle(editHandle)) == (false, false), "an ordinary text field without keyboard focus is neither refused nor written");
            await StreamingControlAsync(edit, editHandle, dispatcher);
            await StreamingControlAsync(rich, richHandle, dispatcher);
            await TerminalWrappingAsync(rich, richHandle, dispatcher);
            await TerminalWhitespaceEditAsync(rich, richHandle, dispatcher);
            Check(DesktopInput.SnapshotClipboard(null, out _) is not null, "empty clipboard can be restored");
            var clipboard = new Forms.DataObject();
            clipboard.SetText("original"); clipboard.SetData(Forms.DataFormats.Html, false, "<b>original</b>");
            var snapshot = DesktopInput.SnapshotClipboard(clipboard, out _);
            Check(snapshot?.GetText() == "original" && (string?)((Forms.IDataObject)snapshot).GetData(Forms.DataFormats.Html) == "<b>original</b>",
                "clipboard snapshot keeps text and HTML");
            var partial = DesktopInput.SnapshotClipboard(new IncompleteClipboard(), out bool complete);
            Check(!complete && partial.GetText() == "original", "unreadable formats do not reject a usable clipboard snapshot");
            var failedFormat = DesktopInput.SnapshotClipboard(new IncompleteClipboard(true), out bool failedComplete);
            Check(!failedComplete && failedFormat.GetText() == "original", "an OLE failure in one format still preserves readable text");
            if (args.Contains("--desktop-capabilities")) DesktopCapabilities();
            Check(!IsWindowVisible(hostHandle), "native test host remained hidden");
        });
        _ = task.ContinueWith(_ => dispatcher.BeginInvokeShutdown(DispatcherPriority.Send));
        Dispatcher.Run();
        try
        {
            task.GetAwaiter().GetResult();
            Console.WriteLine($"{checks} checks passed. No visible windows, focus changes, keystrokes or microphone operations. Real clipboard roundtrip: {(realClipboardChecked ? "passed on hosted CI" : "skipped; clipboard untouched")}.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    static async Task CompatibleInputAsync()
    {
        string output = "existing draft: "; bool unchanged = true;
        var target = new CompatibleStreamingInput(() => unchanged, addition => { output += addition; return InputDispatch.Sent; });
        async Task<bool> Update(string interim, string confirmed) =>
            await target.UpdateAsync(new Transcript(interim, false, confirmed), () => true, CancellationToken.None);
        Check(await Update("interim", "") && output == "existing draft: ", "unconfirmed speech is not typed into compatibility apps");
        Check(await Update("first. next", "first.") && output == "existing draft: first.", "confirmed prefix appends to existing draft");
        Check(await Update("first. revised", "first.") && output == "existing draft: first.", "interim revisions never duplicate or erase confirmed input");
        Check(await Update("first. revised", "first. revised") && output == "existing draft: first. revised",
            "a final event with unchanged visible transcript still appends the new confirmed sentence");
        Check(await Update("first. revised", "first. revised") && output == "existing draft: first. revised", "duplicate final events do not retype text");
        Check(!await Update("replacement", "replacement") && output == "existing draft: first. revised", "unexpected revision of confirmed text never triggers blind deletion");
        unchanged = false;
        Check(!await Update("first. revised more", "first. revised more") && output == "existing draft: first. revised", "manual input or chat switch stops compatibility writes");
        Check(target.MayHaveWritten, "a native edit remains recorded after a later rejection");
        var unwritten = new CompatibleStreamingInput(() => false, _ => throw new Exception("must not write"));
        Check(!await unwritten.UpdateAsync(new Transcript("text", true, "text"), () => true, CancellationToken.None)
            && !unwritten.MayHaveWritten, "a target rejected before dispatch permits completion paste");
        var uncertain = new CompatibleStreamingInput(() => true, _ => InputDispatch.Rejected);
        Check(!await uncertain.UpdateAsync(new Transcript("text", true, "text"), () => true, CancellationToken.None)
            && uncertain.MayHaveWritten, "partial or rejected native dispatch forbids duplicate full paste");
        string chat = "";
        var lineBreaks = new CompatibleStreamingInput(() => true, text => { chat += text; return InputDispatch.Sent; });
        Check(await lineBreaks.UpdateAsync(new Transcript("first\r\nsecond", true, "first\r\nsecond"), () => true, CancellationToken.None)
            && chat == "first second", "chat compatibility never injects Return characters");
    }

    static async Task StreamingControlAsync(Forms.TextBoxBase control, IntPtr handle, Dispatcher dispatcher)
    {
        var element = AutomationElement.FromHandle(handle);
        if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var provider))
            throw new Exception(control.GetType().Name + " has no TextPattern");
        var pattern = (TextPattern)provider;
        foreach (bool terminal in new[] { false, true })
        foreach (string original in new[] { "", "prefix suffix", new string('a', 128) + "prefix suffix" })
        {
            dispatcher.Invoke(() => { control.Text = original; control.Select(original.Length == 0 ? 0 : original.Length - 6, 0); });
            var stream = StreamingInput.ForElement(element, IntPtr.Zero, terminal)!;
            foreach (string value in new[] { "你好", "你好世界", "您好世界", "您好世界，这是连续输出。" })
            {
                if (original.Length > 100 && value.Length > 2)
                    dispatcher.Invoke(() =>
                    {
                        int caret = control.SelectionStart;
                        control.Text = (control.Text[0] == 'a' ? "b" : "a") + control.Text[1..];
                        control.Select(caret, 0);
                    });
                bool ok = await stream.UpdateAsync(value, () => true, CancellationToken.None, () => true, (text, backspaces) =>
                {
                    // Only this hidden test HWND receives characters; no SendInput or desktop focus.
                    if (backspaces > 0) dispatcher.Invoke(() =>
                    {
                        if (control.SelectionLength == 0)
                            control.Select(control.SelectionStart - backspaces, backspaces);
                        control.SelectedText = "";
                    });
                    foreach (char c in text) SendMessage(handle, 0x0102, new IntPtr(c), IntPtr.Zero);
                    return InputDispatch.Sent;
                });
                Check(ok, control.GetType().Name + " streaming " + original.Length + "/" + value.Length + " terminal=" + terminal);
                string expected = (original.Length == 0 ? "" : original[..^6]) + value + (original.Length == 0 ? "" : "suffix");
                string actual = dispatcher.Invoke(() => control.Text);
                Check((original.Length > 100 ? actual[1..] == expected[1..] : actual == expected) && actual.Length == expected.Length,
                    "stream revision preserves all surrounding text");
            }
            dispatcher.Invoke(() => { control.SelectedText = "manual"; });
            bool wrote = false;
            Check(!await stream.UpdateAsync("new model result", () => true, CancellationToken.None, () => true,
                (_, _) => { wrote = true; return InputDispatch.Sent; }) && !wrote, "manual edit stops stream before writing");
        }
        dispatcher.Invoke(() => { control.Text = ""; control.Select(0, 0); });
        var failures = new List<DiagnosticEvent>();
        var silent = StreamingInput.ForElement(element, IntPtr.Zero, false, failures.Add)!;
        Check(!await silent.UpdateAsync("not echoed", () => true, CancellationToken.None, () => true, (_, _) => InputDispatch.Sent)
            && silent.MayHaveWritten, "an echo timeout retains the native write attempt and forbids duplicate paste");
        Check(failures.Count == 1 && failures[0].StreamingFailure == StreamingInputFailure.EchoNotObserved
            && failures[0].StreamingWriteAttempted == true && failures[0].StreamingTerminal == false,
            "missing echo records a closed failure reason and the write attempt");
        Check(!DiagnosticSafety.Valid(failures[0] with { StreamingFailure = (StreamingInputFailure)999 }),
            "unknown streaming failure categories cannot enter diagnostics");
        Check(DiagnosticSafety.Valid(failures[0])
            && !System.Text.Json.JsonSerializer.Serialize(failures[0]).Contains("not echoed"),
            "stream failure diagnostics are valid and contain no transcript");
        var lost = StreamingInput.ForElement(element, IntPtr.Zero, false, failures.Add)!;
        Check(!await lost.UpdateAsync("text", () => true, CancellationToken.None, () => false, (_, _) => InputDispatch.Rejected)
            && !lost.MayHaveWritten, "focus rejection before the first edit permits completion paste");
        Check(failures.Count == 2 && failures[1].StreamingFailure == StreamingInputFailure.FocusChanged
            && failures[1].StreamingWriteAttempted == false, "lost focus is distinguished from missing echo");
        dispatcher.Invoke(() => { control.Text = "anchor "; control.Select(control.Text.Length, 0); });
        var changed = StreamingInput.ForElement(element, IntPtr.Zero, true, failures.Add)!;
        dispatcher.Invoke(() => { control.Text = "manual"; control.Select(control.Text.Length, 0); });
        Check(!await changed.UpdateAsync("must not write", () => true, CancellationToken.None, () => true,
            (_, _) => throw new Exception("must not dispatch after target changes"))
            && failures[^1].StreamingFailure == StreamingInputFailure.PrefixChanged
            && failures[^1].StreamingTerminal == true, "terminal prefix change is diagnosed before dispatch");
        dispatcher.Invoke(() => { control.Text = "prefix old suffix"; control.Select(7, 3); });
        Check(StreamingInput.ForElement(element, IntPtr.Zero, true) is null,
            "terminal output selection is not treated as an editing selection");
        var replacement = StreamingInput.ForElement(element, IntPtr.Zero)!;
        Check(await replacement.UpdateAsync("new", () => true, CancellationToken.None, () => true, (text, _) =>
        {
            foreach (char c in text) SendMessage(handle, 0x0102, new IntPtr(c), IntPtr.Zero);
            return InputDispatch.Sent;
        }) && dispatcher.Invoke(() => control.Text) == "prefix new suffix", "selected editor text is replaced without touching its neighbours");
        bool focusedWrite = false;
        Check(!await replacement.UpdateAsync("next", () => true, CancellationToken.None, () => false,
            (_, _) => { focusedWrite = true; return InputDispatch.Sent; }) && !focusedWrite, "lost focus stops streaming before writing");
    }

    sealed class IncompleteClipboard(bool fail = false) : Forms.DataObject
    {
        public override string[] GetFormats(bool autoConvert) => [Forms.DataFormats.UnicodeText, "FileContents"];
        [Obsolete]
        public override object? GetData(string format, bool autoConvert) => format == "FileContents" ? fail ? throw new ExternalException("delayed format unavailable") : null : "original";
    }

    static void DesktopCapabilities()
    {
        // Same .NET UIA provider as Verbic. Read capability flags only, never names or text.
        var desktop = AutomationElement.FromHandle(FindWindow("Progman", null));
        var items = desktop.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
        var renameable = new List<AutomationElement>();
        foreach (AutomationElement item in items)
            if (item.TryGetCurrentPattern(ValuePattern.Pattern, out var value) && !((ValuePattern)value).Current.IsReadOnly)
                renameable.Add(item);
        if (renameable.Count == 0) Console.WriteLine("SKIP desktop icons unavailable.");
        else
        {
            Check(renameable.Count > 0, $"{renameable.Count} real desktop icons expose writable values");
            Check(renameable.All(item => !DesktopInput.SupportsTextInput(item)), "desktop icons with writable values are not reported editable");
        }
        var terminalHandle = FindWindow("CASCADIA_HOSTING_WINDOW_CLASS", null);
        if (terminalHandle == IntPtr.Zero) { Console.WriteLine("SKIP Windows Terminal unavailable."); return; }
        var terminals = AutomationElement.FromHandle(terminalHandle).FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl"));
        foreach (AutomationElement terminal in terminals)
            Check(DesktopInput.SupportsTextInput(terminal), "Windows Terminal text provider remains supported");
    }
}
