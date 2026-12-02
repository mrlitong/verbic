using System.Runtime.InteropServices;

namespace Verbic;

internal readonly record struct MacFrontmostApplication(int ProcessId, string? BundleId, string? Name, bool Terminated);

// Status is the AXError value of the inspection (0 on success). Flags mirror FocusFlags in Input.swift.
internal readonly record struct MacFocusState(int Status, int Flags, string? Role, string? Subrole)
{
    public const int AXErrorIllegalArgument = -25201, AXErrorAPIDisabled = -25211, AXErrorNoValue = -25212;
    public bool Found => Status == 0 && Has(1 << 0);
    public bool Enabled => Has(1 << 1);
    public bool Secure => Has(1 << 2);
    public bool Editable => Status == 0 && Has(1 << 3);
    public bool KeyboardFocus => Has(1 << 4);
    public bool Blocked => Status == 0 && Has(1 << 5);
    public bool ChromiumLike => Has(1 << 6);
    public bool ManualAccessibility => Has(1 << 7);
    public bool EnhancedInterface => Has(1 << 8);
    public bool EnhancedRestored => Has(1 << 9);
    public bool ValueSettable => Has(1 << 10);
    public bool EditableAncestor => Has(1 << 11);
    bool Has(int flag) => (Flags & flag) != 0;
}

// Pasteboard functions take a pasteboard name; null is the general pasteboard. Tests pass a
// private name so the user's clipboard is never read or written.
internal static partial class MacDesktopInput
{
    // Value of kCGEventSourceUserData on every event Verbic posts, as Native.SyntheticTag on Windows.
    internal const long SyntheticTag = 0x4B50534B;
    internal static long NativeSyntheticTag => verbic_input_synthetic_tag();

    // Record at recording start and pass to InsertAsync.
    internal static long PasteboardChangeCount() => PasteboardChangeCount(null);
    internal static long PasteboardChangeCount(string? pasteboard) => verbic_input_pasteboard_change_count(pasteboard);

    internal static bool PostEventAccess => verbic_input_post_event_access() != 0;

    // NSWorkspace refreshes these values on the main run loop, which the application must run.
    internal static MacFrontmostApplication? Frontmost()
    {
        int status = verbic_input_frontmost(out int pid, out nint bundleId, out nint name);
        string? bundle = MacNative.TakeString(bundleId), localized = MacNative.TakeString(name);
        return status is 0 or 2 ? new MacFrontmostApplication(pid, bundle, localized, status == 2) : null;
    }

    internal static int FrontmostProcessId() => verbic_input_frontmost_pid();

    // With enhance, Chromium and Electron targets are asked to build their accessibility tree first.
    internal static MacFocusState InspectFocus(int processId, bool enhance = true)
    {
        int status = verbic_input_focus(processId, enhance ? 1 : 0, out int flags, out nint role, out nint subrole);
        return new MacFocusState(status, flags, MacNative.TakeString(role), MacNative.TakeString(subrole));
    }

    // Tri-state arguments: null means the attribute is missing.
    internal static MacFocusState ClassifyFocus(string? role, string? subrole, bool? enabled, bool? focused, bool valueSettable, bool editableAncestor)
    {
        static int Tri(bool? value) => value is null ? -1 : value.Value ? 1 : 0;
        int flags = verbic_input_classify_focus(role, subrole, Tri(enabled), Tri(focused), valueSettable ? 1 : 0, editableAncestor ? 1 : 0);
        return new MacFocusState(0, flags, role, subrole);
    }

    internal static bool IsChromiumLike(string? bundleId, string? bundlePath = null) => verbic_input_is_chromium_like(bundleId, bundlePath) != 0;

    // Windows virtual key held on any of its physical keys, as GetAsyncKeyState reports it.
    internal static bool IsKeyDown(int virtualKey) => MacKeyMap.ToKeyCodes(virtualKey).Any(code => verbic_input_key_is_down(code) == 1);

    internal static bool IsKeyCodeDown(int keyCode) => verbic_input_key_is_down(keyCode) == 1;

    // Posts Command+V; false when the events could not be created or posting is not permitted.
    internal static bool SendPaste() => verbic_input_send_paste() == 1;

    // Returns false when the write failed. changeCount is the count owned by this write, or -1
    // when the pasteboard was not even cleared.
    internal static bool WriteText(string? pasteboard, string text, out long changeCount)
    {
        int status = verbic_input_pasteboard_write_text(pasteboard, text, out nint count);
        changeCount = count;
        return status == 0;
    }

    // Test helpers; the native side refuses the general pasteboard.
    internal static string? ReadText(string pasteboard) => MacNative.TakeString(verbic_input_pasteboard_read_text(pasteboard));
    internal static bool ReleasePasteboard(string pasteboard) => verbic_input_pasteboard_release(pasteboard) == 0;

