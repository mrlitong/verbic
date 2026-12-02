using System.Runtime.InteropServices;

namespace Verbic;

// Floating-panel behaviour for the dictation capsule and result card (WindowLevel.swift).
// Every call takes the NSWindow pointer from Avalonia's TryGetPlatformHandle and must run on
// the main (Avalonia UI) thread.
internal static partial class MacWindowBehavior
{
    [Flags]
    public enum Applied
    {
        None = 0,
        // canJoinAllSpaces | fullScreenAuxiliary (plus stationary and ignoresCycle).
        AllSpaces = 1,
        // Clicks do not activate the application (the NSPanel non-activating flag).
        NoActivation = 2,
        // The window never becomes key, so keyboard focus stays in the user's application.
        NoKey = 4,
        All = AllSpaces | NoActivation | NoKey,
    }

    // Idempotent; returns what took effect. Throws for a foreign handle or off the main thread.
    public static Applied MakeFloatingPanel(nint window)
    {
        int result = verbic_window_make_floating_panel(window);
        return result switch
        {
            >= 0 => (Applied)result,
            -2 => throw new InvalidOperationException("Floating-panel setup must run on the main thread."),
            _ => throw new ArgumentException("The handle is not an NSWindow.", nameof(window)),
        };
    }

    // Pointer location in Avalonia screen coordinates (points, top-left of the primary display).
    public static bool TryGetCursor(out double x, out double y) => verbic_window_cursor_location(out x, out y) == 0;

    [LibraryImport(MacNative.Library)] private static partial int verbic_window_make_floating_panel(nint window);
    [LibraryImport(MacNative.Library)] private static partial int verbic_window_cursor_location(out double x, out double y);
}
