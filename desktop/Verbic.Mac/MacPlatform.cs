using System.Diagnostics;
using Avalonia.Platform;

namespace Verbic;

// The macOS implementations of the shared app's platform ports (AppPlatform; the port table in
// docs/architecture-convergence.md). Native errors reach the user in the language pack (MacErrors).
internal static class MacPlatform
{
    // The built-in San Francisco face is registered as "System Font"; "SF Pro Text" only resolves
    // when Apple's SF Pro package is installed. Chinese text and punctuation fall through to PingFang SC.
    public const string Fonts = "SF Pro Text, System Font, PingFang SC";

    // The menu-bar template image, also used by the previews' and self-test's tray checks.
    public static readonly TrayIconImage TrayIcon = new(() => AssetLoader.Open(new Uri("avares://Verbic.Mac/Assets/tray-template.png")), IsTemplate: true);

    // Before Avalonia starts, in every entry: Main and the designer's BuildAvaloniaApp. Repeating
    // the same configuration is allowed (UiFonts.Configure).
    public static void UseFonts() => UiFonts.Configure(Fonts, primeVariableWeights: true, glyphFallback: "PingFang SC");

    // What the offscreen previews render for macOS (PreviewPlatform).
    public static readonly PreviewPlatform Previews = new()
    {
        Kind = PlatformKind.MacOS, TrayIcon = TrayIcon, PermissionGuide = true, Fonts = Fonts, ScreenScaling = false,
        FontsResolve = probe => probe.Count == 2 && probe[0].Family is "SF Pro Text" or "System Font" && probe[1].Family == "PingFang SC",
        FontCheck = "UI font list resolves Latin to San Francisco and Chinese to PingFang SC",
    };

    internal static async Task AuthorizeMicrophoneAsync(MicrophoneAuthorization status, Func<Task<bool>> request)
    {
        if (status == MicrophoneAuthorization.NotDetermined && !await request())
            throw MacErrors.Localize(new MacAudioException(L10n.Get("Mac.MicrophoneDenied"), -3));
    }

    public static AppPlatform Create() => new()
    {
        Kind = PlatformKind.MacOS,
        Updates = new(MacUpdate.CanInstall, MacUpdate.Install),
        LoginStartup = new(() => Task.Run(() => MacLoginStartup.Status switch
        {
            1 => LoginStartupState.On,
            2 => LoginStartupState.RequiresApproval,
            _ => LoginStartupState.Off,
        }), enabled => Task.Run(() => MacLoginStartup.Change(enabled)), MacLoginStartup.OpenSettings),
        Keys = MacKeyStore.Instance,
        // Testing the connection and saving settings are user actions: the keychain may ask for access.
        LoadKeyForUser = () => MacKeyStore.Instance.Interactive.Load(),
        Microphones = () => MacErrors.Run(MacMicrophone.Devices),
        LevelSource = id => LocalizedMicrophone.Open(id, recordAudio: false),
        SaveSettings = (settings, key) => MacErrors.Run(() => settings.Save(key, MacKeyStore.Instance.Interactive)),
        Permissions = new MacPermissionProbe(),
        OpenExternalUrl = OpenBrowser,
        Microphone = id => LocalizedMicrophone.Open(id),
        AuthorizeMicrophone = () => Task.Run(() => AuthorizeMicrophoneAsync(MacPermissions.Microphone, MacPermissions.RequestMicrophoneAsync)),
        MicrophoneStartMessage = MacErrors.DescribeStart,
        PlayRecordingSound = MacRecordingSound.Play,
        OutputVolume = MacOutputVolume.Open,
        Insert = MacDesktopInput.InsertAsync,
        // No AX revisions on macOS: preview live text, then attempt one paste at completion.
        CaptureStreamingTarget = () => Task.FromResult<IStreamingInput?>(null),
        Shortcuts = context => new MacShortcutListener(new MacHotkeys(context: context)),
        ShowRequests = (context, show) =>
        {
            var instance = new MacInstance(context);
            instance.ShowRequested += show;
            return instance;
        },
        Floating = new(FloatingPanel.Apply, FloatingPanel.Pointer, ReduceMotion: () => MacAppearance.ReduceMotion),
        TrayIcon = MacPlatform.TrayIcon,
        SystemIsDark = NativeIsDark,
    };

    static void OpenBrowser(string url)
        => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();

    static bool? NativeIsDark()
    {
        try { return MacAppearance.IsDark; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.WriteLine("Theme check skipped: " + error.Message);
            return null;
        }
    }
}

// MacHotkeys behind the shared listener interface; Mac.Native does not reference the app.
internal sealed class MacShortcutListener(MacHotkeys hotkeys) : IShortcutListener
{
    public event Action? SessionInactive { add => hotkeys.SessionInactive += value; remove => hotkeys.SessionInactive -= value; }
    public event Action<ShortcutActivation>? Activation { add => hotkeys.Activation += value; remove => hotkeys.Activation -= value; }
    public event Action? Cancel { add => hotkeys.Cancel += value; remove => hotkeys.Cancel -= value; }
    public event Action<string>? Diagnostic { add => hotkeys.Diagnostic += value; remove => hotkeys.Diagnostic -= value; }
    public bool IsCapturing => hotkeys.IsCapturing;
    // No event tap: Input Monitoring is missing (StartError -2) or the tap was refused.
    public bool Available => hotkeys.Mode != MacKeyboardTapMode.None;
    public bool Set(string shortcut) => hotkeys.Set(shortcut);
    public void Suspend() => hotkeys.Suspend();
    public bool Resume() => hotkeys.Resume();
    public void BeginCapture(Action<string> preview, Action<ShortcutBinding?, string?> completed) => hotkeys.BeginCapture(preview, completed);
    public void EndCapture() => hotkeys.EndCapture();
    public void EnableCancel(bool enabled) => hotkeys.EnableCancel(enabled);
    public void Dispose() => hotkeys.Dispose();
}

internal sealed class MacPermissionProbe : IPermissionProbe
{
    public PermissionState State(AppPermission permission) => permission switch
    {
        AppPermission.Microphone => MacPermissions.Microphone switch
        {
            MicrophoneAuthorization.Authorized => PermissionState.Granted,
            MicrophoneAuthorization.NotDetermined => PermissionState.NotDetermined,
            _ => PermissionState.Missing,
        },
        _ => MacPermissions.IsGranted(Native(permission)) ? PermissionState.Granted : PermissionState.Missing,
    };

    // The request calls add the app to the System Settings list (and may show the system
    // prompt) so the user finds it there; an undecided microphone only needs the prompt.
    public void Open(AppPermission permission)
    {
        switch (permission)
        {
            case AppPermission.Accessibility: MacPermissions.RequestAccessibility(); break;
            case AppPermission.InputMonitoring: MacPermissions.RequestInputMonitoring(); break;
            case AppPermission.Microphone when MacPermissions.Microphone == MicrophoneAuthorization.NotDetermined:
                _ = MacPermissions.RequestMicrophoneAsync(); return;
        }
        MacPermissions.OpenSettings(Native(permission));
    }

    static MacPermission Native(AppPermission permission) => permission switch
    {
        AppPermission.Accessibility => MacPermission.Accessibility,
        AppPermission.InputMonitoring => MacPermission.InputMonitoring,
        _ => MacPermission.Microphone,
    };
}
