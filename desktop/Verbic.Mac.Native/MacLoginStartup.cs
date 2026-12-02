using System.Runtime.InteropServices;
namespace Verbic;

internal static partial class MacLoginStartup
{
    public static int Status => verbic_login_status();
    public static bool Change(bool enabled) => verbic_login_change(enabled ? 1 : 0) == 0;
    public static void OpenSettings() => verbic_login_open_settings();
    [LibraryImport(MacNative.Library)] private static partial int verbic_login_status();
    [LibraryImport(MacNative.Library)] private static partial int verbic_login_change(int enabled);
    [LibraryImport(MacNative.Library)] private static partial void verbic_login_open_settings();
}
