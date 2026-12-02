using System.IO;
using Avalonia;
using Avalonia.Controls;

namespace Verbic;

// Everything a platform head supplies before the desktop app starts (docs/architecture-convergence.md,
// 平台端口). App.Start copies the services into AppState and DictationPorts and creates the rest on
// the UI thread. The offscreen previews and self-tests run without one and inject simulated services.
internal sealed record AppPlatform
{
    // How the shared windows present this platform (PlatformKind).
    public required PlatformKind Kind { get; init; }
    public UpdatePort? Updates { get; init; }
    public required LoginStartupPorts LoginStartup { get; init; }
    // macOS learns the login launch intent in didFinishLaunching, after App initialization.
    public Task<bool>? BackgroundLaunch { get; init; }
    public Action? SecondaryLaunch { get; init; }
    public Func<bool>? ReopenIsBackground { get; init; }
    // AppState services: the credential store, the settings page's devices, saving settings.
    public required IKeyStore Keys { get; init; }
    // A read for an explicit user action (testing the connection) that may ask for access; unset,
    // that action reads Keys silently like every other path.
    public Func<string?>? LoadKeyForUser { get; init; }
    public required Func<List<MicrophoneChoice>> Microphones { get; init; }
    // Optional OS device notifications; callback may run off the UI thread.
    public Func<Action, IDisposable>? WatchMicrophones { get; init; }
    public required Func<string?, IAudioLevelSource> LevelSource { get; init; }
    public required Action<Settings, string?> SaveSettings { get; init; }
    // Null: the settings page's permission summary and the permission guide do not appear.
    public IPermissionProbe? Permissions { get; init; }
    // Opens an already-validated absolute https:// URL in the system browser; never performs HTTP itself.
    public required Action<string> OpenExternalUrl { get; init; }

    // Dictation host effects (DictationPorts).
    public Func<Task> AuthorizeMicrophone { get; init; } = () => Task.CompletedTask;
    public required Func<string?, IAudioRecording> Microphone { get; init; }
    public Func<Exception, string?, string> MicrophoneStartMessage { get; init; } = MicrophoneStartError.Describe;
    public required Func<RecordingSound, bool> PlayRecordingSound { get; init; }
    public required Func<IOutputVolume> OutputVolume { get; init; }
    public required Func<string, Func<bool>, int[], CancellationToken, Action<DiagnosticEvent>, Task<InputDelivery>> Insert { get; init; }
    // A target that takes the transcript while it is spoken; null makes the card show it instead.
    public required Func<Task<IStreamingInput?>> CaptureStreamingTarget { get; init; }

    // Created on the UI thread with its synchronization context, where the listener raises its events.
    public required Func<SynchronizationContext?, IShortcutListener> Shortcuts { get; init; }
    // Starts listening for a second launch (or another request) to show the main window; the
    // callback runs on the given context. Disposed on exit.
    public required Func<SynchronizationContext?, Action, IDisposable> ShowRequests { get; init; }
    public required FloatingWindowPorts Floating { get; init; }
    // Also given to the offscreen previews and the self-test, so their tray checks load it.
    public required TrayIconImage TrayIcon { get; init; }
    // Cross-checks the appearance Avalonia resolves when following the system; null skips it.
    public Func<bool?>? SystemIsDark { get; init; }
    // The main window's (and so the taskbar's) icon; null leaves the platform default (macOS sets none).
    public Func<Stream>? WindowIcon { get; init; }
}

// The platform the shared windows present, declared by the head (docs/architecture-convergence.md,
// mac 适配差异清单). Windows: the custom 48 px title bar with minimise and close-to-tray buttons in a
// system border, the Windows wording of the three paired settings texts, a tray icon that opens the
// main window on a left click. macOS: the system title bar and the Mac.* texts.
internal enum PlatformKind { MacOS, Windows }

// How the capsule and the result card reach the platform: Apply runs before every show (macOS:
// every Space, clicks without activating the app, never key; Windows: WS_EX_NOACTIVATE |
// WS_EX_TOOLWINDOW and MA_NOACTIVATE). Pointer gives the pointer position, or null when unknown, in
// the coordinate space Screens.ScreenFromPoint uses (macOS: points with the origin at the top-left of
// the primary display; Windows: physical pixels of the virtual screen), so the card can follow its
// display. ScreenScaling converts DIPs with the target display's own Screen.Scaling (Windows, per-monitor
// DPI); otherwise with the window's DesktopScaling (macOS, unchanged; see 待核实项). Offscreen windows
// call neither native port. ReduceMotion reads the system animation preference while the capsule
// is shown; previews supply a fake value.
internal sealed record FloatingWindowPorts(Action<Window> Apply, Func<PixelPoint?> Pointer, bool ScreenScaling = false, Func<bool>? ReduceMotion = null);

// The tray image: Open returns a fresh image stream each time; a template image is tinted by the
// macOS menu bar for light, dark and highlighted states. ClickOpensMain: a left click on the icon
// opens the main window (Windows); otherwise a click only opens the menu (macOS).
internal sealed record TrayIconImage(Func<Stream> Open, bool IsTemplate, bool ClickOpensMain = false);
