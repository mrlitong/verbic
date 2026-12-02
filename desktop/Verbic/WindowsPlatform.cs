using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace Verbic;

// The Windows implementations of the shared app's platform ports (AppPlatform; the port table in
// docs/architecture-convergence.md), over the Windows native layer (Verbic.Windows.Native), which
// does not reference the app. Behaviour matches the WPF client this head replaced.
internal static class WindowsPlatform
{
    // The WPF client's font list; Chinese text and punctuation fall through to Microsoft YaHei UI, which
    // is also the glyph fallback (UiFonts) since Avalonia does not walk the list per character as WPF
    // did. No weight priming: these are static faces, unlike the macOS variable fonts.
    public const string Fonts = "Segoe UI, Microsoft YaHei UI";
    const string ChineseFallback = "Microsoft YaHei UI";

    static readonly Uri IconUri = new("avares://Verbic/Assets/verbic.ico");
    static Stream OpenIcon() => AssetLoader.Open(IconUri);

    // The app icon in the notification area (not a template image); a left click opens the main window.
    public static readonly TrayIconImage TrayIcon = new(OpenIcon, IsTemplate: false, ClickOpensMain: true);

    // The capsule and the card: no activation (FloatingWindow), the pointer from GetCursorPos, and DIPs
    // converted with the target display's own scaling (per-monitor DPI).
    public static readonly FloatingWindowPorts Floating = new(FloatingWindow.Apply, FloatingWindow.Pointer, ScreenScaling: true, ReduceMotion: () => !System.Windows.SystemParameters.ClientAreaAnimation);

    // What the offscreen previews render for Windows (PreviewPlatform).
    public static readonly PreviewPlatform Previews = new()
    {
        Kind = PlatformKind.Windows, TrayIcon = TrayIcon, WindowIcon = OpenIcon, PermissionGuide = false, Fonts = Fonts, ScreenScaling = true,
        FontsResolve = probe => probe.Count == 2 && probe[0].Family == "Segoe UI" && probe[1].Family == "Microsoft YaHei UI",
        FontCheck = "UI font list resolves Latin to Segoe UI and Chinese to Microsoft YaHei UI",
    };

    // Before Avalonia starts, in every entry: Main and the designer's BuildAvaloniaApp (UiFonts.Configure
    // accepts the same configuration twice).
    public static void UseFonts() => UiFonts.Configure(Fonts, primeVariableWeights: false, glyphFallback: ChineseFallback);

    // instance: the single-instance lock Program holds; the designer passes null (no show requests).
    public static AppPlatform Create(WindowsInstance? instance)
    {
        // The streaming target is captured through the listener's Hotkeys (input revisions), which the
        // app creates later on the UI thread.
        WindowsShortcutListener? shortcuts = null;
        return new AppPlatform
        {
            Kind = PlatformKind.Windows,
            Updates = new(WindowsUpdate.CanInstall, WindowsUpdate.Install),
        LoginStartup = new(() => Task.Run(() => WindowsLoginStartup.IsEnabled() ? LoginStartupState.On : LoginStartupState.Off), enabled => Task.Run(() => WindowsLoginStartup.Change(enabled))),
            Keys = KeyStore.Instance,
            Microphones = Microphone.Devices,
            WatchMicrophones = changed => new MicrophoneNotifications(changed),
            LevelSource = id => new Microphone(id, recordAudio: false),
            SaveSettings = (settings, key) => settings.Save(key, KeyStore.Instance),
            // No permission probe: no permission section on the settings page and no permission guide.
            Permissions = null,
            OpenExternalUrl = OpenBrowser,
            // NAudio's HRESULTs are mapped by MicrophoneTestSession; no wrapper, unlike macOS.
            Microphone = id => new Microphone(id),
            PlayRecordingSound = WindowsRecordingSound.Play,
            OutputVolume = WindowsOutputVolume.Open,
            Insert = DesktopInput.InsertAsync,
            CaptureStreamingTarget = () => shortcuts?.CaptureStreamingTarget() ?? Task.FromResult<IStreamingInput?>(null),
            Shortcuts = context => shortcuts = new WindowsShortcutListener(context),
            ShowRequests = (context, show) => instance?.Listen(context, show) ?? new NoRequests(),
            Floating = Floating,
            TrayIcon = TrayIcon,
            WindowIcon = OpenIcon,
            // Avalonia follows the Windows appearance itself; the WPF registry reading is gone.
            SystemIsDark = null,
        };
    }


    static void OpenBrowser(string url)
        => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();

    sealed class NoRequests : IDisposable { public void Dispose() { } }
}

// Hotkeys behind the shared listener interface; the native layer does not reference the app. Every
// event is posted to the UI context passed in: Hotkeys falls back to a WPF Dispatcher on the calling
// thread when given none, which an Avalonia process must never create (负责人取舍第 7 条), so null is
// refused. The context must be single-threaded (Avalonia's UI context is), or Toggle and Cancel could
// run concurrently and out of order.
internal sealed class WindowsShortcutListener : IShortcutListener
{
    readonly Hotkeys hotkeys;

    public WindowsShortcutListener(SynchronizationContext? context)
    {
        ArgumentNullException.ThrowIfNull(context);
        hotkeys = new Hotkeys(context: context);
    }

