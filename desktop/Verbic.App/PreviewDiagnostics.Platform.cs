using System.IO;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using static Avalonia.Controls.Win32Properties;

namespace Verbic;

// What the head's previews render and expect for its platform (docs/architecture-convergence.md, mac 适配差异清单,
// and the Windows items of docs/convergence-check-reconciliation.md): the platform the windows present, the
// tray and window icons, whether a permission guide exists, how the UI font list resolves and how the
// capsule and card convert screen coordinates.
internal sealed record PreviewPlatform
{
    public required PlatformKind Kind { get; init; }
    public required TrayIconImage TrayIcon { get; init; }
    public Func<Stream>? WindowIcon { get; init; }
    // Null permission probe (Windows): the guide's targets are not rendered and the settings page has no
    // permission section (负责人取舍第 4 条).
    public required bool PermissionGuide { get; init; }
    // The head's UI font list (UiFonts.Configure) and what the "Verbic 琢言，" probe must resolve to.
    public required string Fonts { get; init; }
    public required Func<IReadOnlyList<PreviewDiagnostics.FontRun>, bool> FontsResolve { get; init; }
    public required string FontCheck { get; init; }
    // FloatingWindowPorts.ScreenScaling of the head's capsule and card.
    public required bool ScreenScaling { get; init; }
}

internal static partial class PreviewDiagnostics
{
    static PreviewPlatform preview = null!;
    static bool Windows => preview.Kind == PlatformKind.Windows;

    static IEnumerable<PreviewTarget> TrayTargets(NativeMenu menu)
    {
        if (!Windows) yield break;

        // Win32 presents the NativeMenu as a MenuFlyoutPresenter with generated rows. Use the
        // same styles and menu data offscreen, without creating the Win32 popup.
        yield return new("tray-menu", () =>
        {
            var presenter = NativePresenter(menu);
            return new Window { SizeToContent = SizeToContent.WidthAndHeight, Content = presenter };
        }, (window, check) =>
        {
            var presenter = (MenuFlyoutPresenter)window.Content!;
            check(presenter.Items.OfType<MenuItem>().All(row => row.Padding == new Thickness(12, 8)),
                "tray menu: generated rows have the same insets as the other app menus");
            var separators = presenter.Items.OfType<Separator>().ToArray();
            check(separators.Length == menu.Items.OfType<NativeMenuItemSeparator>().Count()
                && separators.All(s => s.Margin == new Thickness(12, 4) && s.Bounds.Height > 0 && UsesToken(s.Background, window, "Line")),
                "tray menu: every native group separator has spacing and a visible theme line");
        });
    }

