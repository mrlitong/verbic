using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Automation;
using System.Windows.Threading;
using Verbic;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    [DllImport("ole32.dll")] static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("kernel32.dll")] static extern nuint GlobalSize(nint memory);
    [DllImport("kernel32.dll")] static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(nint memory);

    static void NativeDispatchChecks()
    {
        int sends = 0;
        uint Send(Native.Input[] inputs) { sends++; return (uint)inputs.Length; }
        Check(Native.Paste(() => true, Send) == InputDispatch.Held
            && Native.TypeText("new", 2, () => true, Send) == InputDispatch.Held && sends == 0,
            "native paste and text/backspace guards send no events while a modifier is held");
        Check(Native.Paste(() => false, inputs =>
        {
            Check(inputs.Select(i => i.Data.Keyboard.Vk).SequenceEqual(new ushort[] { 0x11, 0x56, 0x56, 0x11 })
                && inputs.Select(i => i.Data.Keyboard.Flags).SequenceEqual(new uint[] { 0, 0, 2, 2 }),
                "paste contains only its Ctrl+V pair and never releases a user's Alt/Shift/Win");
            return (uint)inputs.Length;
        }) == InputDispatch.Sent, "released native paste dispatches once");
        Check(Native.TypeText("x", 2, () => false, inputs =>
        {
            Check(inputs.Length == 6 && inputs.Take(4).All(i => i.Data.Keyboard.Vk == 0x08)
                && inputs.Skip(4).All(i => i.Data.Keyboard.Scan == 'x'), "backspaces and Unicode text share one guarded SendInput call");
            return 1;
        }) == InputDispatch.Partial, "partial native dispatch is rejected, never treated as Held or retried");
    }

    static void ClipboardPrivacyChecks()
    {
        var data = new Forms.DataObject(Forms.DataFormats.UnicodeText, "transcript");
        data.SetData(Forms.DataFormats.Html, false, "<b>transcript</b>");
        int reads = 0;
        var abandoned = DesktopInput.SnapshotClipboard(data, out bool fullyRead, () => reads++ == 0);
        Check(!fullyRead && abandoned.GetFormats(false).Length == 1,
            "retired snapshot stops requesting subsequent formats after the current read returns");
        var original = new Forms.DataObject(Forms.DataFormats.UnicodeText, "original");
        var snapshot = DesktopInput.SnapshotClipboard(original, out bool complete);
        Check(complete && snapshot.GetText() == "original" && snapshot.GetFormats(false).SequenceEqual(original.GetFormats(false)),
            "snapshot/restore data retains the user's formats without adding transcription privacy flags");
    }

    static async Task ClipboardApartmentChecks()
    {
        var sta = new ClipboardSta();
        int owner = await sta.InvokeAsync(() =>
        {
            Check(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "clipboard executor initializes an STA apartment");
            return Environment.CurrentManagedThreadId;
        });
        Forms.DataObject? snapshot = null;
        await sta.InvokeAsync(() =>
        {
            var original = new Forms.DataObject(Forms.DataFormats.UnicodeText, "private fixture");
            snapshot = DesktopInput.SnapshotClipboard(original, out _);
            return true;
        });
        await sta.InvokeAsync(() =>
        {
            Check(Environment.CurrentManagedThreadId == owner && snapshot!.GetText() == "private fixture",
                "clipboard objects stay on their creating apartment across queued operations");
            snapshot = null;
            return true;
        });
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = sta.InvokeAsync(() => { entered.SetResult(); release.Wait(); return true; });
        await entered.Task;
        Task close = sta.CloseAsync();
        Check(!blocked.IsCompleted && !close.IsCompleted, "executor shutdown cannot overtake a blocked native operation");
        release.Set(); await blocked; await close;
        Check(ReferenceEquals(close, sta.CloseAsync()), "executor closes its message pump and OLE apartment once");
    }

    static async Task ModifierChecksAsync(Forms.TextBox control, IntPtr handle, Dispatcher dispatcher)
    {
        foreach (bool release in new[] { false, true })
        {
            int waited = 0, sends = 0, attempts = 0;
            var compatible = new CompatibleStreamingInput(() => true, _ =>
            {
                if (++attempts == 1) return InputDispatch.Held;
                sends++; return InputDispatch.Sent;
            }, () => waited < 200 || (attempts > 0 && (!release || waited < 350)), ms => { waited += ms; return Task.CompletedTask; });
            bool success = await compatible.UpdateAsync(new("sentence", true, "sentence"), () => true, CancellationToken.None);
            Check(success == release && sends == (release ? 1 : 0) && waited == (release ? 350 : 1000)
                && compatible.MayHaveWritten == release, "Weixin late modifiers wait within one second without a false write attempt");
        }
        foreach (bool cancel in new[] { false, true })
        {
            bool unchanged = true; int sends = 0;
            using var cancellation = new CancellationTokenSource();
            var compatible = new CompatibleStreamingInput(() => unchanged, _ => { sends++; return InputDispatch.Sent; }, () => true,
                _ => { if (cancel) cancellation.Cancel(); else unchanged = false; return Task.CompletedTask; });
            bool stopped = false;
            try { stopped = !await compatible.UpdateAsync(new("sentence", true, "sentence"), () => true, cancellation.Token); }
            catch (OperationCanceledException) { stopped = cancel; }
            Check(stopped && sends == 0 && !compatible.MayHaveWritten, "Weixin cancellation or chat switch during key wait prevents dispatch");
        }
        // Test both terminal Backspace and editor Select/replacement against hidden controls.
        foreach (bool terminal in new[] { false, true })
        foreach (string scenario in new[] { "uia", "native", "timeout", "edit", "focus", "cancel" })
        {
            dispatcher.Invoke(() => { control.Text = "prefix "; control.Select(control.TextLength, 0); });
            var element = AutomationElement.FromHandle(handle);
            var stream = StreamingInput.ForElement(element, IntPtr.Zero, terminal)!;
            InputDispatch Write(string value, int backspaces)
            {
                dispatcher.Invoke(() =>
                {
                    if (backspaces > 0 && control.SelectionLength == 0)
                        control.Select(control.SelectionStart - backspaces, backspaces);
                    control.SelectedText = value;
                });
                return InputDispatch.Sent;
            }
            Check(await stream.UpdateAsync("old", () => true, CancellationToken.None, () => true, Write, () => false),
                "modifier fixture establishes owned text without real input");
            bool held = false, focused = true; int waited = 0, sends = 0, attempts = 0, focusChecks = 0;
            using var cancellation = new CancellationTokenSource();
            bool Focused()
            {
                // The second focus check is after the asynchronous range inspection.
                if (++focusChecks == 2 && scenario == "uia") held = true;
                return focused;
            }
            InputDispatch Dispatch(string value, int backspaces)
            {
                if (++attempts == 1 && scenario != "uia") { held = true; return InputDispatch.Held; }
                sends++; return Write(value, backspaces);
            }
            Task Delay(int milliseconds)
            {
                Check(milliseconds == 50, "streaming release polling uses 50ms");
                waited += milliseconds;
                if (scenario == "edit") dispatcher.Invoke(() => control.SelectedText = "manual");
                if (scenario == "focus") focused = false;
                if (scenario == "cancel") cancellation.Cancel();
                if (scenario != "timeout" && waited >= 100) held = false;
                return Task.CompletedTask;
            }
            bool updated = false, cancelled = false;
            try { updated = await stream.UpdateAsync("new", () => true, cancellation.Token, Focused, Dispatch, () => held, Delay); }
            catch (OperationCanceledException) { cancelled = true; }
            bool expected = scenario is "uia" or "native";
            Check(updated == expected && sends == (expected ? 1 : 0) && cancelled == (scenario == "cancel"),
                terminal + "/" + scenario + ": late modifier release revalidates range/focus or stops before deletion");
            string actual = dispatcher.Invoke(() => control.Text);
            Check(expected ? actual == "prefix new" : scenario == "edit" ? actual.Contains("manual") && actual.StartsWith("prefix ") : actual == "prefix old",
                "modifier waiting preserves user text and never changes Backspace into Ctrl+Backspace");
            Check(waited <= 1000 && (scenario != "timeout" || waited == 1000), "each streaming update has one cumulative one-second key wait");
        }
    }
}
