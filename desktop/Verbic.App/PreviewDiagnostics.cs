using System.IO;
using SkiaSharp;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Verbic;

// --render-previews <folder> [--target <name>]...: renders the selected windows through
// Avalonia.Headless + Skia for each language, theme and scale, then writes
// localization-checks.json. No desktop window, menu-bar item, settings, credentials,
// microphone, clipboard or real keyboard/mouse input is touched.
internal static partial class PreviewDiagnostics
{
    // One entry per window or page state. Create builds the window with test data only.
    // Prepare runs after each language switch and before the captures, to re-enter states
    // whose text comes from an action (errors, confirmations, running tests). Verify adds
    // checks after it. Token names the theme brush of the window's surface: the window
    // background, or the "Chrome" border of the transparent custom-chrome dialogs.
    internal sealed record PreviewTarget(string Name, Func<Window> Create, Action<Window, Action<bool, string>>? Verify = null,
        Action<Window>? Prepare = null, string Token = "Paper");

    // Full header matrix: long shortcut and context segment, both window sizes, all
    // states. The common capture loop supplies all languages, themes and scales.
    static IEnumerable<PreviewTarget> HeaderStatusTargets()
    {
        foreach (bool minimum in new[] { false, true })
        foreach (string status in new[] { "ready", "connecting", "missing-key", "failed", "permissions" })
        {
            if (status == "permissions" && !preview.PermissionGuide) continue;
            var fixture = NewFixture(savedKey: status == "missing-key" ? null : "sample-key",
                permissions: status == "permissions" ? new FakePermissions(PermissionState.Missing, PermissionState.Granted, PermissionState.Granted) : null);
            fixture.State.ConnectionState = status switch
            {
                "connecting" => StandbyState.Connecting,
                "missing-key" => StandbyState.Unconfigured,
                "failed" => StandbyState.Failed,
                _ => StandbyState.Configured,
            };
            UseSettings(fixture, s => s with { Shortcut = "CtrlAltSpace", ContextEnhancement = true });
            yield return new("header-" + status + (minimum ? "-minimum" : "-default"),
                () => new MainWindow(fixture.State) { Width = minimum ? 988 : 1080, Height = minimum ? 685 : 750 },
                (w, check) =>
                {
                    var statusButton = Find<Button>(w, "StatusButton");
                    var modeButton = Find<Button>(w, "ModeButton");
                    var heading = Find<TextBlock>(w, "Heading");
                    check(Find<TextBlock>(w, "ModeLabel").Text == L10n.Format("Recognition.ModeWithContext", L10n.Get("Recognition.BatchPolished")),
                        $"header {status}: mode and context share one localized label");
                    double gap = statusButton.TranslatePoint(default, w)!.Value.X
                        - heading.TranslatePoint(new Point(heading.Bounds.Width, 0), w)!.Value.X;
                    check(gap >= 12, $"header {status}: title retains 12 DIP clearance, actual {gap:0.#}");
                    check(statusButton.Bounds.Height == 34 && modeButton.Bounds.Height == 34,
                        $"header {status}: paired controls stay at 34 DIP");
                    bool actionable = status is "missing-key" or "permissions";
                    check(statusButton.Focusable == actionable && KeyboardNavigation.GetIsTabStop(statusButton) == actionable,
                        $"header {status}: only actionable states enter keyboard navigation");
                    check(statusButton.Cursor?.ToString() == (actionable ? "Hand" : "Arrow")
                        && !string.IsNullOrEmpty(ToolTip.GetTip(statusButton) as string)
                        && !string.IsNullOrEmpty(Avalonia.Automation.AutomationProperties.GetName(statusButton)),
                        $"header {status}: cursor, tooltip and accessible name retain their semantics");
                    var feedback = statusButton.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Feedback");
                    w.MouseMove(Center(statusButton, w)); Pump();
                    check(Math.Abs(feedback.Opacity - (actionable ? 0.06 : 0)) < 0.001,
                        $"header {status}: only actionable states have hover feedback");
                    w.MouseDown(Center(statusButton, w), MouseButton.Left); Pump();
                    check(Math.Abs(feedback.Opacity - (actionable ? 0.12 : 0)) < 0.001,
                        $"header {status}: only actionable states have pressed feedback");
                    w.MouseMove(new Point(210, 180));
                    w.MouseUp(new Point(210, 180), MouseButton.Left); Pump();
                });
        }
    }

    static IEnumerable<PreviewTarget> ScrollbarTargets()
    {
        foreach (string state in new[] { "settings-middle", "settings-bottom", "help", "performance", "history", "dictionary" })
        {
            var fixture = NewFixture();
            if (state == "dictionary")
                fixture.State.Vocabulary.Add(Enumerable.Range(1, 150).Select(i => $"Meeting term {i:000}"));
            if (state == "history")
                for (int i = 1; i <= 30; i++)
                    fixture.State.History.Complete(fixture.State.History.Begin(), $"Meeting notes {i:00}");
            if (state == "performance")
            {
                var snapshot = PerformanceFixture(mixed: true);
                fixture.State.ReadPerformance = _ => Task.FromResult(snapshot);
            }

            ScrollViewer Viewer(MainWindow w) => state switch
            {
                "help" => w.HelpPage.HelpScroll,
                "performance" => w.PerformancePage.PerformanceScroll,
                "history" => w.HistoryPage.HistoryList.GetVisualDescendants().OfType<ScrollViewer>().Single(),
                "dictionary" => w.DictionaryPage.WordList.GetVisualDescendants().OfType<ScrollViewer>().Single(),
                _ => w.SettingsPage.SettingsScroll,
            };

            yield return new("scrollbar-" + state, () =>
            {
                var w = new MainWindow(fixture.State);
                w.Width = w.MinWidth;
                w.Height = w.MinHeight;
                switch (state)
                {
                    case "help": w.ShowHelp(); break;
                    case "performance": w.ShowPerformance(); break;
                    case "dictionary": w.ShowDictionary(); break;
                    case "history": w.ShowTranscription(); break;
                    default: w.ShowSettings(); break;
                }
                return w;
            }, (window, check) =>
            {
                var scroll = Viewer((MainWindow)window);
                var bar = scroll.GetVisualDescendants().OfType<ScrollBar>().Single(b => b.Orientation == Avalonia.Layout.Orientation.Vertical);
                check(bar.IsEffectivelyVisible && bar.Opacity == 1 && bar.Maximum > 0 && scroll.IsPointerOver,
                    state + ": the pointer in the page gutter reveals the scrollbar");
                if (state != "settings-middle") return;
                var thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
                var center = Center(thumb, window);
                var gutter = center - new Vector(8, 0);
                double before = scroll.Offset.Y;
                window.MouseWheel(gutter, new Vector(0, -1)); Pump();
                check(scroll.Offset.Y > before, "settings: mouse wheel in the gutter scrolls the page");
                center = Center(thumb, window);
                before = scroll.Offset.Y;
                window.MouseDown(center, MouseButton.Left);
                window.MouseMove(center + new Vector(0, 24));
                window.MouseUp(center + new Vector(0, 24), MouseButton.Left); Pump();
                check(scroll.Offset.Y > before, "settings: dragging the thumb moves the page");
            }, window =>
            {
                var scroll = Viewer((MainWindow)window);
                scroll.Offset = scroll.ScrollBarMaximum * (state == "settings-bottom" ? 1 : 0.5);
                var gutter = scroll.TranslatePoint(new Point(scroll.Bounds.Width - 12, scroll.Bounds.Height / 2), window)!.Value;
                window.MouseMove(gutter);
            });
        }
    }

    static readonly Dictionary<Window, MainWindow> dialogOwners = new();

