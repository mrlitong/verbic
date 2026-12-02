using Avalonia.Controls;
namespace Verbic;

internal static class DialogFit
{
    public static void ToScreen(Window dialog, Window? owner)
    {
        var screens = (owner ?? dialog).Screens;
        var screen = (owner is null ? null : screens?.ScreenFromWindow(owner)) ?? screens?.Primary;
        if (screen is not null) ToWorkArea(dialog, screen.WorkingArea.Height / screen.Scaling);
    }
    public static void ToWorkArea(Window dialog, double workAreaHeight) => dialog.Height = Math.Min(dialog.Height, workAreaHeight - 30);
}