    public event Action? SessionInactive { add => hotkeys.SessionInactive += value; remove => hotkeys.SessionInactive -= value; }
    public event Action<ShortcutActivation>? Activation { add => hotkeys.Activation += value; remove => hotkeys.Activation -= value; }
    public event Action? Cancel { add => hotkeys.Cancel += value; remove => hotkeys.Cancel -= value; }
    public event Action<string>? Diagnostic { add => hotkeys.Diagnostic += value; remove => hotkeys.Diagnostic -= value; }
    public bool IsCapturing => hotkeys.IsCapturing;
    // A low-level hook always listens on Windows.
    public bool Available => true;
    public bool Set(string shortcut) => hotkeys.Set(shortcut);
    public void Suspend() => hotkeys.Suspend();
    public bool Resume() => hotkeys.Resume();
    public void BeginCapture(Action<string> preview, Action<ShortcutBinding?, string?> completed) => hotkeys.BeginCapture(preview, completed);
    public void EndCapture() => hotkeys.EndCapture();
    public void EnableCancel(bool enabled) => hotkeys.EnableCancel(enabled);

    // The WPF WindowsDictationHost: the focused field takes the transcript while the user has not typed
    // or clicked elsewhere since the recording started (the hook's input revision).
    public Task<IStreamingInput?> CaptureStreamingTarget()
    {
        int revision = hotkeys.InputRevision;
        return StreamingInput.CaptureAsync(() => hotkeys.ObservingInput && hotkeys.InputRevision == revision);
    }

    public void Dispose() => hotkeys.Dispose();
}

// The capsule and the card take clicks without activating the app or changing the insertion target
// (README: the recording capsule's finish and cancel are not a change of input position): WS_EX_NOACTIVATE
// | WS_EX_TOOLWINDOW on every style computation Avalonia makes, and MA_NOACTIVATE for WM_MOUSEACTIVATE.
// Avalonia calls the WndProc hook before its own handling (WindowImpl.WndProcMessageHandler), so the
// hook's answer is the one Windows receives; the Win32 self-test checks both on hidden windows.
internal static class FloatingWindow
{
    internal const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
    internal const uint WS_VISIBLE = 0x10000000, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x80, WS_EX_TRANSPARENT = 0x20;
    internal const uint WM_MOUSEACTIVATE = 0x0021, WM_WINDOWPOSCHANGED = 0x0047;
    internal const nint MA_NOACTIVATE = 3;
    const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
    static readonly ConditionalWeakTable<Window, object> configured = new();

    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] internal struct WindowPosition
    {
        public nint Window, InsertAfter;
        public int X, Y, Width, Height;
        public uint Flags;
    }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] internal static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern nint SetWindowLongPtr(nint window, int index, nint value);

    // Before each show (idempotent). The hooks are added once; the style bits are also set on the
    // existing window, since Avalonia applies the callback only at its next style computation.
    public static void Apply(Window window)
    {
        if (Handle(window) is not { } handle) return;
        if (!configured.TryGetValue(window, out _))
        {
            Win32Properties.AddWindowStylesCallback(window, Styles);
            Win32Properties.AddWndProcHookCallback(window, Hook);
            configured.Add(window, new object());
        }
        nint style = GetWindowLongPtr(handle, GWL_EXSTYLE);
        nint wanted = style | (nint)(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        if (wanted != style) SetWindowLongPtr(handle, GWL_EXSTYLE, wanted);
        FitClient(window, handle);
    }

    // Moving a hidden window to a display with another scaling (the card following the pointer) leaves
    // the native size at the old display's scaling until a WM_DPICHANGED that a hidden window may not get,
    // and TopLevel.RenderScaling keeps the old value too. Before the window shows, its client area is set
    // to its DIP size at the scaling of the display it now sits on (the same Screen.Scaling the placement
    // converted with), as Avalonia's own Resize computes it.
    static void FitClient(Window window, nint handle)
    {
        if (double.IsNaN(window.Width) || double.IsNaN(window.Height) || !GetClientRect(handle, out var client)) return;
        if (FloatingDisplay.Of(window.Screens.ScreenFromWindow(window)) is not { } display) return;
        var wanted = TargetClient(new Size(window.Width, window.Height), display, new PixelSize(client.Right - client.Left, client.Bottom - client.Top));
        if (wanted is { } size) SetWindowPos(handle, 0, 0, 0, size.Width, size.Height, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    // The client size for a window of size DIPs on display, or null when client already has it.
    internal static PixelSize? TargetClient(Size size, FloatingDisplay display, PixelSize client)
    {
        var wanted = FloatingPlacement.ClientPixels(size, display.Scaling);
        return wanted == client ? null : wanted;
    }

    internal static (uint Style, uint ExStyle) Styles(uint style, uint exStyle) => (style, exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

    internal static nint Hook(nint window, uint message, nint wParam, nint lParam, ref bool handled)
    {
        // A shown capsule was observed behind normal windows despite WS_EX_TOPMOST. Restore
        // actual Z order after the native show, including Avalonia's owner/style updates.
        // This move neither activates nor shows a window; its nested notification has no
        // SWP_SHOWWINDOW, so it does not enter this branch again.
        if (message == WM_WINDOWPOSCHANGED && (Marshal.PtrToStructure<WindowPosition>(lParam).Flags & SWP_SHOWWINDOW) != 0)
            SetWindowPos(window, -1 /* HWND_TOPMOST */, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        if (message != WM_MOUSEACTIVATE) return 0;
        // Deliver the click, keep the foreground input focused.
        handled = true;
        return MA_NOACTIVATE;
    }

    // Physical pixels of the virtual screen (the process is per-monitor DPI aware, app.manifest), the
    // space Avalonia's Win32 Screens and ScreenFromPoint use.
    public static PixelPoint? Pointer() => GetCursorPos(out var point) ? new PixelPoint(point.X, point.Y) : null;

    internal static nint? Handle(Window window)
        => window.TryGetPlatformHandle() is { HandleDescriptor: "HWND", Handle: not 0 } handle ? handle.Handle : null;
}