    static IEnumerable<PreviewTarget> Targets(NativeMenu trayMenu)
    {
        var fnTargets = new List<PreviewTarget>();
        if (OperatingSystem.IsMacOS())
        {
            var fnHome = NewFixture(Data.Empty);
            UseSettings(fnHome, s => s with { Shortcut = ShortcutBinding.FromKeys([ShortcutBinding.Fn, 0xA5]).Encoded });
            fnTargets.Add(Page("fn-option-transcription", fnHome, w => w.ShowTranscription()));
            var fnSettings = NewFixture();
            UseSettings(fnSettings, s => s with { Shortcut = ShortcutBinding.FromKeys([ShortcutBinding.Fn, 0xA5]).Encoded });
            fnTargets.Add(Page("fn-option-settings", fnSettings, w => w.ShowSettings()));
            foreach (string kind in new[] { "fn-alone", "single-key" })
            {
                var invalid = NewFixture();
                fnTargets.Add(Page(kind + "-error", invalid, w =>
                {
                    w.ShowSettings(); w.SettingsPage.Capture_Click(null, new RoutedEventArgs());
                    invalid.Shortcuts.Completed?.Invoke(null, new ShortcutBinding([kind == "fn-alone" ? ShortcutBinding.Fn : 0x41]).Error);
                }, minimum: true));
            }
        }
        var home=NewFixture(); UseSettings(home, s => s with { ContextEnhancement = true });
        var homeMinimum=NewFixture(); UseSettings(homeMinimum, s => s with { ContextEnhancement = true });
        var modePopover=NewFixture(); UseSettings(modePopover, s => s with { ContextEnhancement = true });
        PreviewTarget Page(string name, Fixture fixture, Action<MainWindow>? prepare=null, bool minimum=false)
            =>new(name,()=> { var w=new MainWindow(fixture.State); if(minimum) {w.Width=w.MinWidth;w.Height=w.MinHeight;} return w; },
                (w,check)=>check(w.Title==L10n.Get("MainWindow.Title"),name+": title refreshes"),prepare is null?null:w=>prepare((MainWindow)w));
        void Hover(MainWindow w, bool failed=false)
        {
            w.ShowTranscription(); Pump();
            var row=w.HistoryPage.Rows.First(r=>failed?r.CanRetry:r.Completed);
            w.HistoryPage.HistoryList.ScrollIntoView(row); Pump();
            var button=w.HistoryPage.GetVisualDescendants().OfType<Button>().First(b=>b.Name=="RowDeleteButton" && ReferenceEquals(b.DataContext,row));
            var surface=button.GetVisualAncestors().OfType<Border>().First(b=>b.Classes.Contains("historyRow"));
            w.MouseMove(Center(surface,w)); Pump();
            if(!surface.IsPointerOver) throw new InvalidOperationException("History hover fixture did not reach its row");
        }
        var failure=NewFixture(Data.Retry);
        var unavailable=Unavailable(NewFixture()); unavailable.State.ConnectionState=StandbyState.Failed;
        var unavailableMin=Unavailable(NewFixture()); unavailableMin.State.ConnectionState=StandbyState.Failed;
        var disabled=NewFixture(Data.Empty); disabled.State.History.SetRetention(0);
        var unconfiguredHistory=NewFixture(savedKey:null);
        var singleWord = NewFixture(Data.Empty); singleWord.State.Vocabulary.Add(["Verbic"]);
        var imported = NewFixture();
        string importPath = Path.Combine(Path.GetDirectoryName(imported.SettingsPath)!, "dictionary.csv");
        File.WriteAllText(importPath, "Meeting notes\n");
        bool didImport = false;
        var added = NewFixture(Data.Empty);
        added.State.Vocabulary.Add(Enumerable.Range(0, 150).Select(i => $"Existing {i:000}"));
        var deleted = NewFixture(); bool didDelete = false;
        return
        [
            .. HeaderStatusTargets(),
            .. ScrollbarTargets(),
            .. fnTargets,
            Page("T1",home,w=>{ Hover(w); w.ShowToast(()=>L10n.Get("HistoryView.Copied")); }),
            Page("delivery-audio-warning",NewFixture(),w=>w.HistoryMessage(()=>L10n.Get("AudioDucking.RestoreFailed"))),
            Page("delivery-history-warning",NewFixture(),w=>w.HistoryMessage(()=>L10n.Get("HistoryStore.Unavailable"))),
            Page("delivery-audio-warning-minimum",NewFixture(),w=>w.HistoryMessage(()=>L10n.Get("AudioDucking.RestoreFailed")),minimum:true),
            Page("delivery-history-warning-minimum",NewFixture(),w=>w.HistoryMessage(()=>L10n.Get("HistoryStore.Unavailable")),minimum:true),
            Page("T1-minimum",homeMinimum,minimum:true),
            Page("T2",modePopover,w=>{w.ShowTranscription(); w.TranscriptionPage.ModePopup.IsOpen=true;}),
            Page("T2-busy",NewFixture(busy:true),w=>{w.ShowTranscription();w.TranscriptionPage.ModePopup.IsOpen=true;}),
            Page("T3",failure,w=> {Hover(w,true); var row=w.HistoryPage.Rows.First(r=>r.CanRetry); Press(w.HistoryPage.GetVisualDescendants().OfType<Button>().First(b=>b.Name=="RowDeleteButton" && ReferenceEquals(b.DataContext,row)));}),
            Page("T4",NewFixture(Data.Empty,savedKey:null)),
            Page("T4-minimum",NewFixture(Data.Empty,savedKey:null),minimum:true),
            Page("T4-history",unconfiguredHistory),
            Page("T4-history-minimum",NewFixture(savedKey:null),minimum:true),
            Page("T5",NewFixture(Data.Empty)),
            Page("T5-minimum",NewFixture(Data.Empty),minimum:true),
            Page("T5-history-disabled",disabled),
            Page("T6",NewFixture(Data.Retry)),
            Page("T7",unavailable),
            Page("T7-minimum",unavailableMin,minimum:true),
            Page("dictionary",NewFixture(),w=>w.ShowDictionary()),
            Page("dictionary-minimum",NewFixture(),w=>w.ShowDictionary(),minimum:true),
            Page("dictionary-selected",NewFixture(),w=>{w.ShowDictionary();w.DictionaryPage.SelectWords("DashScope","Keychain");}),
            Page("dictionary-selected-minimum",NewFixture(),w=>{w.ShowDictionary();w.DictionaryPage.SelectWords("DashScope","Keychain");},minimum:true),
            Page("dictionary-filter-empty",NewFixture(),w=>{w.ShowDictionary();w.DictionaryPage.FilterBox.Text="no-matching-term";}),
            Page("dictionary-added", added, w =>
            {
                added.State.Vocabulary.Remove("Newest");
                w.ShowDictionary(); Pump();
                w.DictionaryPage.WordList.GetVisualDescendants().OfType<ScrollViewer>().Single().ScrollToEnd(); Pump();
                w.DictionaryPage.NewWord.Text = "Newest";
                Press(w.DictionaryPage.AddWord); Pump();
            }),
            Page("dictionary-single", singleWord, w=>w.ShowDictionary()),
            Page("dictionary-imported", imported, w=> {w.ShowDictionary(); if(!didImport){w.DictionaryPage.ImportFile(importPath);didImport=true;} w.ShowToast(()=>L10n.Format("DictionaryView.ImportSummary",1,0,imported.State.Vocabulary.Words.Count));}),
            Page("dictionary-deleted", deleted, w=> {w.ShowDictionary(); if(!didDelete){deleted.State.Vocabulary.Remove("Verbic");w.DictionaryPage.Refresh();didDelete=true;} w.ShowToast(()=>L10n.Get("DictionaryView.WordDeleted"));}),
            Page("dictionary-empty",NewFixture(Data.Empty),w=>w.ShowDictionary()),
            new("dictionary-edit", () => new DictionaryWordWindow(home.State.Vocabulary, "Verbic"),
                (w, check) => check(w.Title == L10n.Get("DictionaryWordWindow.EditWord")
                    && Find<Button>(w, "SaveEdit").IsDefault && Find<Button>(w, "CancelEdit").IsCancel,
                    "dictionary-edit: title refreshes and Save/Cancel wire IsDefault/IsCancel"), Token: "Dialog"),
            // The caret's blink phase depends on timing; a blink interval longer than any run keeps it shown.
            new("dictionary-edit-error", () => { var window = new DictionaryWordWindow(home.State.Vocabulary, "Verbic"); Find<TextBox>(window, "Word").CaretBlinkInterval = TimeSpan.FromHours(1); return window; },
                (w, check) => check(Find<TextBlock>(w, "Error").Text == L10n.Get("VocabularyStore.DuplicateWord") && w.IsVisible, "dictionary-edit-error: duplicate rejected, dialog stays open"),
                w => { Find<TextBox>(w, "Word").Text = "DashScope"; ((DictionaryWordWindow)w).Save_Click(null, new RoutedEventArgs()); }, "Dialog"),
            ..SettingsTargets(),
            ..HelpTargets(),
            ..PerformanceTargets(),
            new("backup-export", () => { var window = new BackupWindow(home.State); Find<TextBox>(window, "Password").CaretBlinkInterval = TimeSpan.FromHours(1); return window; },
                (w, check) =>
                {
                    var pwd = Find<TextBox>(w, "Password");
                    var audio = Find<Border>(w, "AudioPanel");
                    var proceed = Find<Button>(w, "ProceedButton");
                    var pwdOrigin = pwd.TranslatePoint(default, w)!.Value;
                    var audioOrigin = audio.TranslatePoint(default, w)!.Value;
                    var proceedRight = proceed.TranslatePoint(new Point(proceed.Bounds.Width, 0), w)!.Value.X;
                    check(Find<TextBlock>(w, "Heading").Text == L10n.Get("BackupWindow.ExportHeading")
                        && Find<Control>(w, "PasswordLengthBadge").IsVisible
                        && Find<Button>(w, "CancelButton").IsCancel && proceed.IsDefault
                        && Math.Abs(pwdOrigin.X - audioOrigin.X) < 0.5
                        && Math.Abs((pwdOrigin.X + pwd.Bounds.Width) - (audioOrigin.X + audio.Bounds.Width)) < 0.5
                        && Math.Abs((audioOrigin.X + audio.Bounds.Width) - proceedRight) < 0.5,
                        "backup-export: heading refreshes, password length badge shows and Password/AudioPanel/ProceedButton align to exact 24px edges");
                }, w => ((BackupWindow)w).EnterPasswords("verbic-backup", "verbic-backup"), "Dialog"),
            new("backup-export-error", () => new BackupWindow(home.State),
                (w, check) => check(Find<TextBlock>(w, "Status").Text == L10n.Get("BackupWindow.PasswordMismatch"), "backup-export-error: mismatched passwords rejected without a file picker"),
                w => { var backup = (BackupWindow)w; backup.EnterPasswords("sample-password", "different-password"); backup.Proceed_Click(null, new RoutedEventArgs()); }, "Dialog"),
            new("backup-import", () => new BackupWindow(home.State, "琢言备份-20261107.verbicbackup"), Token: "Dialog"),
            new("backup-confirm", () =>
            {
                var window = new BackupWindow(home.State, "琢言备份-20261107.verbicbackup");
                // Built as BackupStore.Capture would, stamped at the previews' fixed time: Capture stamps
                // the system time and filters history by it.
                var history = home.State.History;
                window.ShowSummary(new BackupData { Version = 1, CreatedAt = Now, Settings = home.State.Config with { }, Words = home.State.Vocabulary.Words.ToArray(),
                    RetentionDays = history.RetentionDays, Entries = history.Entries.ToList(), Audio = new() }, true);
                return window;
            }, (w, check) =>
            {
                check(Find<Button>(w, "ProceedButton").Content as string == L10n.Get("BackupWindow.RestoreOverwrite"), "backup-confirm: summary refreshes");
                // S-G1 (WPF Backup:32): the backup's microphone is missing here, so the restore falls back to the default.
                check(Find<TextBlock>(w, "Notice").Text!.Contains(L10n.Get("BackupWindow.MissingMicrophone")), "backup-confirm: the notice says the missing microphone falls back to the default");
            }, Token: "Dialog"),
            new("backup-done", () =>
            {
                var window = new BackupWindow(home.State);
                window.Complete(() => L10n.Get("BackupWindow.Saved") + "/Users/test/Documents/Verbic-backup-20261107-101500.verbicbackup");
                return window;
            }, (w, check) => check(Find<Button>(w, "CancelButton").Content as string == L10n.Get("BackupWindow.Done") && !Find<Button>(w, "ProceedButton").IsVisible,
                "backup-done: completion keeps only Done"), Token: "Dialog"),
            new("backup-restored", () =>
            {
                var window = new BackupWindow(home.State, "sample.verbicbackup");
                window.CompleteRestore(Windows ? @"C:\Backups\Verbic-before-restore.verbicbackup" : "/Users/test/Documents/Verbic-before-restore.verbicbackup",
                    keptLocalShortcut: Windows, shortcutReady: true, keyMissing: false);
                return window;
            }, (w, check) => check(Find<TextBlock>(w, "Status").Text!.Contains(L10n.Get("BackupWindow.MacOnlyShortcut")) == Windows,
                "restore result localizes the Mac-only shortcut notice on Windows"), Token: "Dialog"),
            new("history-clear", () => new ConfirmationWindow(() => L10n.Get("History.ClearTitle"), () => L10n.Format("HistoryView.ConfirmClear", 5), () => L10n.Get("HistoryView.Clear"), destructive: true),
                (w, check) => check(((ConfirmationWindow)w).Destructive && Find<Button>(w, "ApplyConfirmation").IsDefault && Find<Button>(w, "CancelConfirmation").IsCancel, "history-clear: destructive confirmation wires IsDefault/IsCancel"), Token: "Dialog"),
            ..PermissionTargets(home),
            ..FloatingTargets(),
            ..TrayTargets(trayMenu),
            ..TrayMicrophoneTargets(),
        ];
    }
    static IEnumerable<PreviewTarget> PermissionTargets(Fixture fixture)
    {
        if(!preview.PermissionGuide) yield break;
        var missingPermissions = new FakePermissions(PermissionState.Granted, PermissionState.Missing, PermissionState.NotDetermined);
        yield return new("permissions",()=>new PermissionWindow(missingPermissions),
            (w,check)=>
            {
                var backdrop = dialogOwners[w];
                check(Find<TextBlock>(w,"ProgressText").Text==L10n.Format("Permissions.Progress",1,3)
                    && Find<Button>(w,"DoneButton").Content as string==L10n.Get("Permissions.Later")
                    && Find<Button>(backdrop,"StatusButton").Classes.Contains("warning")
                    && Find<TextBlock>(backdrop,"ConnectionLabel").Text==L10n.Get("Transcription.StatusPermissions"),
                    "permissions: progress badge, secondary Later action and amber backdrop status pill refresh");
            },Token:"Dialog");
        yield return new("permissions-granted",()=>new PermissionWindow(new FakePermissions(PermissionState.Granted,PermissionState.Granted,PermissionState.Granted)),
            (w,check)=>
            {
                var backdrop = dialogOwners[w];
                check(Find<TextBlock>(w,"ProgressText").Text==L10n.Format("Permissions.Progress",3,3)
                    && Find<Button>(w,"DoneButton").Content as string==L10n.Get("BackupWindow.Done")
                    && Find<Button>(w,"DoneButton").IsDefault
                    && !Find<Button>(backdrop,"StatusButton").Classes.Contains("warning")
                    && Find<TextBlock>(backdrop,"ConnectionLabel").Text==L10n.Get("MainWindow.ReadyLabel"),
                    "permissions-granted: progress badge, primary Done action and green backdrop status pill refresh");
            },Token:"Dialog");
    }