    // Each language, after the targets' own checks: the paired settings texts (each text and tooltip
    // compared with the pack, not L10n.Get, so a silent fallback cannot pass).
    static void PlatformLanguageChecks(string name, Window window, string culture, Action<bool, string> check)
    {
        var pack = L10n.Languages.Single(l => l.Culture == culture).Messages;
        bool windows = Windows;
        if (name == "settings-microphone-disconnected")
        {
            var disconnected=Find<ComboBox>(window,"Microphones").SelectedItem as MicrophoneChoice;
            check(disconnected is {Available:false} && disconnected.Name == pack["ShortcutWindow.SelectedDisconnected"].Text,
                culture+": disconnected device placeholder follows the interface language");
            return;
        }
        if (name == "T4")
        {
            string keyDescKey = windows ? "Transcription.KeyGuideDescriptionWindows" : "Transcription.KeyGuideDescriptionMac";
            string step2Key = windows ? "Transcription.KeyStep2HintWindows" : "Transcription.KeyStep2HintMac";
            check(Find<TextBlock>(window, "KeyGuideDescription").Text == pack[keyDescKey].Text
                && Find<TextBlock>(window, "KeyStep2Hint").Text == pack[step2Key].Text,
                $"{culture}/T4: API key onboarding guide uses platform-paired credential storage wording");
            return;
        }
        if (name != "settings") return;
        check(Find<TextBlock>(window, windows ? "KeyStorageHint" : "MacKeyStorageHint").Text == pack[windows ? "ShortcutWindow.KeyStorageHint" : "Mac.KeyStorageHint"].Text
            && !Find<TextBlock>(window, windows ? "MacKeyStorageHint" : "KeyStorageHint").IsVisible
            && Find<Control>(window, "PermissionDetails").IsVisible == !windows,
            culture + ": platform credential text and permission visibility");
        check(Find<TextBlock>(window, windows ? "LoginStartupHint" : "MacLoginStartupHint").Text == pack[windows ? "Settings.LoginStartupHint" : "Mac.LoginStartupHint"].Text
            && !Find<TextBlock>(window, windows ? "MacLoginStartupHint" : "LoginStartupHint").IsVisible
            && ControlAutomationPeer.CreatePeerForElement(Find<CheckBox>(window, "LoginStartupToggle")).GetName() == pack["Settings.LoginStartup"].Text,
            culture + ": login startup uses platform wording and a localized accessible switch name");
        var choices=(IEnumerable<MicrophoneChoice>)Find<ComboBox>(window,"Microphones").ItemsSource!;
        check(choices.Single(c=>c.Id is null).Name == L10n.Format("Microphone.DefaultDevice","MacBook Pro Microphone"),
            culture+": system default device label follows the interface language");
        // The two tooltips are plain strings, which Avalonia reports as the screen reader's help text
        // (ControlAutomationPeer); a control as tooltip would leave the help text empty.
        string streamingKey = Windows ? "Settings.StreamingOutputHint" : "Mac.StreamingOutputHint", appearanceKey = Windows ? "Settings.AppearanceHint" : "Mac.AppearanceHint";
        string? HelpText(string name) => ControlAutomationPeer.CreatePeerForElement(Find<Control>(window, name)).GetHelpText();
        check(HelpText("StreamingOutput") == pack[streamingKey].Text && ToolTip.GetTip(Find<Control>(window, "StreamingOutput")) as string == pack[streamingKey].Text
            && HelpText("Appearance") == pack[appearanceKey].Text && ToolTip.GetTip(Find<Control>(window, "Appearance")) as string == pack[appearanceKey].Text,
            $"{culture}/settings: streaming output and appearance tooltips are the screen reader's help text ({streamingKey}, {appearanceKey})");
    }

