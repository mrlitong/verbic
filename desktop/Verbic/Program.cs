using Avalonia;
using Avalonia.Controls;

namespace Verbic;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "--verify-upgrade-fixture") return UpgradeFixtureDiagnostics.Run(args, KeyStore.Instance);
        if (args.Any(a => a.StartsWith("--export-diagnostics", StringComparison.Ordinal))) return LocalDiagnostics.RunExport(args);
        // Every entry below renders text, so the font list is set before any of them starts Avalonia.
        WindowsPlatform.UseFonts();
        // Offscreen and self-test entries: headless, test data and simulated devices; none of them
        // shows a window, touches the user's data or takes the single-instance lock.
        int previews = Array.IndexOf(args, "--render-previews");
        if (previews >= 0)
            return PreviewDiagnostics.Run(args[(previews + 1)..], WindowsPlatform.Previews);
        int selfTest = Array.IndexOf(args, "--dictation-selftest");
        if (selfTest >= 0) return WindowsDictationDiagnostics.RunSelfTest(args[(selfTest + 1)..]);
        // The capsule's and card's Win32 behaviour on hidden windows (Avalonia's Win32 backend, which
        // cannot share a process with the headless one).
        int windowChecks = Array.IndexOf(args, "--window-checks");
        if (windowChecks >= 0) return WindowsWindowDiagnostics.Run(args[(windowChecks + 1)..]);
        // The real recognition with the stored key: calls DashScope.
        int cloud = Array.IndexOf(args, "--dictation-cloud");
        if (cloud >= 0) return DictationDiagnostics.RunCloud(args[(cloud + 1)..], KeyStore.Instance, PlatformKind.Windows);
        // Imports the API key from an env file into Credential Manager and exits without the UI.
        int import = Array.IndexOf(args, "--import-key-file");
        if (import >= 0) return KeyImport.Run(args[(import + 1)..], KeyStore.Instance, "Credential Manager", error => error is System.ComponentModel.Win32Exception);
        // One app per user session; a second launch asks the running app to show its main window.
        using var instance = WindowsInstance.TryAcquire(WindowsInstance.Name);
        if (instance is null) { if (!args.Contains("--tray")) WindowsInstance.RequestShow(WindowsInstance.Name, WindowsInstance.AllowRunningAppToForeground); return 0; }
        if (ReleaseUpdate.Stable && SoftwareUpdates.InstallerRunning()) return 0;
        if (ReleaseUpdate.Stable && WindowsUpdate.CanInstall())
        {
            WindowsLoginStartup.MigrateInstalledPath();
            if (WindowsUpdate.ApplyAtLaunch(args.Contains("--tray"))) return 0;
        }
        running = instance;
        // Closing windows keeps the tray icon, as the WPF client's explicit shutdown did; --tray (login)
        // starts without windows.
        return DiagnosticRuntime.Run(Settings.Folder, () => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown));
    }

    static WindowsInstance? running;

    // The shared app with the Windows ports. Also used by the Avalonia previewer, which calls it without
    // Main, so it sets the fonts itself (and has no instance lock or show requests).
    public static AppBuilder BuildAvaloniaApp()
    {
        WindowsPlatform.UseFonts();
        return AppBuilder.Configure(() => new App(WindowsPlatform.Create(running))).UsePlatformDetect()
            .With(UiFonts.Options).LogToTrace();
    }
}