    static readonly (AppearanceMode Mode, string Name)[] Themes = [(AppearanceMode.Light, "light"), (AppearanceMode.Dark, "dark")];
    static readonly double[] Scales = [1, 2];
    // Work-area height of a 1280 x 800 screen with the menu bar (about 25 px) and the Dock shown.
    const double SmallScreen = 700;

    // platform: the head's (PreviewPlatform), so the windows present its platform and the tray checks
    // load its real image.
    public static int Run(string[] args, PreviewPlatform platform)
    {
        var requested = new HashSet<string>(StringComparer.Ordinal);
        if (args.Length == 0 || args[0].StartsWith("--"))
        {
            Console.Error.WriteLine("--render-previews requires an output folder.");
            return 2;
        }
        for (int i = 1; i < args.Length; i += 2)
        {
            if (args[i] != "--target" || i + 1 >= args.Length || args[i + 1].StartsWith("--"))
            {
                Console.Error.WriteLine("Usage: --render-previews <folder> [--target <name>]...");
                return 2;
            }
            requested.Add(args[i + 1]);
        }
        var stateFiles = requested.Where(n => n.StartsWith("states/", StringComparison.Ordinal)).ToHashSet();
        bool full = requested.Count == 0;
        preview = platform;
        string folder = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(folder);
        File.Delete(Path.Combine(folder, "localization-error.txt"));
        File.Delete(Path.Combine(folder, "localization-checks.json"));
        isolated = Path.Combine(folder, "test-data-" + Guid.NewGuid().ToString("N"));
        var checks = new List<string>();
        var layoutIssues = new List<string>();
        var images = new List<object>();
        var fonts = new Dictionary<string, object>();
        void Check(bool ok, string label) { if (!ok) throw new Exception("Check failed: " + label); checks.Add(label); }
        try
        {
            // Popups render into the window's overlay layer so tooltips appear in captures.
            AppBuilder.Configure<App>().UseSkia().UseHarfBuzz()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false, OverlayPopups = true })
                .With(UiFonts.Options).SetupWithoutStarting();
            var app = (App)Application.Current!;
            Check(app.ApplicationLifetime is null && app.State is null, "headless run has no desktop lifetime, tray or settings");
            L10n.SetLanguage("zh-Hans");
            // S-E1 (WPF Theme:81): the palettes the app switches between name the same colours.
            var palettes = ((ResourceDictionary)app.Resources).ThemeDictionaries;
            static IEnumerable<string> PaletteKeys(IThemeVariantProvider palette)
                => ((palette as ResourceInclude)?.Loaded ?? (IResourceDictionary)palette).Keys.Select(k => k.ToString()!).Order();
            Check(PaletteKeys(palettes[ThemeVariant.Light]).Count() > 20 && PaletteKeys(palettes[ThemeVariant.Light]).SequenceEqual(PaletteKeys(palettes[ThemeVariant.Dark])),
                "light and dark palettes define the same colour keys");

