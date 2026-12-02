using Avalonia;
using Avalonia.Platform;

namespace Verbic;

// A display as the capsule and the result card see it: bounds and work area in the platform's screen
// space (Screens: physical pixels on Windows, points on macOS) and its scaling.
internal readonly record struct FloatingDisplay(PixelRect Bounds, PixelRect WorkingArea, double Scaling)
{
    public static FloatingDisplay? Of(Screen? screen) => screen is null ? null : new(screen.Bounds, screen.WorkingArea, screen.Scaling);

    // Changes when the pointer moves to another display or the display itself changes (size, DPI, taskbar).
    public string Key => $"{Bounds}:{WorkingArea}:{Scaling}";
}

// Where the capsule and the result card go (平台端口: 屏幕坐标换算), as pure functions over displays so the
// previews check them with simulated ones. scale converts DIPs into the display's screen space: the
// target display's own Scaling where FloatingWindowPorts.ScreenScaling is set (Windows, per-monitor DPI),
// otherwise the window's DesktopScaling (macOS, unchanged; see 待核实项).
internal static class FloatingPlacement
{
    // Bottom centre of the work area, 14 DIP above its bottom edge, as the WPF capsule.
    public static PixelPoint Capsule(PixelRect workArea, double scale, Size size) => new(
        workArea.X + (int)Math.Round((workArea.Width - size.Width * scale) / 2),
        workArea.Bottom - (int)Math.Round((size.Height + 14) * scale));

    // Align the painted bottom edges, accounting for each window's transparent shadow margin.
    public static PixelPoint Card(PixelRect workArea, double scale, Size size, double lift = 0, double bottomMargin = 24) => new(
        workArea.X + (int)Math.Round((workArea.Width - size.Width * scale) / 2),
        workArea.Bottom - (int)Math.Round((size.Height + 26 + lift - bottomMargin) * scale));

    // Centred in the work area (the main window's first show on Windows, as WPF CenterScreen).
    public static PixelPoint Centered(PixelRect workArea, double scale, Size size) => new(
        workArea.X + (int)Math.Round((workArea.Width - size.Width * scale) / 2),
        workArea.Y + (int)Math.Round((workArea.Height - size.Height * scale) / 2));

    // The client size in pixels a window of size DIPs takes on a display, as Avalonia converts it
    // ((int) of DIPs × scaling); the Windows head restores it after a move to a display with another
    // scaling (FloatingWindow.Apply).
    public static PixelSize ClientPixels(Size size, double scale) => new((int)(size.Width * scale), (int)(size.Height * scale));

    // The display the card follows: the one under the pointer, else the primary display. Null when no
    // display is known, or when it is the one of the last placement (lastKey) and force is not set.
    public static FloatingDisplay? Follow(ref string? lastKey, PixelPoint? pointer, Func<PixelPoint, FloatingDisplay?> displayAt,
        FloatingDisplay? primary, bool force)
    {
        if (((pointer is { } point ? displayAt(point) : null) ?? primary) is not { } display) return null;
        if (!force && display.Key == lastKey) return null;
        lastKey = display.Key;
        return display;
    }

    // The scale a window converts with on a display (see FloatingWindowPorts.ScreenScaling).
    public static double Scale(FloatingWindowPorts ports, FloatingDisplay display, double desktopScaling)
        => ports.ScreenScaling ? display.Scaling : desktopScaling;
}
