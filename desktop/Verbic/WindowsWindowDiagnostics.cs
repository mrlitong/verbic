using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using static Verbic.DictationDiagnostics;
using static Verbic.FloatingWindow;

namespace Verbic;

// --window-checks <report.json>: the Win32 behaviour of the real windows on Avalonia's Win32 backend,
// which creates each HWND with the window (the headless backend has none, and the two cannot share a
// process, so this is its own entry). Every window stays hidden: nothing is shown, activated or moved
// into view, no input is sent and the foreground never changes; only messages to our own hidden
// windows and read-only queries (the pointer position, the screens). Checks W-1, W-2 and the Win32
// parts of W-3 and of the main window frame (docs/convergence-check-reconciliation.md).
internal static class WindowsWindowDiagnostics
{
    const uint WS_THICKFRAME = 0x00040000, WS_CAPTION = 0x00C00000, WS_SYSMENU = 0x00080000, WS_EX_APPWINDOW = 0x00040000;
    const uint WM_CLOSE = 0x0010, WM_GETICON = 0x007F, WM_NCHITTEST = 0x0084, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
    const nint HTCLIENT = 1, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTBOTTOMRIGHT = 17, MA_ACTIVATE = 1;
    const uint SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetFocus();
    [DllImport("user32.dll")] static extern nint GetActiveWindow();