            bool trayHasResult = true;
            using var tray = new TrayMenu(app, platform.TrayIcon, () => trayHasResult);
            TrayBehaviour(tray, value => trayHasResult = value, Check);
            // Loc with an argument (WPF LocExtension.Argument) formats through the current culture.
            var formatted = new TextBlock();
            formatted.Bind(TextBlock.TextProperty, LocExtension.Bind("MainWindow.KeepDays", new ReflectionBinding(".") { Source = 7 }));
            if (full)
            {
                BehaviourChecks(Check);
                HelpBehaviour(Check);
                RefreshChecks(Check);
            }
            var targets = Targets(tray.Menu).ToDictionary(t => t.Name);
            var selected = targets.Values.Where(t => full || requested.Contains(t.Name)).ToArray();
            var unknown = requested.Except(selected.Select(t => t.Name)).Except(stateFiles).ToArray();
            if (unknown.Length > 0)
                throw new ArgumentException("Unknown preview target: " + string.Join(", ", unknown) + ". Available: " + string.Join(", ", targets.Keys));

            foreach (var target in selected)
            {
                L10n.SetLanguage("zh-Hans");
                app.Themes.Apply(AppearanceMode.Light);
                var window = OpenTarget(target);
                var main = window as MainWindow;
                var historyText = target.Name == "T1" ? main!.State.History.Entries.Select(e => e.Text).ToArray() : null;
                foreach (var language in L10n.Languages)
                {
                    string culture = language.Culture;
                    L10n.SetLanguage(culture);
                    if (main is not null) main.State.CommitSettings(main.State.Config with { Language = culture }, () => { });
                    if (dialogOwners.TryGetValue(window, out var owner))
                        owner.State.CommitSettings(owner.State.Config with { Language = culture }, () => { });
                    Directory.CreateDirectory(Path.Combine(folder, culture));
                    Pump();
                    target.Prepare?.Invoke(window);
                    Pump();
                    target.Verify?.Invoke(window, (ok, label) => Check(ok, culture + "/" + label));
                    PlatformLanguageChecks(target.Name, window, culture, Check);
                    if (target.Name == "T1")
                    {
                        Check(formatted.Text == L10n.Format("MainWindow.KeepDays", 7), culture + ": formatted Loc binding refreshes");
                        TrayLanguage(tray, language, trayHasResult, Check);
                        tray.RefreshState();
                        Check(tray.Menu.Items.OfType<NativeMenuItem>().First().Header == L10n.Get("TrayMenu.Open"), culture + ": existing tray menu refreshes");
                    }
                    string? field = target.Name switch { "dictionary" => "NewWord", "settings" => "ApiKey", "backup-export" => "Password", _ => null };
                    if (field is not null)
                        Check(Find<TextBox>(window, field).ContextFlyout is MenuFlyout menu && menu.Items.OfType<MenuItem>().Select(i => i.Header as string)
                            .SequenceEqual(new[] { L10n.Get("TextBox.Cut"), L10n.Get("TextBox.Copy"), L10n.Get("TextBox.Paste") }),
                            $"{culture}/{target.Name}/{field}: text box menu (cut, copy, paste) follows the interface language");

                    foreach (var (mode, themeName) in Themes)
                    {
                        app.Themes.Apply(mode);
                        var variant = mode == AppearanceMode.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
                        if (target.Name == "T1")
                            Check(app.Themes.IsDark == (mode == AppearanceMode.Dark), culture + "/" + themeName + ": theme manager reports variant");
                        target.Prepare?.Invoke(window);
                        Pump();
                        if (IsFloating(window))
                            Check(window.Background is ISolidColorBrush { Color.A: 0 }, $"{culture}/{target.Name}/{themeName}: floating window background is transparent");
                        else
                        {
                            var surface = target.Token == "Paper" ? window.Background : Find<Border>(window, "Chrome").Background;
                            Check(app.TryGetResource(target.Token, variant, out var token) && surface is ISolidColorBrush brush
                                && brush.Color == ((ISolidColorBrush)token!).Color, $"{culture}/{target.Name}/{themeName}: window uses theme tokens");
                        }
                        foreach (double scale in Scales)
                        {
                            string file = $"{culture}/{target.Name}-{themeName}{(scale == 1 ? "" : "@" + scale + "x")}.png";
                            var size = Capture(window, scale, Path.Combine(folder, file), () => target.Prepare?.Invoke(window));
                            var client = window.Tag as string == "document" ? new Size(840, 580) : dialogOwners.TryGetValue(window, out var backdrop) ? backdrop.ClientSize : window.ClientSize;
                            Check(size.Width == (int)Math.Round(client.Width * scale) && size.Height == (int)Math.Round(client.Height * scale),
                                file + ": pixel size matches scale");
                            images.Add(new { file, window = target.Name, language = culture, theme = themeName, scale,
                                width = client.Width, height = client.Height, pixelWidth = size.Width, pixelHeight = size.Height });
                            layoutIssues.AddRange(LayoutIssues(window, file));
                            if (dialogOwners.ContainsKey(window))
                            {
                                double mismatch = DialogRasterMismatch(window, scale, Path.Combine(folder, file));
                                if (mismatch > .01) layoutIssues.Add($"{file}: dialog raster differs from its compositor frame ({mismatch:P2}); scaled or clipped content");
                                else Check(true, file + ": composed dialog content matches its window frame");
                            }
                        }
                        if (target.Name is "T1" or "T1-minimum") PlatformFrameChecks(target.Name, main!, culture, themeName, Check);
                        CheckThemeControls(target.Name, window, culture, themeName, Check);
                    }
                    if (target.Name == "T1")
                    {
                        var sample = main!;
                        fonts[culture] = new { heading = RunFamilies(Find<TextBlock>(sample, "Heading").TextLayout), description = RunFamilies(Find<TextBlock>(sample, "TodaySummary").TextLayout),
                            button = RunFamilies(Find<Button>(sample, "ModeButton").GetVisualDescendants().OfType<TextBlock>().First().TextLayout) };
                    }
                }
                if (historyText is not null)
                    Check(main!.State.History.Entries.Select(e => e.Text).SequenceEqual(historyText), "switching languages preserves history text");
                CloseTarget(window);
            }

