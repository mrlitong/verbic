using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Forms = System.Windows.Forms;
using Clipboard = System.Windows.Forms.Clipboard;

namespace Verbic;

internal static class Native
{
    public static readonly IntPtr SyntheticTag = new(0x4B50534B);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, Input[] inputs, int size);
    [StructLayout(LayoutKind.Sequential)] internal struct Input { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)] internal struct InputUnion { [FieldOffset(0)] public Keyboard Keyboard; [FieldOffset(0)] public Mouse Mouse; }
    [StructLayout(LayoutKind.Sequential)] internal struct Keyboard { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] internal struct Mouse { public int X, Y; public uint MouseData, Flags, Time; public IntPtr Extra; }
    internal static bool ModifiersHeld() => GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x11) < 0
        || GetAsyncKeyState(0x12) < 0 || GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0;
    public static InputDispatch Paste(Func<bool>? held = null, Func<Input[], uint>? send = null)
    {
        Input Key(ushort vk, bool up) => new() { Type = 1, Data = new InputUnion { Keyboard = new Keyboard { Vk = vk, Flags = up ? 2u : 0 } } };
        Input[] keys = [Key(0x11, false), Key(0x56, false), Key(0x56, true), Key(0x11, true)];
        return Dispatch(keys, held, send);
    }
    internal static InputDispatch TypeText(string text, int backspaces, Func<bool>? held = null, Func<Input[], uint>? send = null)
    {
        Input Key(char c, bool up) => new() { Type = 1, Data = new InputUnion
        { Keyboard = new Keyboard { Scan = c, Flags = up ? 6u : 4u, Extra = SyntheticTag } } };
        Input Delete(bool up) => new() { Type = 1, Data = new InputUnion
        { Keyboard = new Keyboard { Vk = 0x08, Flags = up ? 2u : 0, Extra = SyntheticTag } } };
        var keys = Enumerable.Range(0, backspaces).SelectMany(_ => new[] { Delete(false), Delete(true) })
            .Concat(text.SelectMany(c => new[] { Key(c, false), Key(c, true) })).ToArray();
        if (keys.Length == 0) return InputDispatch.Sent;
        return Dispatch(keys, held, send);
    }
    static InputDispatch Dispatch(Input[] keys, Func<bool>? held, Func<Input[], uint>? send)
    {
        int size = Marshal.SizeOf<Input>();
        if ((held ?? ModifiersHeld)()) return InputDispatch.Held;
        uint sent = send is null ? SendInput((uint)keys.Length, keys, size) : send(keys);
        return sent == keys.Length ? InputDispatch.Sent : sent == 0 ? InputDispatch.Rejected : InputDispatch.Partial;
    }
    public static void MaskAltMenu()
    {
        Input Key(bool up) => new() { Type = 1, Data = new InputUnion { Keyboard = new Keyboard { Vk = 0x11, Flags = up ? 2u : 0, Extra = SyntheticTag } } };
        SendInput(2, [Key(false), Key(true)], Marshal.SizeOf<Input>());
    }
}

internal static class DesktopInput
{
    internal static bool SupportsSentenceInput(string application) => application.Equals("Weixin", StringComparison.OrdinalIgnoreCase);

    internal static bool SupportsTextInput(AutomationElement e)
    {
        if (e.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
        {
            // Renameable desktop/file items also expose writable values; they are not text editors.
            var type = e.Current.ControlType;
            return (type == ControlType.Edit || type == ControlType.Document || type == ControlType.ComboBox)
                && !((ValuePattern)value).Current.IsReadOnly;
        }
        if (e.TryGetCurrentPattern(TextPattern.Pattern, out var text))
            return ((TextPattern)text).DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is false;
        return false;
    }
    static InputFocus InspectFocus()
    {
        try
        {
            var e = AutomationElement.FocusedElement;
            if (e is null) return new(false, false, AccessibilityStatus.Unknown);
            var state = Inspect(e);
            return new(state.Editable, state.Blocked, state.Blocked ? AccessibilityStatus.Restricted : state.Editable ? AccessibilityStatus.Editable : AccessibilityStatus.Unknown, ControlType: e.Current.ControlType.Id, KeyboardFocus: e.Current.HasKeyboardFocus);
        }
        catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or COMException or ArgumentException)
        { return new(false, false, AccessibilityStatus.Failed, NativeStatus: error.HResult); }
    }