    // Each language and theme: the main window frame at the default (1080x750) and minimum (988x685) sizes.
    // Windows checks the custom caption buttons (minimise, maximise/restore, close), spacing, accessible labels and hover feedback.
    static void PlatformFrameChecks(string name, MainWindow main, string culture, string theme, Action<bool, string> check)
    {
        string label = $"{culture}/{theme}/{name}";
        var controls = Find<StackPanel>(main, "WindowControls");
        var line = Find<Border>(main, "WindowsFrameLine");
        var sidebar = Find<Border>(main, "Sidebar");
        double expectedWidth = name == "T1-minimum" ? 988 : 1080;
        double expectedHeight = name == "T1-minimum" ? 685 : 750;
        check(main.ClientSize.Width == expectedWidth && main.ClientSize.Height == expectedHeight
            && main.MinWidth == 988 && main.MinHeight == 685 && sidebar.Bounds.Width == 196,
            $"{label}: {expectedWidth}x{expectedHeight} DIP window with 196 DIP sidebar");
        var navButtons = new[] { "HomeNav", "DictionaryNav", "PerformanceNav", "SettingsNav" }.Select(n => Find<Button>(main, n)).ToArray();
        var navBars = navButtons.Select(b => b.GetVisualDescendants().OfType<Border>().Single(x => x.Classes.Contains("navBar"))).ToArray();
        var navIcons = navButtons.Select(b => b.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(p => p.Classes.Contains("icon"))).ToArray();
        double iconX = navIcons[0].TranslatePoint(default, main)!.Value.X;
        check(navIcons.All(i => Math.Abs(i.TranslatePoint(default, main)!.Value.X - iconX) < 0.5),
            $"{label}: selected and unselected navigation icons stay horizontally aligned");
        if (!Windows)
        {
            check(navBars.All(b => !b.IsVisible)
                && !controls.IsVisible && !Find<Grid>(main, "WindowsCaption").IsVisible && !line.IsVisible && main.WindowDecorations == WindowDecorations.Full,
                label + ": system title bar without custom window buttons, frame line or Windows nav indicator");
            return;
        }
        check(main.Classes.Contains("windowsFrame") && navBars[0].IsEffectivelyVisible
            && navBars[0].Bounds.Width == 3 && navBars[0].Bounds.Height == 16 && UsesToken(navBars[0].Background, main, "Accent")
            && navBars.Skip(1).All(b => !b.IsVisible),
            label + ": Windows frame shows a 3x16 Accent vertical indicator on the selected navigation item only");
        check(line.IsVisible && line.BorderThickness == new Thickness(1) && UsesToken(line.BorderBrush, main, "Line") && !line.IsHitTestVisible
            && line.Bounds.Size == main.ClientSize, label + ": 1 px frame line in the Line colour around the window");
        var minimize = Find<Button>(main, "MinimizeButton");
        var maximize = Find<Button>(main, "MaximizeButton");
        var close = Find<Button>(main, "CloseButton");
        var position = close.TranslatePoint(default, main)!.Value;
        var maxPos = maximize.TranslatePoint(default, main)!.Value;
        var left = minimize.TranslatePoint(default, main)!.Value;
        check(controls.IsVisible && position.Y >= 8 && main.ClientSize.Width - position.X - close.Bounds.Width >= 12
            && close.Bounds.Width == 36 && close.Bounds.Height == 32 && maximize.Bounds.Size == close.Bounds.Size && minimize.Bounds.Size == close.Bounds.Size
            && maxPos.X - left.X - minimize.Bounds.Width >= 4 && position.X - maxPos.X - maximize.Bounds.Width >= 4,
            $"{label}: {main.ClientSize.Width} DIP wide, three caption buttons are 36x32 with 8/12 outer and 4 inner spacing (close at {position})");
        check(ToolTip.GetTip(minimize) as string == L10n.Get("MainWindow.Minimize") && AutomationProperties.GetName(minimize) == L10n.Get("MainWindow.Minimize")
            && ToolTip.GetTip(maximize) as string == L10n.Get("MainWindow.Maximize") && AutomationProperties.GetName(maximize) == L10n.Get("MainWindow.Maximize")
            && ToolTip.GetTip(close) as string == L10n.Get("MainWindow.CloseToTray") && AutomationProperties.GetName(close) == L10n.Get("MainWindow.Close"),
            label + ": minimise, maximise and close-to-tray tooltips and accessible names follow the language");
        var feedback = close.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Feedback");
        main.MouseMove(Center(close, main));
        Pump();
        double hover = feedback.Opacity;
        main.MouseMove(new Point(1, 1));
        Pump();
        check(hover > 0 && feedback.Opacity == 0, $"{label}: close button hover feedback is visible ({hover}) and clears");
    }