            // Font fallback: Latin and Chinese each through the head's family (macOS: San Francisco and
            // PingFang SC; Windows: Segoe UI and Microsoft YaHei UI).
            var probe = RunFamilies(new TextLayout("Verbic 琢言，", new Typeface(UiFonts.Family), 14, Brushes.Black));
            fonts["probe"] = probe;
            if (!platform.FontsResolve(probe))
                throw new Exception($"Check failed: {platform.FontCheck} (resolved {string.Join(", ", probe.Select(r => $"\"{r.Text}\" {r.Family} {r.Weight}"))})");
            checks.Add(platform.FontCheck);

            if (full || stateFiles.Count > 0)
            {
                Directory.CreateDirectory(Path.Combine(folder, "states"));
                L10n.SetLanguage("zh-Hans");
                var windows = new Dictionary<string, Window>();
                Window Named(string name) => windows[name];
                bool FloatingState(string file) => file.StartsWith("states/zh-Hans-result-") ||
                    file.StartsWith("states/zh-Hans-toast-") || file.StartsWith("states/zh-Hans-overlay-");
                bool wantsFloating = stateFiles.Any(FloatingState);
                if (full || stateFiles.Any(f => !FloatingState(f)))
                {
                    // These checks compare controls across windows and exercise their 2x interaction states.
                    foreach (var name in new[] { "dictionary", "T1", "overlay-recording" })
                    {
                        var target = targets[name];
                        var window = OpenTarget(target);
                        window.SetRenderScaling(2);
                        target.Prepare?.Invoke(window);
                        Pump();
                        windows.Add(name, window);
                    }
                    InteractionStates(windows, Check, CaptureState);
                    PlatformInteractionStates(Named, Check, CaptureState);
                }
                app.Themes.Apply(AppearanceMode.Light);
                if (full || wantsFloating) FloatingChecks(folder, Check, CaptureState);
                if (full)
                {
                    windows.Add("result", OpenTarget(targets["result"]));
                    PlatformChecks(Named, tray, Check);
                }
                foreach (var window in windows.Values) CloseTarget(window);
                if (stateFiles.Count > 0) throw new ArgumentException("Unknown preview state: " + string.Join(", ", stateFiles));
            }

            var missingKeys = L10n.Languages.SelectMany(l => LocExtension.UsedKeys.Where(k => !l.Messages.ContainsKey(k)).Select(k => l.Culture + "/" + k)).ToList();
            foreach (var source in fixtures.SelectMany(f => f.Sources)) source.Dispose();
            Check(fixtures.SelectMany(f => f.Sources).All(s => s.Disposed), "closing settings releases every simulated microphone");

            var designStates = full ? DesignCoverage(folder, Check) : [];
            bool ok = layoutIssues.Count == 0 && missingKeys.Count == 0;
            File.WriteAllText(Path.Combine(folder, "localization-checks.json"), JsonSerializer.Serialize(new
            {
                ok, platform = preview.Kind.ToString(), build = Assembly.GetEntryAssembly()!.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion, desktopChecks = "not-run", source = "offscreen Avalonia headless rendering (Skia)",
                scales = Scales, themes = Themes.Select(t => t.Name), version = Assembly.GetEntryAssembly()!.GetName().Version!.ToString(),
                languages = L10n.Languages.Select(l => l.Culture), windows = selected.Select(t => t.Name),
                images, fonts, checks, layoutIssues, missingKeys, designStates, locKeys = LocExtension.UsedKeys.Order()
            }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            Console.WriteLine($"{images.Count} previews, {checks.Count} checks, {layoutIssues.Count} layout issues, {missingKeys.Count} missing keys: {folder}");
            return ok ? 0 : 1;
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(folder, "localization-error.txt"), error.ToString());
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        finally
        {
            if (Directory.Exists(isolated)) Directory.Delete(isolated, true);
        }

        void CaptureState(Window window, string name, string file)
        {
            if (!full && !stateFiles.Remove(file)) return;
            var size = Capture(window, 2, Path.Combine(folder, file));
            images.Add(new { file, window = name, language = L10n.CurrentLanguage, theme = file.Contains("dark") ? "dark" : "light", scale = 2d,
                width = window.ClientSize.Width, height = window.ClientSize.Height, pixelWidth = size.Width, pixelHeight = size.Height });
        }
    }

    static Window OpenTarget(PreviewTarget target)
    {
        var window = target.Create();
        if (target.Token != "Paper" && window is not (DictionaryWordWindow or BackupWindow or PermissionWindow or ConfirmationWindow))
            window.Bind(TemplatedControl.BackgroundProperty, window.GetResourceObservable("Paper"));
        if (window is DictionaryWordWindow or BackupWindow or PermissionWindow or ConfirmationWindow)
        {
            var ownerState = window is PermissionWindow permWindow && permWindow.Probe is FakePermissions sharedPerm
                ? NewFixture(permissions: sharedPerm).State
                : NewFixture().State;
            var owner = new MainWindow(ownerState);
            if (window is DictionaryWordWindow) owner.ShowDictionary(); else if (window is not PermissionWindow) owner.ShowSettings();
            owner.Show(); dialogOwners.Add(window, owner); _ = owner.ShowOwnedDialog(window);
        }
        else window.Show();
        Pump();
        return window;
    }

    static void CloseTarget(Window window)
    {
        // MainWindow normally hides on close. Its fixture can be reused by a later dialog.
        if (window is MainWindow main)
        {
            main.State.Exiting = true;
            main.Close();
            main.State.Exiting = false;
        }
        else window.Close();
        if (dialogOwners.Remove(window, out var owner))
        {
            owner.State.Exiting = true;
            owner.Close();
        }
        Pump();
    }

    static void CheckThemeControls(string name, Window window, string culture, string theme, Action<bool, string> check)
    {
        bool valid;
        switch (name)
        {
            case "T1":
                var main = (MainWindow)window;
                valid = UsesToken(Find<Button>(main, "HomeNav").Background, main, "Selected")
                    && UsesToken(main.Toast.Background, main, "FloatingSurface") && UsesToken(main.Toast.BorderBrush, main, "FloatingBorder");
                break;
            case "dictionary":
                valid = UsesToken(Find<ListBox>(window, "WordList").Foreground, window, "Ink");
                break;
            case "settings":
                valid = !Find<Border>(window, "MicrophoneMeter").IsVisible;
                break;
            case "settings-audio":
                var leds = Find<StackPanel>(window, "MicrophoneMeterLeds").Children.OfType<Border>().ToArray();
                valid = leds.Length == 20 && UsesToken(leds[0].Background, window, "MeterLow")
                    && UsesToken(leds[13].Background, window, "MeterMid") && UsesToken(leds[15].Background, window, "MeterHigh")
                    && leds.Skip(16).All(led => UsesToken(led.Background, window, "MeterTrack"));
                break;
            default:
                return;
        }
        check(valid, $"{culture}/{theme}/{name}: controls follow the theme");
    }

    // Saving, cancelling and failures on throwaway windows, mirroring the Windows
    // LocalizationDiagnostics and HomeDiagnostics checks. Runs before the captures and leaves
    // the language at Simplified Chinese.
    static void BehaviourChecks(Action<bool, string> check)
    {
        var fixture = NewFixture();
        var state = fixture.State;
        // Export waits for the save panel busy: one panel, no closing; a failing panel is reported.
        var backup = new BackupWindow(state);
        var panel = new TaskCompletionSource<Avalonia.Platform.Storage.IStorageFile?>();
        int panels = 0;
        backup.PickDestination = _ => { panels++; return panel.Task; };
        backup.Show();
        backup.EnterPasswords("sample-password", "sample-password");
        backup.Proceed_Click(null, new RoutedEventArgs());
        backup.Proceed_Click(null, new RoutedEventArgs());
        backup.Close();
        Pump();
        check(panels == 1 && backup.IsVisible && !Find<Button>(backup, "ProceedButton").IsEnabled
            && !Find<Button>(backup, "CancelButton").IsEnabled, "backup export is busy while the save panel is open: one panel, the dialog stays open");
        panel.SetResult(null);
        Pump();
        check(backup.IsVisible && Find<Button>(backup, "ProceedButton").IsEnabled && Find<TextBlock>(backup, "Status").Text == "",
            "cancelling the save panel returns to the passwords without a message");
        backup.PickDestination = _ => throw new InvalidOperationException("panel unavailable");
        backup.Proceed_Click(null, new RoutedEventArgs());
        Pump();
        check(Find<TextBlock>(backup, "Status").Text == L10n.Get("BackupWindow.OperationFailed") + "panel unavailable" && Find<Button>(backup, "ProceedButton").IsEnabled,
            "a save panel failure is shown in the status line");
        backup.Close();
        check(!backup.IsVisible, "the backup dialog closes once the panel is gone");

        var missingPerm = new FakePermissions(PermissionState.Granted, PermissionState.Missing, PermissionState.NotDetermined);
        var permState = new AppState(Path.Combine(isolated, "perm-sync"), ((App)Application.Current!).Themes, new Settings(), () => Now)
        {
            Platform = PlatformKind.MacOS, Keys = new FakeKeys("sample-key"), Microphones = () => [],
            LevelSource = _ => new FakeLevelSource(0), SaveSettings = (_, _) => { }, Permissions = missingPerm, Hotkeys = new FakeShortcuts(),
        };
        permState.ConnectionState = StandbyState.Configured;
        Seed(permState, Data.Populated);
        var permOwner = new MainWindow(permState);
        permOwner.Show();
        var permissions = new PermissionWindow(missingPerm);
        _ = permOwner.ShowOwnedDialog(permissions);
        Pump();
        check(!permissions.AllGranted && Find<TextBlock>(permissions, "ProgressText").Text == L10n.Format("Permissions.Progress", 1, 3)
            && Find<Button>(permissions, "DoneButton").Content as string == L10n.Get("Permissions.Later") && !Find<Button>(permissions, "DoneButton").IsDefault
            && Find<Button>(permOwner, "StatusButton").Classes.Contains("warning")
            && Find<TextBlock>(permOwner, "ConnectionLabel").Text == L10n.Get("Transcription.StatusPermissions"),
            "permission guide starts with progress badge, secondary Set up later button and amber backdrop status pill");
        missingPerm.States[AppPermission.InputMonitoring] = PermissionState.Granted;
        missingPerm.States[AppPermission.Microphone] = PermissionState.Granted;
        permissions.Refresh(force: false);
        check(permissions.AllGranted && Find<TextBlock>(permissions, "Summary").Text == L10n.Get("Permissions.AllGranted")
            && Find<TextBlock>(permissions, "ProgressText").Text == L10n.Format("Permissions.Progress", 3, 3)
            && Find<Button>(permissions, "DoneButton").Content as string == L10n.Get("BackupWindow.Done") && Find<Button>(permissions, "DoneButton").IsDefault
            && !Find<Button>(permOwner, "StatusButton").Classes.Contains("warning")
            && Find<TextBlock>(permOwner, "ConnectionLabel").Text == L10n.Get("MainWindow.ReadyLabel"),
            "permission guide refreshes progress, switches to primary Done and updates backdrop status pill to Ready when access is granted");
        permissions.Close();
        Pump();
        permState.Exiting = true;
        permOwner.Close();

        state.Exiting = true;

        SettingsBehaviour(check);
        TrayMicrophoneBehaviour(check);
        MicrophoneRefreshBehaviour(check);
        LoginStartupBehaviour(check);
        HomeBehaviour(check);
        HistoryBehaviour(check);
        DictionaryFeedbackBehaviour(check);
        BackupBehaviour(check);
    }

    // Windows LocalizationDiagnostics (e42e2e9): history and activity changes are split. Hidden
    // pages defer full refreshes, activity changes switch what may be managed without rebuilding
    // rows, and a burst of history changes on the open page refreshes it once.
    static void RefreshChecks(Action<bool,string> check)
    {
        var fixture=NewFixture(Data.Retry); var state=fixture.State; var main=new MainWindow(state);
        int before=main.HistoryPage.DataRefreshes;
        var hidden=state.History.Begin();state.History.Complete(hidden,"Hidden refresh test");Pump();
        check(main.HistoryPage.DataRefreshes==before,"hidden history changes defer list refresh");
        main.Show();main.ShowTranscription();Pump();
        check(main.HistoryPage.Rows.Any(r=>r.Entry.Id==hidden),"showing transcriptions loads deferred changes");
        before=main.HistoryPage.DataRefreshes;
        for(int i=0;i<3;i++){var id=state.History.Begin();state.History.Complete(id,"Burst "+i);}Pump();
        check(main.HistoryPage.DataRefreshes==before+1,"a burst of history updates rebuilds the visible list once");
        var rows=main.HistoryPage.HistoryList.ItemsSource;state.BeginDataTransfer();Pump();
        check(!main.HistoryPage.CanManage && ReferenceEquals(rows,main.HistoryPage.HistoryList.ItemsSource),"busy state disables history without rebuilding rows");
        state.EndDataTransfer();Pump();check(main.HistoryPage.CanManage,"idle enables history management");
        state.Exiting=true;main.Close();
    }

    // Hover, tooltip, press and row/menu states, driven by headless input only (never the real pointer).
    static void InteractionStates(Dictionary<string, Window> windows, Action<bool, string> check, Action<Window, string, string> capture)
    {
        var app = (App)Application.Current!;
        L10n.SetLanguage("zh-Hans");
        Pump();
        var dictionary = (MainWindow)windows["dictionary"];
        var add = Find<Button>(dictionary.DictionaryPage, "AddWord");
        var feedback = add.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Feedback");
        var center = Center(add, dictionary);
        var import = Find<Button>(dictionary.DictionaryPage, "ImportCsv");
        var importFeedback = import.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Feedback");
        var importCenter = Center(import, dictionary);
        var history = (MainWindow)windows["T1"];
        foreach (var (mode, themeName) in Themes)
        {
            app.Themes.Apply(mode);
            dictionary.MouseMove(new Point(1, 1));
            Pump();
            check(importFeedback.Opacity == 0 && feedback.Opacity == 0 && UsesToken(add.Background, dictionary, "Accent"),
                themeName + ": button feedback is hidden and Primary uses Accent at rest");
            dictionary.MouseMove(importCenter);
            Pump();
            check(importFeedback.Opacity == 0.07, themeName + ": secondary button hover feedback is 0.07");
            dictionary.MouseDown(importCenter, MouseButton.Left);
            Pump();
            check(importFeedback.Opacity == 0.14, themeName + ": secondary button pressed feedback is 0.14");
            dictionary.MouseUp(new Point(1, 1), MouseButton.Left);
            dictionary.MouseMove(center);
            Pump();
            check(UsesToken(add.Background, dictionary, "AccentHover") && feedback.Opacity == 0,
                themeName + ": primary button hover uses AccentHover without tint overlay");
            ToolTip.SetIsOpen(add, true);
            Pump();
            // Transitions run on wall-clock time; let the tooltip's 0.15 s fade-in finish.
            for (int tick = 0; tick < 120 && dictionary.GetVisualDescendants().OfType<ToolTip>().Any(t => t.Opacity < 1); tick++)
            {
                Thread.Sleep(10);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Pump();
            }
            check(dictionary.GetVisualDescendants().OfType<ToolTip>().Any(t => t.Opacity == 1), themeName + ": tooltip opens fully");
            capture(dictionary, "dictionary", "states/zh-Hans-dictionary-hover-" + themeName + "@2x.png");
            ToolTip.SetIsOpen(add, false);
            dictionary.MouseDown(center, MouseButton.Left);
            Pump();
            check(UsesToken(add.Background, dictionary, "AccentPressed") && feedback.Opacity == 0,
                themeName + ": primary button pressed uses AccentPressed without tint overlay");
            capture(dictionary, "dictionary", "states/zh-Hans-dictionary-pressed-" + themeName + "@2x.png");
            dictionary.MouseUp(new Point(1, 1), MouseButton.Left);

            // Word card: hovering reveals edit/delete icons without changing card bounds or rewrapping tags.
            var card = dictionary.DictionaryPage.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("wordCard"));
            var wordCards = dictionary.DictionaryPage.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("wordCard")).ToArray();
            var cardBounds = wordCards.Select(b => b.Bounds).ToArray();
            var wordLabel = card.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("wordLabel") && t.Text == "Verbic");
            double labelCenter = wordLabel.TranslatePoint(new Point(wordLabel.Bounds.Width / 2, 0), card)!.Value.X;
            check(Math.Abs(labelCenter - card.Bounds.Width / 2) < 1, themeName + ": word text is centred without an action column");
            dictionary.MouseMove(Center(card, dictionary));
            Pump();
            var actions = card.GetVisualDescendants().OfType<StackPanel>().First(p => p.Classes.Contains("wordActions"));
            var editIconBtn = actions.GetVisualDescendants().OfType<Button>().First(b => b.Name == "EditWordButton");
            var deleteIconBtn = actions.GetVisualDescendants().OfType<Button>().First(b => b.Name == "DeleteWordButton");
            check(actions.Opacity == 1 && actions.IsHitTestVisible && editIconBtn.IsEffectivelyVisible && deleteIconBtn.IsEffectivelyVisible,
                themeName + ": hovering a word card reveals its edit and delete actions");
            check(wordCards.Select(b => b.Bounds).SequenceEqual(cardBounds), themeName + ": revealing word actions does not move or rewrap tags");
            check(!LayoutIssues(dictionary, "dictionary-hover/" + themeName).Any(), themeName + ": hovered word card has no text clipping or button overlap");
            capture(dictionary, "dictionary", "states/zh-Hans-dictionary-card-hover-" + themeName + "@2x.png");
            dictionary.MouseMove(new Point(1, 1));
            Pump();

            // History row: hover shows copy and more.
            var row = history.HistoryPage.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("historyRow"));
            history.MouseMove(Center(row, history));
            Pump();
            var rowActions = row.GetVisualDescendants().OfType<StackPanel>().First(p => p.Classes.Contains("rowActions"));
            check(rowActions.Opacity == 1 && rowActions.IsHitTestVisible, themeName + ": hovering a history row reveals its actions");
            capture(history, "history", "states/zh-Hans-history-row-hover-" + themeName + "@2x.png");
            history.MouseMove(new Point(1, 1));
            Pump();
        }
        // The text box menu, open on the scratch field, in Chinese (both themes) and English.
        var scratchHome = (MainWindow)windows["dictionary"];
        var scratch = Find<TextBox>(scratchHome, "NewWord");
        scratch.Text="Example draft";
        var textMenu = (MenuFlyout)scratch.ContextFlyout!;
        foreach (var (culture, mode, themeName) in new[] { ("zh-Hans", AppearanceMode.Light, "light"), ("zh-Hans", AppearanceMode.Dark, "dark"), ("en", AppearanceMode.Light, "light") })
        {
            L10n.SetLanguage(culture);
            app.Themes.Apply(mode);
            scratch.SelectAll();
            textMenu.ShowAt(scratch);
            Pump();
            var items = scratchHome.GetVisualDescendants().OfType<MenuItem>().Where(i => i.IsEffectivelyVisible).ToList();
            check(textMenu.IsOpen && items.Count == 3 && items[0].Header as string == L10n.Get("TextBox.Cut") && items[1].IsEnabled
                && items.All(item => item.Padding == new Thickness(12, 8)),
                $"{culture}/{themeName}: text box menu opens with localized items, copy enabled for a selection");
            capture(scratchHome, "home", $"states/{culture}-home-text-menu-{themeName}@2x.png");
            textMenu.Hide();
            Pump();
        }
        L10n.SetLanguage("zh-Hans");

        DisabledStates(windows, check);
    }

    // The capsule and result card float over other apps with their own dark palette, so they
    // have no theme token and are captured with transparent margins. The custom-chrome
    // dialogs are transparent too, but float over the main window: Run gives them the Paper
    // background and they are captured from the frame like any other window.
    static bool IsFloating(Window window) => window is Overlay or ResultWindow;

    static Point Center(Control control, Window window)
        => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    static PixelSize Capture(Window window, double scale, string path, Action? prepare = null)
    {
        if (dialogOwners.TryGetValue(window, out var owner)) owner.SetRenderScaling(scale);
        window.SetRenderScaling(scale);
        Pump();
        prepare?.Invoke();
        Pump();
        if (owner is not null)
        {
            using var backdrop = owner.CaptureRenderedFrame()!;
            using var buffer = new MemoryStream(); backdrop.Save(buffer, PngBitmapEncoderOptions.Default); buffer.Position = 0;
            using var pixels = SKBitmap.Decode(buffer);
            using var overlay = RenderTransparentWindow(window, scale);
            using var overlayBuffer = new MemoryStream(); overlay.Save(overlayBuffer, PngBitmapEncoderOptions.Default); overlayBuffer.Position = 0;
            using var foreground = SKBitmap.Decode(overlayBuffer);
            using (var canvas = new SKCanvas(pixels)) canvas.DrawBitmap(foreground, (int)Math.Round((pixels.Width - foreground.Width) / 2.0), (int)Math.Round((pixels.Height - foreground.Height) / 2.0));
            using var output = File.Create(path); using var encoded = SKImage.FromBitmap(pixels); using var png = encoded.Encode(SKEncodedImageFormat.Png, 100); png.SaveTo(output);
            return new PixelSize(pixels.Width, pixels.Height);
        }
        if (IsFloating(window))
        {
            // The headless framebuffer is opaque black. Render the content of a transparent
            // floating window on its own so the margins stay transparent and its shadows show.
            var pixels = new PixelSize((int)Math.Round(window.ClientSize.Width * scale), (int)Math.Round(window.ClientSize.Height * scale));
            using var bitmap = RenderTransparentWindow(window, scale);
            if (window.Tag as string == "document")
            {
                var document = new Window { Width=840, Height=580, Background=Brushes.White, Content = new StackPanel { Margin=new Thickness(40), Spacing=28, Children = {
                    new TextBlock { Text=L10n.CurrentLanguage == "en" ? "Weekly planning" : L10n.CurrentLanguage == "zh-Hant" ? "週會安排" : "周会安排", FontSize=26, Foreground=Brushes.Black },
                    new TextBlock { Text=Sample.Trim(), TextWrapping=TextWrapping.Wrap, FontSize=18, LineHeight=30, Foreground=Brushes.Black }
                } } };
                document.Show(); document.SetRenderScaling(scale); Pump();
                using var documentFrame = document.CaptureRenderedFrame()!; using var backgroundBytes = new MemoryStream(); documentFrame.Save(backgroundBytes, PngBitmapEncoderOptions.Default); backgroundBytes.Position=0;
                using var background = SKBitmap.Decode(backgroundBytes); using var foregroundBytes = new MemoryStream(); bitmap.Save(foregroundBytes, PngBitmapEncoderOptions.Default); foregroundBytes.Position=0;
                using var foreground=SKBitmap.Decode(foregroundBytes);
                using(var canvas=new SKCanvas(background)) canvas.DrawBitmap(foreground,(background.Width-foreground.Width)/2f,background.Height-foreground.Height-(float)(24*scale));
                using var output=File.Create(path); using var encoded=SKImage.FromBitmap(background); using var png=encoded.Encode(SKEncodedImageFormat.Png,100);png.SaveTo(output);
                document.Close(); return new PixelSize(background.Width,background.Height);
            }
            bitmap.Save(path, PngBitmapEncoderOptions.Default);
            return bitmap.PixelSize;
        }
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame rendered for " + path);
        frame.Save(path, PngBitmapEncoderOptions.Default);
        return frame.PixelSize;
    }

    // Immediate Skia rendering with a DPI post-transform can apply the scale again after
    // rounded shadow/clip restoration. Use one explicit transform at 96 DPI instead. This
    // affects only transparent preview bitmaps; real windows use the compositor framebuffer.
    static RenderTargetBitmap RenderTransparentWindow(Window window, double scale)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize((int)Math.Round(window.ClientSize.Width * scale), (int)Math.Round(window.ClientSize.Height * scale)));
        using var context = bitmap.CreateDrawingContext();
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
            context.DrawRectangle(new VisualBrush(window), null, new Rect(window.ClientSize));
        return bitmap;
    }

    // Layout bounds alone cannot detect a bad transform in the bitmap/compositing path.
    // Compare the opaque interior with the same window's actual compositor framebuffer.
    // Leave rounded corners/shadows out (the framebuffer has a black transparency fallback).
    static double DialogRasterMismatch(Window window, double scale, string compositePath)
    {
        // Windows compositor text uses LCD subpixels; transparent Skia bitmaps use grayscale.
        // Compare with identical antialiasing, without changing the layout, fonts or image under
        // test. Restore the window's options immediately after capturing the reference frame.
        // Set the draw nodes explicitly: changing only the top-level options did not update
        // the recorded glyph commands on the Windows compositor (the failure frame keeps LCD edges).
        var options = window.GetSelfAndVisualDescendants()
            .Select(v => (Visual: v, Options: TextOptions.GetTextOptions(v))).ToArray();
        using var bytes = new MemoryStream();
        try
        {
            foreach (var item in options) TextOptions.SetTextRenderingMode(item.Visual, TextRenderingMode.Antialias);
            Pump();
            using var frame = window.CaptureRenderedFrame()!;
            frame.Save(bytes, PngBitmapEncoderOptions.Default);
        }
        finally
        {
            foreach (var item in options) TextOptions.SetTextOptions(item.Visual, item.Options);
            Pump();
        }
        bytes.Position = 0;
        using var reference = SKBitmap.Decode(bytes);
        using var composite = SKBitmap.Decode(compositePath);
        var chrome = Find<Border>(window, "Chrome");
        var origin = chrome.TranslatePoint(default, window)!.Value;
        var interior = new Rect(origin, chrome.Bounds.Size).Deflate(chrome.CornerRadius.TopLeft + 2);
        int offsetX = (int)Math.Round((composite.Width - reference.Width) / 2.0), offsetY = (int)Math.Round((composite.Height - reference.Height) / 2.0);
        int changed = 0, total = 0;
        for (int y = (int)Math.Ceiling(interior.Top * scale); y < (int)Math.Floor(interior.Bottom * scale); y++)
        for (int x = (int)Math.Ceiling(interior.Left * scale); x < (int)Math.Floor(interior.Right * scale); x++)
        {
            var a = reference.GetPixel(x, y); var b = composite.GetPixel(x + offsetX, y + offsetY);
            if (Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue))) > 24) changed++;
            total++;
        }
        double mismatch = (double)changed / total;
        if (mismatch > .01)
        {
            using var evidence = SKImage.FromBitmap(reference);
            using var png = evidence.Encode(SKEncodedImageFormat.Png, 100);
            using var output = File.Create(Path.ChangeExtension(compositePath, ".frame.png"));
            png.SaveTo(output);
        }
        return mismatch;
    }

    // Single-line text wider than its slot is clipped; controls arranged smaller than they
    // asked for are squeezed. Content inside scroll viewers is checked for both, but may
    // extend beyond the window.
    static IEnumerable<string> LayoutIssues(Window window, string label)
    {
        foreach (var control in window.GetVisualDescendants().OfType<Control>())
        {
            if (!control.IsEffectivelyVisible || control is ScrollViewer or ScrollContentPresenter) continue;
            bool scrolled = control.GetVisualAncestors().Any(a => a is ScrollContentPresenter);
            string name = string.IsNullOrEmpty(control.Name) ? control.GetType().Name : control.Name;
            if (control is TextBlock text && !string.IsNullOrWhiteSpace(text.Text) && text.TextWrapping == TextWrapping.NoWrap && text.TextTrimming == TextTrimming.None)
            {
                var natural = new TextBlock { Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight,
                    FontStyle = text.FontStyle, FontStretch = text.FontStretch, LetterSpacing = text.LetterSpacing };
                natural.Measure(Size.Infinity);
                if (natural.DesiredSize.Width > text.Bounds.Width + 1) yield return $"{label}/{name}: clipped text {text.Text}";
            }
            if (control is TextBlock shaped && !string.IsNullOrWhiteSpace(shaped.Text))
            {
                // Guards the variable-font weight workaround in UiFonts.PrimeWeights.
                foreach (var run in shaped.TextLayout.TextLines.SelectMany(l => l.TextRuns).OfType<ShapedTextRun>())
                    if (Math.Abs((int)run.GlyphRun.GlyphTypeface.PlatformTypeface.Weight - (int)shaped.FontWeight) > 100)
                        yield return $"{label}/{name}: requested {shaped.FontWeight} but drew {run.GlyphRun.GlyphTypeface.FamilyName} {run.GlyphRun.GlyphTypeface.PlatformTypeface.Weight}";
            }
            // ComboBox copies a string item into its selection box; it must match the current item.
            if (control is ComboBox combo && combo.SelectedItem is { } selected
                && (selected is ContentControl item ? item.Content : selected)?.ToString() != combo.SelectionBoxItem?.ToString())
                yield return $"{label}/{name}: selection box shows a stale label {combo.SelectionBoxItem}";
            var margin = control.Margin;
            if (control.DesiredSize.Width - margin.Left - margin.Right > control.Bounds.Width + 1 || !scrolled && control.DesiredSize.Height - margin.Top - margin.Bottom > control.Bounds.Height + 1)
                yield return $"{label}/{name}: squeezed {control.DesiredSize} into {control.Bounds.Size}";
            var origin = control.TranslatePoint(default, window);
            if (!scrolled && origin is { } p && (p.X + control.Bounds.Width > window.Width + 1 || p.Y + control.Bounds.Height > window.Height + 1))
                yield return $"{label}/{name}: overflows the window";
        }
        foreach (string issue in PlacementIssues(window, label)) yield return issue;
    }

    // Arrangement the size checks above miss: a child placed beyond its parent, and so beyond
    // any clipping ancestor (a horizontal StackPanel arranges an over-long label past its
    // column, under the neighbouring button), and text overlapping other text or a control it
    // is not part of. Positions are in window coordinates. Content scrolled out of a viewport is cut
    // to the viewport; popups, tooltips and controls faded to opacity 0 are skipped.
    static IEnumerable<string> PlacementIssues(Window window, string label)
    {
        static string Name(Control c) => string.IsNullOrEmpty(c.Name) ? c.GetType().Name : c.Name;
        static string Describe(Control c) => c is TextBlock { Text: { } t } ? $"{Name(c)} \"{t}\"" : c is ContentControl { Content: string content } ? $"{Name(c)} \"{content}\"" : Name(c);
        var controls = window.GetVisualDescendants().OfType<Control>()
            .Where(c => c.IsEffectivelyVisible && !c.GetVisualAncestors().Any(a => a is AdornerLayer)
                && c.GetSelfAndVisualAncestors().OfType<Visual>().All(v => v.Opacity > 0))
            .ToList();
        Rect InWindow(Visual visual, Rect local) => visual.TransformToVisual(window) is { } m ? local.TransformToAABB(m) : default;
        Rect Clip(Control control)
        {
            var clip = new Rect(window.ClientSize);
            foreach (var ancestor in control.GetVisualAncestors().OfType<Control>().Where(a => a.ClipToBounds))
                clip = clip.Intersect(InWindow(ancestor, new Rect(ancestor.Bounds.Size)));
            return clip;
        }

        foreach (var control in controls)
        {
            if (control.GetVisualParent() is not Control parent || parent is ScrollContentPresenter) continue;
            var own = InWindow(control, new Rect(control.Bounds.Size));
            // A negative margin asks for the room beyond the parent on purpose (sidebar buttons, day labels).
            var m = control.Margin;
            var room = InWindow(parent, new Rect(parent.Bounds.Size))
                .Inflate(new Thickness(Math.Max(0, -m.Left), Math.Max(0, -m.Top), Math.Max(0, -m.Right), Math.Max(0, -m.Bottom))).Inflate(1);
            if (own.Width > 0 && own.Height > 0 && !room.Contains(own))
                yield return $"{label}/{Describe(control)}: placed outside its parent {Name(parent)} ({own} beyond {room})";
        }

        // Text by the extent of its glyphs (a stretched label shares its row with a button by
        // design); controls by their bounds.
        var shapes = new List<(Control Control, Rect Rect, bool Text)>();
        foreach (var control in controls)
        {
            Rect local;
            bool text = control is TextBlock;
            if (control is TextBlock block)
            {
                if (string.IsNullOrWhiteSpace(block.Text) || block.TextLayout.TextLines.Count == 0) continue;
                var lines = block.TextLayout.TextLines;
                double left = lines.Min(l => l.Start), right = lines.Max(l => l.Start + l.Width);
                local = new Rect(block.Padding.Left + left, block.Padding.Top, right - left, block.TextLayout.Height);
            }
            else if (control is Button or ToggleButton or ComboBox or TextBox) local = new Rect(control.Bounds.Size);
            else continue;
            var rect = InWindow(control, local).Intersect(Clip(control));
            if (rect.Width > 1 && rect.Height > 1) shapes.Add((control, rect, text));
        }
        static bool Placeholder((Control Control, Rect Rect, bool Text) field, (Control Control, Rect Rect, bool Text) hint)
            => field.Control is TextBox && hint.Control is TextBlock { IsHitTestVisible: false } && field.Rect.Inflate(1).Contains(hint.Rect);
        // The main-window toast deliberately overlays page content, just like an open popup.
        // Still check its own text against its bounds and against siblings inside the toast.
        Visual Scope(Control c) => c.GetVisualAncestors().FirstOrDefault(a => a is OverlayPopupHost
            || window is MainWindow && a is Border { Name: "Toast" }) ?? window;
        for (int i = 0; i < shapes.Count; i++)
            for (int j = i + 1; j < shapes.Count; j++)
            {
                var (a, b) = (shapes[i], shapes[j]);
                if (!ReferenceEquals(Scope(a.Control), Scope(b.Control)) || !a.Text && !b.Text) continue;
                if (a.Control.IsVisualAncestorOf(b.Control) || b.Control.IsVisualAncestorOf(a.Control)) continue;
                // A hint drawn inside an empty field (KeyPlaceholder, HomeWordHint) lets clicks through to it.
                if (Placeholder(a, b) || Placeholder(b, a)) continue;
                var overlap = a.Rect.Intersect(b.Rect);
                if (overlap.Width > 1 && overlap.Height > 1)
                    yield return $"{label}/{Describe(a.Control)}: overlaps {Describe(b.Control)} ({overlap})";
            }
    }

    // Which font each shaped run of a text block actually uses.
    // Weight is the face actually drawn (the platform typeface), not the OS/2 value Avalonia reports.
    internal sealed record FontRun(string Text, string Family, string Weight);
    static List<FontRun> RunFamilies(TextLayout layout)
    {
        return layout.TextLines.SelectMany(l => l.TextRuns).OfType<ShapedTextRun>()
            .Select(r => new FontRun(new string(r.Text.Span), r.GlyphRun.GlyphTypeface.FamilyName, r.GlyphRun.GlyphTypeface.PlatformTypeface.Weight.ToString())).ToList();
    }

    static T Find<T>(Control root, string name) where T : Control
    {
        Control scope=root is MainWindow m ? m.SelectedPage switch { MainPage.Settings=>m.SettingsPage, MainPage.Dictionary=>m.DictionaryPage, MainPage.Performance=>m.PerformancePage, MainPage.Help=>m.HelpPage, _=>m.TranscriptionPage } : root;
        return scope.FindControl<T>(name) ?? scope.GetVisualDescendants().OfType<T>().FirstOrDefault(c=>c.Name==name)
            ?? root.FindControl<T>(name) ?? root.GetVisualDescendants().OfType<T>().FirstOrDefault(c=>c.Name==name)
            ?? throw new InvalidOperationException($"Missing {typeof(T).Name} {name}");
    }
}