    internal sealed class PasteboardSnapshot : IDisposable
    {
        nint handle;
        PasteboardSnapshot(nint handle) => this.handle = handle;

        // Captures readable formats; Complete distinguishes a partial backup.
        public static PasteboardSnapshot? Take(string? pasteboard)
        {
            nint handle = verbic_input_pasteboard_snapshot(pasteboard);
            return handle == 0 ? null : new PasteboardSnapshot(handle);
        }

        public bool Complete => verbic_input_pasteboard_snapshot_complete(Handle) == 1;
        public int Items => verbic_input_pasteboard_snapshot_items(Handle);
        public bool Matches(PasteboardSnapshot other) => verbic_input_pasteboard_snapshot_equal(Handle, other.Handle) == 1;

        // Returns the change count owned by the restore, or -1.
        public long Restore(string? pasteboard) => verbic_input_pasteboard_restore(pasteboard, Handle);

        nint Handle => handle != 0 ? handle : throw new ObjectDisposedException(nameof(PasteboardSnapshot));

        public void Dispose()
        {
            nint released = Interlocked.Exchange(ref handle, 0);
            if (released != 0) verbic_input_pasteboard_snapshot_free(released);
        }
    }

    // Same steps and reasons as DesktopInput.InsertAsync on Windows. Differences: the target is
    // compared by process instead of window, and AX failures or timeouts count as unknown.
    internal static Task<InputDelivery> InsertAsync(string text, Func<bool> active, int[]? shortcutKeys = null, CancellationToken token = default, Action<DiagnosticEvent>? report = null)
        => InputDeliveryFlow.InsertAsync(new Port(shortcutKeys), text, active, token, report: report);

    sealed class Port(int[]? shortcutKeys) : IInputDeliveryPort
    {
        readonly int[] waitKeys = [0x11, 0x12, 0x10, 0x5B, 0x5C, .. shortcutKeys ?? [0x20]];
        public bool ShortcutHeld() => waitKeys.Any(IsKeyDown);
        public InputTarget? Target()
        {
            if (Frontmost() is not { } target || target.ProcessId <= 0) return null;
            return new(target.ProcessId, target.BundleId, target.ProcessId == Environment.ProcessId, target.Terminated);
        }
        public async Task<InputFocus> InspectAsync(InputTarget target)
        {
            var focus = await Task.Run(() => InspectFocus((int)target.Identity));
            return new(focus.Editable, focus.Blocked, focus.Status != 0 ? AccessibilityStatus.Failed
                : focus.Blocked ? AccessibilityStatus.Restricted : focus.Editable ? AccessibilityStatus.Editable : AccessibilityStatus.Unknown, NativeStatus: focus.Status, Flags: focus.Flags, KeyboardFocus: focus.KeyboardFocus);
        }
        public bool SameTarget(InputTarget target) => FrontmostProcessId() == target.Identity;
        public long ClipboardSequence => PasteboardChangeCount();
        public IInputClipboardSnapshot? Snapshot() => PasteboardSnapshot.Take(null) is { } original ? new Snapshot(original) : null;
        public ClipboardWrite Write(string text) { bool success = WriteText(null, text, out long count); return new(success, count); }
        public InputDispatch Paste() => SendPaste() ? InputDispatch.Sent : InputDispatch.Rejected;
    }
    sealed class Snapshot(PasteboardSnapshot original) : IInputClipboardSnapshot
    {
        public bool Complete => original.Complete;
        public bool Restore() => original.Restore(null) >= 0;
        public void Dispose() => original.Dispose();
    }

    [LibraryImport(MacNative.Library)]
    private static partial int verbic_input_frontmost(out int pid, out nint bundleId, out nint name);
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_input_frontmost_pid();
    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int verbic_input_is_chromium_like(string? bundleId, string? bundlePath);
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_input_focus(int pid, int enhance, out int flags, out nint role, out nint subrole);
    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int verbic_input_classify_focus(string? role, string? subrole, int enabled, int focused, int valueSettable, int editableAncestor);
    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint verbic_input_pasteboard_change_count(string? name);
    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint verbic_input_pasteboard_snapshot(string? name);
    [LibraryImport(MacNative.Library)]
    private static partial void verbic_input_pasteboard_snapshot_free(nint snapshot);
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_input_pasteboard_snapshot_complete(nint snapshot);
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_input_pasteboard_snapshot_items(nint snapshot);
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_input_pasteboard_snapshot_equal(nint left, nint right);
    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint verbic_input_pasteboard_restore(string? name, nint snapshot);
    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int verbic_input_pasteboard_write_text(string? name, string text, out nint changeCount);
    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint verbic_input_pasteboard_read_text(string name);
    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int verbic_input_pasteboard_release(string name);
    [LibraryImport(MacNative.Library)]
    private static partial long verbic_input_synthetic_tag();
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_input_post_event_access();
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_input_send_paste();
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_input_key_is_down(int keyCode);
}