    public static int Run(string[] args)
    {
        if (args.Length < 1 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("Usage: --window-checks <report.json>");
            return 2;
        }
        string reportPath = Path.GetFullPath(args[0]);
        var report = new Report();
        string root = Path.Combine(Path.GetDirectoryName(reportPath)!, "window-data-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            AppBuilder.Configure<App>().UseWin32().UseSkia().UseHarfBuzz().With(UiFonts.Options).SetupWithoutStarting();
            var app = (App)Application.Current!;
            report.Check(app.ApplicationLifetime is null && app.State is null, "Win32 run has no desktop lifetime, tray or settings");
            nint foreground = GetForegroundWindow();
            report.Info["os"] = Environment.OSVersion.VersionString;
            MicrophoneDeviceChecks(report);
            FloatingChecks(report);
            HookOrderCheck(report);
            MainWindowChecks(app, root, report);
            report.Check(GetForegroundWindow() == foreground, "the foreground window never changed");
        }
        catch (Exception error) { report.Check(false, "window checks completed", error.ToString()); }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { report.Info["cleanup"] = error.Message; }
        }
        return report.Write(reportPath, new { mode = "window-checks" });
    }

    static void MicrophoneDeviceChecks(Report report)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var devices = Microphone.Devices();
        elapsed.Stop();
        report.Info["microphoneEnumerationMilliseconds"] = elapsed.Elapsed.TotalMilliseconds;
        var warm = new List<double>();
        for (int i = 0; i < 5; i++)
        {
            elapsed.Restart(); Microphone.Devices(); elapsed.Stop(); warm.Add(elapsed.Elapsed.TotalMilliseconds);
        }
        report.Info["microphoneWarmEnumerationMilliseconds"] = warm;
        report.Check(devices.Count == 0 || devices[0].Id is null, "microphone enumeration reads properties with default first");
        int signals = 0;
        using var notifications = new MicrophoneNotifications(() => signals++);
        notifications.OnPropertyValueChanged("fixture", new NAudio.CoreAudioApi.PropertyKey(Guid.Empty, 0));
        notifications.OnDefaultDeviceChanged(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Console, "fixture");
        report.Check(signals == 0, "microphone notifications ignore unrelated properties and output default");
        notifications.OnPropertyValueChanged("fixture", NAudio.CoreAudioApi.PropertyKeys.PKEY_Device_FriendlyName);
        notifications.OnPropertyValueChanged("fixture", NAudio.CoreAudioApi.PropertyKeys.PKEY_DeviceInterface_FriendlyName);
        notifications.OnDefaultDeviceChanged(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.Role.Console, "fixture");
        report.Check(signals == 3, "microphone notifications respond to names and capture default");
        notifications.Dispose(); notifications.OnDeviceAdded("fixture");
        report.Check(signals == 3, "microphone notifications ignore delivery after unregistering");
    }

    static nint Hwnd(Window window) => Handle(window) ?? throw new InvalidOperationException("No HWND for " + window.GetType().Name);
    static uint ExStyle(nint window) => (uint)GetWindowLongPtr(window, GWL_EXSTYLE);
    static uint Style(nint window) => (uint)GetWindowLongPtr(window, GWL_STYLE);
    static bool NoActivate(nint window) => (ExStyle(window) & (WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW)) == (WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW)
        && (ExStyle(window) & WS_EX_TRANSPARENT) == 0;
    static bool Hidden(nint window) => !IsWindowVisible(window) && (Style(window) & WS_VISIBLE) == 0;
    static nint MouseActivate(nint window) => SendMessage(window, WM_MOUSEACTIVATE, window, (nint)((WM_LBUTTONDOWN << 16) | (uint)HTCLIENT));

    // W-1, W-2 and the placement of W-3 with the head's real ports (WindowsPlatform.Floating), reached
    // through the presenting entries themselves: Overlay.Present and ResultWindow.Present and
    // PresentStreaming run PrepareToPresent… and then only Show, which is the one step left out here.
    static void FloatingChecks(Report report)
    {
        var ports = WindowsPlatform.Floating;
        var overlay = new Overlay(ports);
        var result = new ResultWindow(ports, _ => Task.CompletedTask);
        var streaming = new ResultWindow(ports, _ => Task.CompletedTask);
        var control = new Overlay(new FloatingWindowPorts(_ => { }, () => null, ScreenScaling: true));
        var ordinary = new Window { Width = 120, Height = 80 };
        try
        {
            nint o = Hwnd(overlay), r = Hwnd(result), t = Hwnd(streaming), c = Hwnd(control);
            report.Check(!NoActivate(o) && !NoActivate(r) && !NoActivate(t) && MouseActivate(c) == MA_ACTIVATE,
                "without the platform port Avalonia's windows lack WS_EX_NOACTIVATE and answer WM_MOUSEACTIVATE with MA_ACTIVATE");
            bool presented = overlay.PrepareToPresent(OverlayState.Recording);
            result.PrepareToPresent("琢言", L10n.Get("DesktopInput.CopyToUse"));
            bool streamed = streaming.PrepareToPresentStreaming("琢言");
            report.Check(presented && NoActivate(o) && Hidden(o) && !overlay.ShowActivated,
                "capsule: Present gives the hidden HWND WS_EX_NOACTIVATE and WS_EX_TOOLWINDOW, not WS_EX_TRANSPARENT");
            report.Check(NoActivate(r) && Hidden(r) && !result.ShowActivated && streamed && NoActivate(t) && Hidden(t),
                "result card: Present and PresentStreaming give the hidden HWND WS_EX_NOACTIVATE and WS_EX_TOOLWINDOW, not WS_EX_TRANSPARENT");
            report.Check(MouseActivate(o) == MA_NOACTIVATE && MouseActivate(r) == MA_NOACTIVATE && MouseActivate(t) == MA_NOACTIVATE,
                "capsule and card answer WM_MOUSEACTIVATE with MA_NOACTIVATE (clicks keep the foreground input)");
            FloatingOrderChecks(new[] { o, r, t }, Hwnd(ordinary), report);
            // Avalonia recomputes every style when the taskbar entry changes; the callback keeps the bits.
            overlay.ShowInTaskbar = true;
            bool recomputed = (ExStyle(o) & WS_EX_APPWINDOW) != 0 && NoActivate(o);
            overlay.ShowInTaskbar = false;
            report.Check(recomputed && NoActivate(o) && (ExStyle(o) & WS_EX_APPWINDOW) == 0 && Hidden(o),
                "Avalonia's own style computation keeps WS_EX_NOACTIVATE and WS_EX_TOOLWINDOW (AddWindowStylesCallback)");

            // The capsule and the card on the display under the real pointer, both in
            // Avalonia's Win32 screen space and converted with that display's own scaling.
            var primary = FloatingDisplay.Of(overlay.Screens.Primary);
            report.Info["screens"] = overlay.Screens.All.Select(s => $"{s.Bounds} work {s.WorkingArea} at {s.Scaling}").ToArray();
            var pointer = ports.Pointer();
            report.Info["pointer"] = pointer?.ToString();
            var display = (pointer is { } at ? FloatingDisplay.Of(result.Screens.ScreenFromPoint(at)) : null) ?? primary;
            report.Check(display is { } p && overlay.Position == FloatingPlacement.Capsule(p.WorkingArea, p.Scaling, new Size(overlay.Width, overlay.Height)) && Hidden(o),
                $"capsule placement on the Win32 pointer display: bottom centre at its own scaling, still hidden ({overlay.Position})");
            report.Check(pointer is null || FloatingDisplay.Of(result.Screens.ScreenFromPoint(pointer.Value)) is not null,
                "GetCursorPos reports the pointer in the space of Avalonia's Win32 screens");
            var size = result.MeasureContent();
            GetClientRect(r, out var client);
            report.Check(display is { } d && result.Position == FloatingPlacement.Card(d.WorkingArea, d.Scaling, size)
                && new PixelSize(client.Right - client.Left, client.Bottom - client.Top) == FloatingPlacement.ClientPixels(size, d.Scaling) && Hidden(r),
                $"card placement on the Win32 display under the pointer: position and pixel size at that display's scaling, still hidden ({result.Position}, {client.Right}x{client.Bottom})");

            ClickFocusProbe(overlay, o, report);
        }
        finally { overlay.Close(); result.Close(); streaming.Close(); control.Close(); ordinary.Close(); }
    }

    // Lower each floating window behind an ordinary window. Deliver the native show notification
    // without showing either window, then check actual Z order (not just the style bit).
    // Repeated shows must repair it without changing focus.
    static void FloatingOrderChecks(nint[] windows, nint control, Report report)
    {
        const uint noMoveOrSize = 0x3, show = 0x40, hide = 0x80, topmost = 0x8;
        nint foreground = GetForegroundWindow(), focus = GetFocus(), active = GetActiveWindow();
        SetWindowPos(control, -2 /* HWND_NOTOPMOST */, 0, 0, 0, 0, noMoveOrSize | SWP_NOACTIVATE);
        static bool Above(nint window, nint other)
        {
            for (nint previous = GetWindow(other, 3 /* GW_HWNDPREV */); previous != 0; previous = GetWindow(previous, 3))
                if (previous == window) return true;
            return false;
        }
        nint data = Marshal.AllocHGlobal(Marshal.SizeOf<WindowPosition>());
        try
        {
            foreach (nint window in windows)
            {
                GetWindowRect(window, out var before);
                for (int repeat = 0; repeat < 2; repeat++)
                {
                    SetWindowPos(window, 1 /* HWND_BOTTOM */, 0, 0, 0, 0, noMoveOrSize | SWP_NOACTIVATE);
                    SetWindowPos(control, 0 /* HWND_TOP */, 0, 0, 0, 0, noMoveOrSize | SWP_NOACTIVATE);
                    report.Check(!Above(window, control),
                        $"floating window {window:X}, pass {repeat}: floating window starts behind an ordinary window");
                    var position = new WindowPosition { Window = window, Flags = noMoveOrSize | SWP_NOZORDER | SWP_NOACTIVATE | hide };
                    Marshal.StructureToPtr(position, data, false);
                    SendMessage(window, WM_WINDOWPOSCHANGED, 0, data);
                    report.Check(!Above(window, control), "a hide notification does not raise the floating window");
                    position.Flags = noMoveOrSize | SWP_NOZORDER | SWP_NOACTIVATE | show;
                    Marshal.StructureToPtr(position, data, false);
                    SendMessage(window, WM_WINDOWPOSCHANGED, 0, data);
                    GetWindowRect(window, out var after);
                    report.Check(Above(window, control) && (ExStyle(window) & topmost) != 0 && NoActivate(window)
                        && Hidden(window) && Hidden(control) && before.Equals(after)
                        && GetForegroundWindow() == foreground && GetFocus() == focus && GetActiveWindow() == active,
                        $"floating window {window:X}, pass {repeat}: native show restores actual Z order, preserving geometry, focus and hidden state");
                }
            }
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    // Avalonia calls SetFocus on its window for every mouse button down (WindowImpl.AppWndProc,
    // ShouldTakeFocusOnClick), which WPF's capsule never did. A background process's SetFocus changes
    // only its own thread's focus and active window, not the foreground window or the foreground
    // thread's keyboard focus. The probe sends a click to the (hidden, so not laid out: no button is
    // hit) capsule and asserts the foreground is unchanged; its own thread's focus and active window
    // before and after are reported, not asserted. The click on a shown capsule is the user's check
    // (实机验收清单第 5 项).
    static void ClickFocusProbe(Overlay overlay, nint capsule, Report report)
    {
        nint foreground = GetForegroundWindow(), focus = GetFocus(), active = GetActiveWindow();
        nint point = (nint)((29 << 16) | 70);
        SendMessage(capsule, WM_LBUTTONDOWN, 1, point);
        SendMessage(capsule, WM_LBUTTONUP, 0, point);
        report.Info["click.capsule"] = capsule.ToString("X");
        report.Info["click.focus"] = $"{focus:X} -> {GetFocus():X}";
        report.Info["click.active"] = $"{active:X} -> {GetActiveWindow():X}";
        report.Check(GetForegroundWindow() == foreground && !overlay.IsVisible && Hidden(capsule),
            "a click message on the capsule leaves the foreground window unchanged (own-thread focus reported in info)");
    }

    // Risk 1 of the plan: a WndProc hook runs before Avalonia's own handling. A hook that handles WM_CLOSE
    // keeps it from Avalonia (no Closing); without the hook Avalonia handles it.
    static void HookOrderCheck(Report report)
    {
        var probe = new Window { Width = 120, Height = 80 };
        int closing = 0;
        probe.Closing += (_, _) => closing++;
        static nint Consume(nint window, uint message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == WM_CLOSE) handled = true;
            return 0;
        }
        nint handle = Hwnd(probe);
        Win32Properties.AddWndProcHookCallback(probe, Consume);
        SendMessage(handle, WM_CLOSE, 0, 0);
        int preempted = closing;
        Win32Properties.RemoveWndProcHookCallback(probe, Consume);
        SendMessage(handle, WM_CLOSE, 0, 0);
        report.Check(preempted == 0 && closing == 1, $"a WndProc hook runs before Avalonia's own handling (handled WM_CLOSE: {preempted} closing, unhandled: {closing})");
    }

    // The main window frame on Windows (UseWindowsFrame), hidden: BorderOnly styles, the resize border
    // Windows hit-tests around the extended client area, and the app icon.
    static void MainWindowChecks(App app, string root, Report report)
    {
        var state = new AppState(Path.Combine(root, "main"), app.Themes, new Settings())
        {
            Platform = PlatformKind.Windows, WindowIcon = WindowsPlatform.Create(null).WindowIcon, Keys = new MemoryKeys(),
            Microphones = () => [], LevelSource = _ => throw new NotSupportedException("No settings page in the window checks."),
            SaveSettings = (_, _) => throw new NotSupportedException("The window checks never save settings."),
        };
        state.Load();
        var main = new MainWindow(state);
        try
        {
            var screen = main.Screens.Primary;
            double expectedHeight = screen is null ? 750 : Math.Max(685, Math.Min(750, screen.WorkingArea.Height / screen.Scaling - 30));
            report.Info["main.size"] = new { main.Width, main.Height, main.MinWidth, main.MinHeight, expectedHeight };
            report.Check(main.Width == 1080 && main.Height == expectedHeight && main.MinWidth == 988 && main.MinHeight == 685,
                "main window: default 1080x750 fits the work area, retaining minimum 988x685 DIP");
            nint m = Hwnd(main);
            uint style = Style(m);
            report.Info["main.style"] = style.ToString("X8");
            report.Check((style & WS_THICKFRAME) != 0 && (style & WS_CAPTION) != WS_CAPTION && (style & WS_SYSMENU) == 0 && Hidden(m),
                "main window: BorderOnly keeps the system resize frame without the system caption or its buttons");
            report.Check(SendMessage(m, WM_GETICON, 1, 0) != 0 && SendMessage(m, WM_GETICON, 0, 0) != 0, "main window: the app icon for the window and the taskbar");
            SetWindowPos(m, 0, 100, 100, 1080, 750, SWP_NOZORDER | SWP_NOACTIVATE);
            GetWindowRect(m, out var rect);
            nint Hit(int x, int y) => SendMessage(m, WM_NCHITTEST, 0, (nint)((y & 0xFFFF) << 16 | (x & 0xFFFF)));
            int middleY = (rect.Top + rect.Bottom) / 2;
            var hits = new[] { Hit(rect.Left + 1, rect.Top + 1), Hit(rect.Left + 1, middleY), Hit(rect.Right - 2, middleY), Hit(rect.Right - 2, rect.Bottom - 2), Hit((rect.Left + rect.Right) / 2, rect.Top + 1) };
            report.Info["main.hits"] = hits.Select(h => (long)h).ToArray();
            report.Check(hits.SequenceEqual(new[] { HTTOPLEFT, HTLEFT, HTRIGHT, HTBOTTOMRIGHT, HTTOP }) && Hidden(m),
                "main window: Windows finds the resize border on every edge (WM_NCHITTEST), still hidden");
            // The rightmost pixel of the main page scrollbar is 8 DIP inside the client edge.
            GetClientRect(m, out var client);
            var origin = main.PointToScreen(default);
            int scrollbarRight = origin.X + client.Right - (int)Math.Round(8 * main.RenderScaling);
            report.Check(Hit(scrollbarRight - 1, middleY) == HTCLIENT,
                "main window: the entire page scrollbar stays outside the native resize border");
        }
        finally { state.Exiting = true; main.Close(); }
    }
}
