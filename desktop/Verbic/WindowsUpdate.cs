using System.IO;
using Microsoft.Win32;

namespace Verbic;

internal static class WindowsUpdate
{
    static string Helper => Path.Combine(AppContext.BaseDirectory, "VerbicUpdate.exe");
    public static bool CanInstall() => File.Exists(Helper);
    // The primary process owns the session lock and has not registered a hotkey or
    // opened any audio device. A staged cold update can go straight to the same
    // installer which verifies and pins the MSI before acknowledging the handoff.
    public static bool ApplyAtLaunch(bool quiet)
    {
        string cache = SoftwareUpdates.CacheDirectory;
        if (!File.Exists(ReleaseUpdate.PendingPointer(cache))) return false;
        using var source = new ReleaseUpdate(cache, false);
        try
        {
            var update = source.ReadPending();
            if (update is null) return false;
            BackupStore.RecoverInterruptedRestore(Settings.Folder);
            var settings = Settings.Load();
            L10n.SetLanguage(settings.Language);
            bool dark = settings.Theme == AppearanceMode.Dark || (settings.Theme == AppearanceMode.System &&
                Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 1) is 0);
            source.Consume();
            Install(update, quiet, L10n.Get("Update.Applying"), dark, CancellationToken.None).GetAwaiter().GetResult();
            return true;
        }
        catch (Exception error) when (ReleaseUpdate.ExpectedFailure(error) || error is System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static Task Install(PendingUpdate update, bool quiet, string label, bool dark, CancellationToken token)
    {
        string relay = Path.Combine(SoftwareUpdates.CacheDirectory, "VerbicUpdate.exe");
        File.Copy(Helper, relay, true); // MSI must be free to replace every file in the installation.
        return UpdateHandoff.Start(relay, [update.Package, update.Manifest.Windows.Sha256, Environment.ProcessPath!,
            SoftwareUpdates.LockPath, Environment.ProcessId.ToString(), quiet ? "tray" : "window", label, dark ? "dark" : "light"], token);
    }
}