    // Password fields and disabled controls never receive text (InsertAsync keeps the result in
    // a card); editor detection is diagnostic evidence, not proof of paste acceptance. InsertAsync applies it
    // to the focused element; InputTests apply it to hidden controls.
    internal static (bool Editable, bool Blocked) Inspect(AutomationElement e)
    {
        if (e.Current.IsPassword || !e.Current.IsEnabled) return (false, true);
        return (e.Current.HasKeyboardFocus && SupportsTextInput(e), false);
    }

    internal static Forms.DataObject SnapshotClipboard(Forms.IDataObject? source, out bool complete, Func<bool>? keepReading = null)
    {
        // The OLE clipboard object may read lazily; materialize data before replacing the clipboard.
        complete = true;
        var snapshot = new Forms.DataObject();
        if (source is null) return snapshot;
        foreach (string format in source.GetFormats(autoConvert: false))
        {
            if (keepReading is not null && !keepReading()) { complete = false; break; }
            // Delayed OLE formats may return null or fail independently of the readable formats.
            try
            {
                var value = source.GetData(format, autoConvert: false);
                if (value is null) { complete = false; continue; }
                snapshot.SetData(format, autoConvert: false, value);
            }
            catch (ExternalException) { complete = false; }
        }
        return snapshot;
    }

    public static Task<InputDelivery> InsertAsync(string text, Func<bool> active, int[]? shortcutKeys = null, CancellationToken token = default, Action<DiagnosticEvent>? report = null)
        => InputDeliveryFlow.InsertAsync(new Port(shortcutKeys, report), text, active, token, report: report);

    sealed class Port(int[]? shortcutKeys, Action<DiagnosticEvent>? report = null) : IInputDeliveryPort
    {
        public Task<T> ClipboardAsync<T>(Func<T> action) => ClipboardSta.Shared.InvokeAsync(action);
        public Task CloseClipboardAsync() => ClipboardSta.Shared.CloseAsync();
        readonly int[] waitKeys = [0x11, 0x12, 0x10, 0x5B, 0x5C, .. shortcutKeys ?? [0x20]];
        public bool ShortcutHeld() => waitKeys.Any(k => Native.GetAsyncKeyState(k) < 0);
        public InputTarget? Target()
        {
            IntPtr window = Native.GetForegroundWindow();
            Native.GetWindowThreadProcessId(window, out uint pid);
            if (window == IntPtr.Zero) return null;
            if (pid == Environment.ProcessId) return new(window, null, true);
            try { using var process = Process.GetProcessById((int)pid); return new(window, process.ProcessName, false); }
            catch (ArgumentException) { return new(window, null, false, true); }
        }
        public Task<InputFocus> InspectAsync(InputTarget target) => Task.Run(InspectFocus);
        public bool SameTarget(InputTarget target) => Native.GetForegroundWindow() == (nint)target.Identity;
        public long ClipboardSequence => Native.GetClipboardSequenceNumber();
        public IInputClipboardSnapshot? Snapshot() => Snapshot(() => true);
        public IInputClipboardSnapshot? Snapshot(Func<bool> keepReading)
        {
            try
            {
                var data = SnapshotClipboard(Clipboard.GetDataObject(), out bool complete, keepReading);
                return new Snapshot(data, complete);
            }
            catch (ExternalException) { return null; } // Clipboard cannot be read; still try the single write.
        }
        public ClipboardWrite Write(string text)
        {
            var clock = Stopwatch.StartNew();
            report?.Invoke(new(DiagnosticArea.Delivery, DiagnosticCode.Started) { ClipboardOperation = ClipboardOperation.Write });
            ClipboardWrite result;
            try { result = ClipboardWriter.Write(ClipboardSta.Shared.Window, text); }
            catch (ExternalException error)
            {
                report?.Invoke(DiagnosticEvent.FailureEvent(DiagnosticArea.Delivery, error) with { ClipboardOperation = ClipboardOperation.Write });
                return new(false, -1);
            }
            report?.Invoke(new(DiagnosticArea.Delivery, result.Success ? DiagnosticCode.Completed : result.Changed ? DiagnosticCode.Cancelled : DiagnosticCode.Failed)
            {
                ClipboardOperation = ClipboardOperation.Write, ClipboardElapsedMs = clock.ElapsedMilliseconds,
                Input = result.Success ? InputReason.None : result.Changed ? InputReason.ClipboardChanged : InputReason.ClipboardBusy
            });
            return result;
        }
        public InputDispatch Paste() => Native.Paste();
    }
    sealed class Snapshot(Forms.DataObject data, bool complete) : IInputClipboardSnapshot
    {
        public bool Complete => complete;
        public bool Restore() { Clipboard.SetDataObject(data, true, 0, 0); return true; }
        public void Dispose() { }
    }
}
