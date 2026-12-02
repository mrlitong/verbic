using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;

namespace Verbic;

// macOS counterpart of the Windows WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW + MA_NOACTIVATE setup
// shared by the capsule and the result card (FloatingWindowPorts). Avalonia covers transparency,
// no decorations, Topmost (NSFloatingWindowLevel) and showing without activation;
// MacWindowBehavior adds every Space and full-screen app, clicks without activating the app, and
// never key.
internal static class FloatingPanel
{
    // Applies the native behaviour before each show (idempotent, so nothing Avalonia changes
    // later can undo it). Windows without an NSWindow are left alone.
    public static void Apply(Window window)
    {
        if (NativeWindow(window) is not { } handle) return;
        try
        {
            var applied = MacWindowBehavior.MakeFloatingPanel(handle);
            if (applied != MacWindowBehavior.Applied.All) Trace.WriteLine($"Floating panel for {window.GetType().Name} applied only {applied}.");
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.WriteLine("Floating panel skipped: " + error.Message);
        }
    }

    // The pointer for the display the result card follows, in the space Screens.ScreenFromPoint
    // uses: points, origin at the top-left of the primary display (as the native layer reports it).
    public static PixelPoint? Pointer()
    {
        try { return MacWindowBehavior.TryGetCursor(out double x, out double y) ? new PixelPoint((int)Math.Floor(x), (int)Math.Floor(y)) : null; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.WriteLine("Pointer location unavailable: " + error.Message);
            return null;
        }
    }

    static nint? NativeWindow(Window window)
        => OperatingSystem.IsMacOS() && window.TryGetPlatformHandle() is { HandleDescriptor: "NSWindow", Handle: not 0 } handle ? handle.Handle : null;
}
