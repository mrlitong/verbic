using System.IO;
using Avalonia;
using Avalonia.Controls;

namespace Verbic;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "--verify-upgrade-fixture") return UpgradeFixtureDiagnostics.Run(args, MacKeyStore.Instance);
        if (args.Any(a => a.StartsWith("--export-diagnostics", StringComparison.Ordinal))) return LocalDiagnostics.RunExport(args);
        // Every entry below renders text, so the font list is set before any of them starts Avalonia.
        MacPlatform.UseFonts();
        int previews = Array.IndexOf(args, "--render-previews");
        if (previews >= 0)
            return PreviewDiagnostics.Run(args[(previews + 1)..], MacPlatform.Previews);
        // Dictation checks: headless, simulated devices; the cloud variant calls DashScope.
        int selfTest = Array.IndexOf(args, "--dictation-selftest");
        if (selfTest >= 0) return MacDictationDiagnostics.RunSelfTest(args[(selfTest + 1)..]);
        int cloud = Array.IndexOf(args, "--dictation-cloud");
        if (cloud >= 0) return DictationDiagnostics.RunCloud(args[(cloud + 1)..], MacKeyStore.Instance, PlatformKind.MacOS);
        // Imports the API key from an env file into the keychain and exits, as on Windows.
        int import = Array.IndexOf(args, "--import-key-file");
        if (import >= 0) return KeyImport.Run(args[(import + 1)..], MacKeyStore.Instance, "keychain", error => error is MacKeychainException);
        // One app per user, as the Windows mutex "Local\Verbic.Desktop"; a second launch asks the
        // running app to show its main window (App, MacInstance) and exits.
        using var instance = InstanceLock.TryAcquire(Path.Combine(Settings.Folder, ".mac-instance.lock"));
        using var launch = new MacApplicationLaunch();
        // Even a second process waits for its Apple Event: a login launch must not raise the
        // existing window. It creates no AppState, tray, devices or diagnostic session.
        int Run() => BuildAvaloniaApp(launch, secondary: instance is null)
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        return instance is null ? Run() : DiagnosticRuntime.Run(Settings.Folder, Run);
    }

    // The shared app with the macOS ports. Also used by the Avalonia previewer, which calls it
    // without Main, so it sets the fonts itself. A menu-bar app: no Dock icon and no Command-Tab
    // entry (LSUIElement in the bundle as well).
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null, false);

    static AppBuilder BuildAvaloniaApp(MacApplicationLaunch? launch, bool secondary)
    {
        MacPlatform.UseFonts();
        var builder = AppBuilder.Configure(() => new App(MacPlatform.Create() with
        {
            BackgroundLaunch = launch?.Ready,
            SecondaryLaunch = secondary ? MacInstance.RequestShow : null,
            ReopenIsBackground = () => MacApplicationLaunch.IsLoginEvent,
        })).UsePlatformDetect()
            .With(UiFonts.Options).With(new MacOSPlatformOptions { ShowInDock = false }).LogToTrace();
        if (launch is not null) builder.AfterPlatformServicesSetup(_ => launch.Install());
        return builder;
    }
}

// An exclusive lock on a file in the user's data folder: .NET maps FileShare.None to flock on
// macOS, which the system releases when the process ends, even after a crash.
internal static class InstanceLock
{
    public static FileStream? TryAcquire(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
}