    // Once, after the captures: the frame, icons, tray click, fonts and the floating placement maths.
    static void PlatformChecks(Func<string, Window> window, TrayMenu tray, Action<bool, string> check)
    {
        var main = (MainWindow)window("T1");
        if (Windows)
        {
            // Avalonia's Win32 hit test while the client area is extended (WindowImpl.HitTestVisual): the
            // topmost hit-testable visual's NonClientHitTestResult. Caption moves the window; Client clicks.
            Win32HitTestValue At(Point point) => main.GetVisualAt(point, v => v is not IInputElement e || e.IsHitTestVisible && e.IsEffectivelyVisible) is { } visual
                ? GetNonClientHitTestResult(visual) : Win32HitTestValue.Nowhere;
            var close = Find<Button>(main, "CloseButton");
            var maximize = Find<Button>(main, "MaximizeButton");
            var minimize = Find<Button>(main, "MinimizeButton");
            var nav = Find<Button>(main, "HomeNav");
            var caption = Find<Border>(main, "CaptionDrag");
            double width = main.ClientSize.Width;
            check(main.WindowDecorations == WindowDecorations.BorderOnly && main.ExtendClientAreaToDecorationsHint && caption.Bounds.Height == 48
                && caption.Bounds.Width == width - 128,
                "Windows frame: BorderOnly with the client area extended and a 48 DIP caption across the window but the 3 buttons");
            check(At(new Point(400, 24)) == Win32HitTestValue.Caption && At(new Point(100, 4)) == Win32HitTestValue.Caption
                && At(new Point(width - 140, 47)) == Win32HitTestValue.Caption
                && At(Center(close, main)) == Win32HitTestValue.Client && At(Center(maximize, main)) == Win32HitTestValue.Client
                && At(Center(minimize, main)) == Win32HitTestValue.Client
                && At(Center(nav, main)) == Win32HitTestValue.Client && At(new Point(400, 49)) == Win32HitTestValue.Client,
                "Windows frame: the caption drags the window, the window buttons, navigation and content stay clickable");
            main.WindowState = WindowState.Maximized; Pump();
            bool restoreLabel = AutomationProperties.GetName(maximize) == L10n.Get("MainWindow.Restore") && ToolTip.GetTip(maximize) as string == L10n.Get("MainWindow.Restore");
            main.WindowState = WindowState.Normal; Pump();
            check(restoreLabel && AutomationProperties.GetName(maximize) == L10n.Get("MainWindow.Maximize"),
                "Windows frame: maximise button switches its label between Maximise and Restore");
            check(main.Icon is not null && GetWindowCornerPreference(main) == WindowCornerPreference.Round,
                "Windows frame: the main window has the app icon and asks for Windows 11 rounded corners");
        }
        else
            check(main.Icon is null && GetWindowCornerPreference(main) == WindowCornerPreference.Default,
                "macOS frame: no window icon or Windows corner preference");

        // TrayIcon raises Clicked for a left click (Win32 TrayIconImpl); raise it as the platform would.
        bool opened = false;
        tray.OpenRequested += () => opened = true;
        var clicked = typeof(TrayIcon).GetField("Clicked", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(tray.Icon) as EventHandler;
        clicked?.Invoke(tray.Icon, EventArgs.Empty);
        bool template = MacOSProperties.GetIsTemplateIcon(tray.Icon);
        if (Windows)
            check(opened && !template && !preview.TrayIcon.IsTemplate, "tray: a left click on the (not template) icon opens the main window");
        else
            check(!opened && template, "menu bar: the template icon only opens the menu");

        var result = (ResultWindow)window("result");
        check(UiFonts.Families == preview.Fonts && main.FontFamily == UiFonts.Family && result.FontFamily == UiFonts.Family,
            $"main window and result card use the head's UI font list ({preview.Fonts})");

        TrayFollowChecks(check);
        RevealChecks(check);
        PlacementChecks(check);
    }

    // "Last result" follows the app state without the menu opening (Avalonia's Win32 tray never raises
    // NativeMenu.Opening): a recording that finishes or starts, a removed history entry, a restore.
    // Nothing here raises Opening, so it fails if TrayMenu stops following the state.
    static void TrayFollowChecks(Action<bool, string> check)
    {
        var fixture = NewFixture();
        var state = fixture.State;
        bool hasResult = false;
        using var menu = new TrayMenu(Application.Current!, preview.TrayIcon, () => hasResult, null, state);
        var item = (NativeMenuItem)menu.Menu.Items[5];
        bool startsDisabled = !item.IsEnabled;
        hasResult = true; state.BeginDataTransfer(); state.EndDataTransfer();
        bool activity = item.IsEnabled;
        hasResult = false; var id = state.History.Begin(); state.History.Complete(id, "Tray follow test");
        bool history = !item.IsEnabled;
        hasResult = true; state.ReloadRestoredData();
        bool restored = item.IsEnabled;
        check(startsDisabled && activity && history && restored,
            $"tray menu: the last result item follows activity, history and restore changes without the menu opening ({startsDisabled}, {activity}, {history}, {restored})");
        L10n.SetLanguage("zh-Hans");
    }

    // Opening the main window again (App.OpenMain → MainWindow.Reveal, and the page focus on show):
    // Windows restores a maximised window and, as WPF, starts the home page at the top with the
    // heading focused; macOS keeps a maximised window and only restores a minimised one.
    static void RevealChecks(Action<bool, string> check)
    {
        var fixture = NewFixture();
        var main = new MainWindow(fixture.State);
        try
        {
            main.Show();
            Pump();
            var scroll = main.HistoryPage.HistoryList.GetVisualDescendants().OfType<ScrollViewer>().First();
            main.WindowState = WindowState.Maximized;
            main.Reveal();
            var revealed = main.WindowState;
            main.WindowState = WindowState.Minimized;
            main.Reveal();
            var restored = main.WindowState;
            scroll.Offset = new Vector(0, 200);
            main.Hide();
            main.Show();
            Pump();
            var heading = Find<TextBlock>(main, "Heading");
            if (Windows)
                check(revealed == WindowState.Normal && restored == WindowState.Normal && scroll.Offset.Y == 0 && heading.IsFocused,
                    $"main window: opening again restores a maximised window and starts the home page at the top with the heading focused (offset {scroll.Offset.Y})");
            else
                check(revealed == WindowState.Maximized && restored == WindowState.Normal && !heading.IsFocused,
                    "main window: opening again restores only a minimised window and leaves focus and scrolling alone");
            // WPF: the heading is never a tab stop (Windows focuses it from code only). Tab from where
            // the window put focus round the whole cycle.
            var stops = new List<IInputElement?>();
            for (int i = 0; i < 100; i++)
            {
                main.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
                Pump();
                var focused = main.FocusManager?.GetFocusedElement();
                if (stops.Contains(focused)) break;
                stops.Add(focused);
            }
            check(stops.Count >= 5 && stops.All(s => s is not null) && !stops.Contains(heading) && heading.Focusable == Windows,
                $"main window: Tab cycles through {stops.Count} stops and never stops on the heading" + (Windows ? ", which code still focuses" : ""));
            if (Windows)
            {
                // The first show: centred in the work area of the display under the pointer (headless: one display).
                var fresh = new MainWindow(fixture.State);
                var display = FloatingDisplay.Of(fresh.Screens.Primary)!.Value;
                fresh.PlaceOnDisplayAt(new PixelPoint(display.Bounds.X + 10, display.Bounds.Y + 10));
                check(fresh.Placed && fresh.WindowStartupLocation == WindowStartupLocation.Manual
                    && fresh.Position == FloatingPlacement.Centered(display.WorkingArea, display.Scaling, new Size(fresh.Width, fresh.Height)),
                    $"main window: the first show is centred in the work area of the display under the pointer ({fresh.Position})");
                fixture.State.Exiting = true;
                fresh.Close();
            }
        }
        finally { fixture.State.Exiting = true; main.Close(); }
    }

    // zh-Hans, both themes: the hovered close button of the Windows caption for the reviewers' images.
    static void PlatformInteractionStates(Func<string, Window> window, Action<bool, string> check, Action<Window, string, string> capture)
    {
        if (!Windows) return;
        var app = (App)Application.Current!;
        L10n.SetLanguage("zh-Hans");
        var main = (MainWindow)window("T1");
        var close = Find<Button>(main, "CloseButton");
        foreach (var (mode, themeName) in Themes)
        {
            app.Themes.Apply(mode);
            main.MouseMove(Center(close, main));
            Pump();
            check(close.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Feedback").Opacity == 0.07, themeName + ": close button hover feedback is 0.07");
            capture(main, "T1", "states/zh-Hans-home-close-hover-" + themeName + "@2x.png");
            main.MouseMove(new Point(1, 1));
            Pump();
        }
    }

    // W-3: the capsule and the card on simulated displays (FloatingPlacement), with the head's scaling
    // mode. The primary display is 1920x1080 at 1.0 with a 40 px taskbar; a 2880x1600 display at 1.5 sits
    // to its left (negative coordinates); a 2.0 display sits to its right.
    static void PlacementChecks(Action<bool, string> check)
    {
        var primary = new FloatingDisplay(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1.0);
        var left = new FloatingDisplay(new PixelRect(-2880, 0, 2880, 1600), new PixelRect(-2880, 0, 2880, 1560), 1.5);
        var right = new FloatingDisplay(new PixelRect(1920, -200, 2560, 1440), new PixelRect(1920, -200, 2560, 1400), 2.0);
        FloatingDisplay[] displays = [primary, left, right];
        FloatingDisplay? At(PixelPoint point) => displays.Cast<FloatingDisplay?>().FirstOrDefault(d => d!.Value.Bounds.Contains(point));
        var ports = new FloatingWindowPorts(_ => { }, () => null, preview.ScreenScaling);
        // The window's DesktopScaling while it still sits on the primary display.
        const double desktop = 1.0;
        var card = new Size(424, 202);
        string mode = preview.ScreenScaling ? "the target display's own scaling" : "the window's desktop scaling";

        string? key = null;
        var target = FloatingPlacement.Follow(ref key, new PixelPoint(-1000, 700), At, primary, force: false);
        double s = target is { } t ? FloatingPlacement.Scale(ports, t, desktop) : 0;
        var position = target is { } d ? FloatingPlacement.Card(d.WorkingArea, s, card) : default;
        double expectedScale = preview.ScreenScaling ? 1.5 : desktop;
        // Compare the visible card bottom, including its transparent shadow margin.
        double x = -2880 / expectedScale + (2880 / expectedScale - 424) / 2, y = 1560 / expectedScale - 26 - 202 + 24;
        check(target == left && s == expectedScale && position == new PixelPoint((int)Math.Round(x * expectedScale), (int)Math.Round(y * expectedScale)),
            $"card placement: follows the display under the pointer and converts with {mode} ({position} at {s})");
        var streaming = FloatingPlacement.Card(left.WorkingArea, s, card, lift: 58);
        check(position.Y - streaming.Y == (int)Math.Round(y * s) - (int)Math.Round((y - 58) * s) && streaming.X == position.X,
            $"card placement: a streaming card sits 58 DIP higher ({streaming})");
        check(FloatingPlacement.Follow(ref key, new PixelPoint(-10, 10), At, primary, force: false) is null
            && FloatingPlacement.Follow(ref key, new PixelPoint(-10, 10), At, primary, force: true) == left,
            "card placement: the same display is not placed again unless forced");
        check(FloatingPlacement.Follow(ref key, new PixelPoint(3000, 0), At, primary, force: false) == right
            && FloatingPlacement.Follow(ref key, null, At, primary, force: false) == primary
            && FloatingPlacement.Follow(ref key, new PixelPoint(9000, 9000), At, primary, force: false) is null,
            "card placement: another display moves the card; without a pointer, or outside every display, it uses the primary display");
        double r = FloatingPlacement.Scale(ports, right, desktop);
        var high = FloatingPlacement.Card(right.WorkingArea, r, card);
        double rx = 1920 / r + (2560 / r - 424) / 2, ry = -200 / r + 1400 / r - 26 - 202 + 24;
        check(r == (preview.ScreenScaling ? 2.0 : desktop) && high == new PixelPoint((int)Math.Round(rx * r), (int)Math.Round(ry * r)),
            $"card placement: a {right.Scaling}x display above the primary one ({high} at {r})");

        // The card's client size in pixels on the 1.5x display it moved to: its own scaling, not the 1.0
        // it was created with (FloatingWindow.Apply restores this size on Windows).
        var pixels = FloatingPlacement.ClientPixels(card, FloatingPlacement.Scale(ports, left, desktop));
        check(preview.ScreenScaling ? pixels == new PixelSize(636, 303) : pixels == new PixelSize(424, 202),
            $"card size: {pixels.Width}x{pixels.Height} pixels on the 1.5x display, converted with {mode}");
        var main = FloatingPlacement.Centered(left.WorkingArea, 1.5, new Size(1080, 750));
        check(main == new PixelPoint(-2880 + (int)Math.Round((2880 - 1620) / 2.0), (int)Math.Round((1560 - 1125) / 2.0)),
            $"main window placement: centred in a 1.5x work area ({main})");

        // The capsule on a selected display: bottom centre, 14 DIP above the work area.
        var capsule = FloatingPlacement.Capsule(primary.WorkingArea, FloatingPlacement.Scale(ports, primary, desktop), new Size(140, 58));
        var wide = FloatingPlacement.Capsule(new PixelRect(0, 0, 2560, 1400), 1.25, new Size(180, 58));
        check(capsule == new PixelPoint((1920 - 140) / 2, 1040 - 72) && wide == new PixelPoint((int)Math.Round((2560 - 225) / 2.0), 1400 - (int)Math.Round(72 * 1.25)),
            $"capsule placement: bottom centre of the selected work area, 14 DIP up, converted with its scaling ({capsule}, {wide})");
    }
}
