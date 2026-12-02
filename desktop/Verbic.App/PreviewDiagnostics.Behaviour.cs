using System.IO;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Verbic;

// Behaviour the Windows WPF diagnostics asserted and the shared previews did not cover yet
// (docs/convergence-check-reconciliation.md §3.2): the settings page, home page, history page,
// backup dialog, tray menu and disabled controls. Every check here builds its own fixture and
// throwaway windows, so the captured targets keep their state and pixels.
internal static partial class PreviewDiagnostics
{
    static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static Settings Persisted(Fixture fixture) => JsonSerializer.Deserialize<Settings>(File.ReadAllText(fixture.SettingsPath))!;

    static MainWindow OpenSettings(Fixture fixture)
    {
        var window = new MainWindow(fixture.State);
        window.ShowSettings();
        window.Show();
        Pump();
        return window;
    }

    static void CloseSettings(MainWindow window)
    { window.SettingsPage.Leave(); window.State.Exiting=true; window.Close(); }

    static void SelectMicrophone(MainWindow window, string? id)
    {
        var box = Find<ComboBox>(window, "Microphones");
        box.SelectedItem = ((IEnumerable<MicrophoneChoice>)box.ItemsSource!).Single(d => d.Id == id);
        Pump();
    }

    static void SelectAppearance(MainWindow window, AppearanceMode mode) => Press(Find<RadioButton>(window, "Theme" + mode));

    static void SettingsBehaviour(Action<bool, string> check)
    {
        var update = NewFixture().State;
        var bridge = new FakeDictation(false);
        update.Dictation = bridge;
        update.Update(UpdateStage.Ready, "1.0.2");
        check(!update.CanInstallUpdate, "active dictation or retry blocks update handoff");
        bridge.IsIdle = true;
        var outstanding = new TaskCompletionSource();
        bridge.AudioRelease = outstanding.Task;
        check(!update.CanInstallUpdate, "an outstanding microphone release blocks update handoff");
        bridge.AudioRelease = Task.CompletedTask;
        bridge.ClipboardRelease = outstanding.Task;
        check(!update.CanInstallUpdate, "an outstanding clipboard restoration blocks update handoff");
        outstanding.SetResult();
        bridge.HasVolatileRetry = true;
        check(!update.CanInstallUpdate, "memory-only retry audio survives an update request");
        bridge.HasVolatileRetry = false;
        check(update.CanInstallUpdate, "an idle client can apply its verified update");
        update.Installing = true;
        check(!update.CanChangeData && !update.BeginSettingsActivity(SettingsActivity.Microphone),
            "install handoff excludes new data transfers and microphone tests");
        DiagnosticFeedbackViewportChecks(check);
        var fixture = NewFixture(Data.Empty);
        var window = OpenSettings(fixture);
        var view = window.SettingsPage;
        check(fixture.Sources.Count == 0 && !fixture.Shortcuts.Suspended && Find<TextBox>(window, "ApiKey").Text is null or "",
            "settings opening neither suspends shortcuts nor reads the saved key into the field nor starts a microphone");
        var polish = Find<CheckBox>(window, "Polish");
        var lower = Find<CheckBox>(window, "LowerOtherAudio");
        var sounds = Find<CheckBox>(window, "RecordingSounds");
        check(sounds.IsChecked == true, "recording sounds default on");
        sounds.IsChecked = false; Press(sounds);
        check(!fixture.State.Config.RecordingSounds && !Persisted(fixture).RecordingSounds && fixture.Sources.Count == 0,
            "turning recording sounds off persists the preference without opening the microphone");
        check(lower.IsChecked == false, "other-audio control defaults off");
        lower.IsChecked = true; Press(lower);
        check(fixture.State.Config.LowerOtherAudio && Persisted(fixture).LowerOtherAudio && fixture.Sources.Count == 0,
            "other-audio preference saves immediately without starting a microphone test or touching hardware");
        polish.IsChecked = false; Press(polish);
        SelectAppearance(window, AppearanceMode.Dark);
        Find<ComboBox>(window, "LanguagePicker").SelectedItem = L10n.Languages.Single(l => l.Culture == "en"); Pump();
        check(!fixture.State.Config.Polish && Persisted(fixture).Theme == AppearanceMode.Dark && Persisted(fixture).Language == "en"
            && L10n.CurrentLanguage == "en", "settings save each completed change and apply language and appearance immediately");
        CloseSettings(window);
        check(!fixture.State.Config.Polish && fixture.State.Config.Language == "en", "closing settings retains committed changes");
        L10n.SetLanguage("zh-Hans");
        fixture.State.Exiting=false; window = OpenSettings(fixture); view = window.SettingsPage;
        failSaves = true;
        lower = Find<CheckBox>(window, "LowerOtherAudio"); lower.IsChecked = false; Press(lower);
        check(lower.IsChecked == true && fixture.State.Config.LowerOtherAudio
            && Find<TextBlock>(window, "LowerOtherAudioError").Text!.StartsWith(L10n.Get("MainWindow.SaveFailed")),
            "failed other-audio save restores its switch and shows the local field error");
        polish = Find<CheckBox>(window, "Polish"); polish.IsChecked = true; Press(polish);
        SelectAppearance(window, AppearanceMode.Light);
        check(!fixture.State.Config.Polish && polish.IsChecked == false && fixture.State.Config.Theme == AppearanceMode.Dark
            && Find<TextBlock>(window, "PolishError").Text!.StartsWith(L10n.Get("MainWindow.SaveFailed"))
            && Find<TextBlock>(window, "AppearanceError").Text!.Length > 0,
            "failed writes restore only the changed controls and leave persistent field errors");
        failSaves = false;
        int prepared = 0; fixture.State.SettingsCommitted = () => prepared++;
        SelectAppearance(window, AppearanceMode.Light);
        check(prepared == 0, "appearance changes do not prepare a connection");
        var streaming = Find<CheckBox>(window, "StreamingOutput"); streaming.IsChecked = true; Press(streaming);
        check(prepared == 1 && fixture.State.Config.StreamingOutput, "streaming changes persist and prepare the new connection mode");
        check(window.TranscriptionPage.Options.StreamingOutput.IsChecked == true, "the transcription panel observes settings changes through the same configuration");
        window.SettingsPage.Capture_Click(null, new RoutedEventArgs());
        check(fixture.Shortcuts.Suspended, "shortcut capture suspends dictation");
        fixture.Shortcuts.Completed?.Invoke(new ShortcutBinding([0x22]), null);
        check(fixture.State.Config.Shortcut == "34" && Persisted(fixture).Shortcut == "34" && !fixture.Shortcuts.Suspended,
            "releasing the captured shortcut commits and resumes it immediately");
        failSaves = true;
        window.SettingsPage.Capture_Click(null, new RoutedEventArgs()); fixture.Shortcuts.Completed?.Invoke(new ShortcutBinding([0x21]), null);
        check(fixture.State.Config.Shortcut == "34" && fixture.Shortcuts.Binding == "34", "shortcut write failure restores the old registered binding and configuration");
        failSaves = false;
        fixture.Shortcuts.Rejected = "33";
        window.SettingsPage.Capture_Click(null, new RoutedEventArgs()); fixture.Shortcuts.Completed?.Invoke(new ShortcutBinding([0x21]), null);
        check(fixture.State.Config.Shortcut == "34", "occupied shortcut is not saved"); fixture.Shortcuts.Rejected = null;
        SelectMicrophone(window, "usb"); window.SettingsPage.TestMicrophone_Click(null, new RoutedEventArgs());
        var first = fixture.Sources[^1]; SelectMicrophone(window, "airpods");
        check(first.Disposed && fixture.Sources[^1].Started && fixture.State.Config.MicrophoneId == "airpods" && fixture.Shortcuts.Suspended,
            $"changing a microphone releases the tested device, persists the new one and restarts the explicit test (disposed={first.Disposed}, latest={fixture.Sources[^1].Started}, device={fixture.State.Config.MicrophoneId}, paused={fixture.Shortcuts.Suspended}, activity={fixture.State.SettingsActivity}, count={fixture.Sources.Count})");
        int sourcesBeforeLanguage=fixture.Sources.Count;
        L10n.SetLanguage("en");Pump();
        check(window.SettingsPage.MicrophoneTest.IsRunning && fixture.Sources.Count==sourcesBeforeLanguage && !fixture.Sources[^1].Disposed,
            "language changes refresh device labels without stopping or reopening the active microphone test");
        fixture.Devices.Fails=true;L10n.SetLanguage("zh-Hant");Pump();
        check(Find<Button>(window,"TestMicrophoneButton").IsEnabled && window.SettingsPage.MicrophoneTest.IsRunning,
            "device enumeration failure during a language switch still leaves Stop test usable");
        fixture.Devices.Fails=false;L10n.SetLanguage("zh-Hans");Pump();
        Deactivate(window);
        check(fixture.Sources.All(s => s.Disposed) && !fixture.Shortcuts.Suspended, "deactivation releases the microphone and resumes shortcuts");
        window.SettingsPage.Capture_Click(null, new RoutedEventArgs()); Deactivate(window);
        check(!fixture.Shortcuts.IsCapturing && !fixture.Shortcuts.Suspended, "deactivation cancels capture without disabling the saved shortcut");
        var key = Find<TextBox>(window, "ApiKey"); var test = Find<Button>(window, "TestConnectionButton");
        Press(Find<Button>(window, "ReplaceKey")); key.Text = " next-sample-key "; Press(test); Pump();
        check(fixture.Keys.Key == "sample-key" && fixture.Shortcuts.Suspended && !test.IsEnabled && !streaming.IsEnabled,
            "connection testing retains the old key and suspends new dictation and model edits");
        SelectAppearance(window, AppearanceMode.Dark);
        fixture.Connection.Finish(result: new(false)); Pump();
        check(fixture.Keys.Key == "next-sample-key" && Persisted(fixture).Theme == AppearanceMode.Dark && !fixture.Shortcuts.Suspended
            && Find<Control>(window, "KeyWarningDot").IsVisible, "ASR success saves even with unavailable correction, preserving changes made while testing");
        CloseSettings(window);
        KeySubmissionChecks(check);
        SettingsRedesignChecks(check);
        DiagnosticExportChecks(check);
        PerformanceBehaviourChecks(check);
        BusySettingsChecks(check);
        L10n.SetLanguage("zh-Hans"); ((App)Application.Current!).Themes.Apply(AppearanceMode.System);
    }

    static void DiagnosticFeedbackViewportChecks(Action<bool, string> check)
    {
        foreach (var language in L10n.Languages)
        foreach (bool minimum in new[] { false, true })
        {
            L10n.SetLanguage(language.Culture);
            var fixture = NewFixture(Data.Empty); var window = OpenSettings(fixture);
            try
            {
                if (minimum) { window.Width = window.MinWidth; window.Height = window.MinHeight; Pump(); }
                var scroll = Find<ScrollViewer>(window, "SettingsScroll");
                scroll.ScrollToEnd(); Pump();
                Find<Button>(window, "ExportDiagnosticsButton").Focus();
                var status = Find<TextBlock>(window, "DiagnosticsStatus");
                object? focusBeforeReveal = null;
                status.PropertyChanged += (_, e) =>
                {
                    if (e.Property == Visual.IsVisibleProperty && e.NewValue is true)
                        focusBeforeReveal = window.FocusManager?.GetFocusedElement();
                };
                LocalDiagnostics.Record(fixture.State.Folder, new(DiagnosticArea.Runtime, DiagnosticCode.Started));
                var choice = new TaskCompletionSource<string?>();
                var exporting = window.SettingsPage.ExportDiagnosticsAsync(() => choice.Task); Pump();
                choice.SetResult(Path.Combine(fixture.State.Folder, "visible-feedback.zip"));
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!exporting.IsCompleted && DateTime.UtcNow < deadline) { Pump(); Thread.Sleep(1); }
                if (!exporting.IsCompleted) throw new TimeoutException("Diagnostic feedback fixture did not finish");
                var result = exporting.GetAwaiter().GetResult(); Pump();
                var position = status.TranslatePoint(default, scroll)!.Value;
                check(result is { Complete: true } && status.IsVisible && position.Y >= 0
                    && position.Y + status.Bounds.Height <= scroll.Viewport.Height,
                    "real diagnostic export feedback stays inside the viewport after initially scrolling to the bottom: " + language.Culture + (minimum ? "/minimum" : "/default"));
                check(ReferenceEquals(window.FocusManager?.GetFocusedElement(), focusBeforeReveal) && window.SelectedPage == MainPage.Settings,
                    "revealing diagnostic feedback does not add a focus or page change: " + language.Culture + (minimum ? "/minimum" : "/default"));
                scroll.ScrollToHome(); Pump(); window.Hide(); Pump();
                window.HistoryMessage(() => L10n.Get("AudioDucking.RestoreFailed")); Pump();
                check(!window.IsVisible && window.Toast.IsVisible && window.Feedback.Text == L10n.Get("AudioDucking.RestoreFailed"),
                    "delivery warning is retained without opening the main window: " + language.Culture);
                L10n.SetLanguage(language.Culture == "en" ? "zh-Hant" : "en"); Pump();
                check(window.Feedback.Text == L10n.Get("AudioDucking.RestoreFailed") && !window.IsVisible,
                    "retained delivery warning follows a language switch without stealing focus");
                L10n.SetLanguage(language.Culture); Pump();
                var hiddenOffset = scroll.Offset;
                window.SettingsPage.SetDiagnosticStatus(SettingsView.DiagnosticExportState.Failed); Pump();
                check(scroll.Offset == hiddenOffset && !window.IsVisible,
                    "hidden settings do not scroll or reopen for diagnostic feedback: " + language.Culture + (minimum ? "/minimum" : "/default"));
            }
            finally { CloseSettings(window); }
        }
        L10n.SetLanguage("zh-Hans");
    }

    static void DiagnosticExportChecks(Action<bool, string> check)
    {
        var fixture = NewFixture(Data.Empty); var window = OpenSettings(fixture); var view = window.SettingsPage;
        void Finish(Task task)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!task.IsCompleted && DateTime.UtcNow < deadline) { Pump(); Thread.Sleep(1); }
            if (!task.IsCompleted) throw new TimeoutException("Diagnostic export fixture did not finish");
            task.GetAwaiter().GetResult(); Pump();
        }
        try
        {
            view.TestMicrophone_Click(null, new RoutedEventArgs()); Pump(); bool selected = false;
            Finish(view.ExportDiagnosticsAsync(() => { selected = true; return Task.FromResult<string?>(null); }));
            check(!Find<Button>(window, "ExportDiagnosticsButton").IsEnabled && !selected && view.MicrophoneTest.IsRunning,
                "diagnostic export is disabled during microphone testing and cannot open a chooser");
            view.TestMicrophone_Click(null, new RoutedEventArgs()); Pump();
            view.SetDiagnosticStatus(SettingsView.DiagnosticExportState.Complete);
            string? previous = Find<TextBlock>(window, "DiagnosticsStatus").Text;
            var choosing = new TaskCompletionSource<string?>(); var cancelled = view.ExportDiagnosticsAsync(() => choosing.Task); Pump();
            check(fixture.State.TransferringData && fixture.Shortcuts.Suspended && !Find<Button>(window, "ExportDiagnosticsButton").IsEnabled,
                "file selection holds the existing activity gate and suspends dictation");
            choosing.SetResult(null); Finish(cancelled);
            check(!fixture.State.TransferringData && !fixture.Shortcuts.Suspended && Find<Button>(window, "ExportDiagnosticsButton").IsEnabled
                && Find<TextBlock>(window, "DiagnosticsStatus").Text == previous,
                "cancelling the diagnostic chooser restores controls and preserves prior feedback");
            string missing = Path.Combine(fixture.State.Folder, "missing", "diagnostics.zip");
            Finish(view.ExportDiagnosticsAsync(() => Task.FromResult<string?>(missing)));
            check(!fixture.State.TransferringData && !fixture.Shortcuts.Suspended && Find<Button>(window, "ExportDiagnosticsButton").IsEnabled
                && Find<TextBlock>(window, "DiagnosticsStatus").Text == L10n.Get("Diagnostics.Failed"),
                "a real diagnostic save failure releases the activity gate and restores shortcuts and button");
            string destination = Path.Combine(fixture.State.Folder, "feedback.zip");
            Finish(view.ExportDiagnosticsAsync(() => Task.FromResult<string?>(destination)));
            check(File.Exists(destination) && !fixture.State.TransferringData && !fixture.Shortcuts.Suspended
                && Find<TextBlock>(window, "DiagnosticsStatus").Text == L10n.Get("Diagnostics.Saved"),
                "a real diagnostic ZIP save reports success and releases the same activity gate");
        }
        finally { CloseSettings(window); }
    }

    static void KeySubmissionChecks(Action<bool, string> check)
    {
        foreach (string? old in new string?[] { null, "sample-key" })
        {
            var fixture = NewFixture(Data.Empty, savedKey: old); var w = OpenSettings(fixture);
            var key = Find<TextBox>(w, "ApiKey"); var test = Find<Button>(w, "TestConnectionButton");
            if (old is not null) Press(Find<Button>(w, "ReplaceKey"));
            key.Text = ""; Pump();
            check(!test.IsEnabled, "empty candidate cannot rewrite a saved key");
            w.SettingsPage.TestConnection_Click(null, new RoutedEventArgs());
            check(fixture.State.SettingsActivity == SettingsActivity.None && fixture.Keys.Key == old, "empty candidate never starts credential testing or writing");
            key.Text = "rejected-key"; Press(test); fixture.Connection.Finish(new IOException("Invalid rejected-key")); Pump();
            check(fixture.Keys.Key == old && !Find<TextBlock>(w, "Feedback").Text!.Contains("rejected-key"), "failed ASR test never saves or reveals the candidate key");
            Press(test); fixture.Connection.Finish(new RecognitionAuthorizationException("InvalidApiKey: opaque provider detail")); Pump();
            foreach (var language in L10n.Languages)
            {
                L10n.SetLanguage(language.Culture); Pump();
                check(fixture.Keys.Key == old && Find<TextBlock>(w, "Feedback").Text == L10n.Format(old is null ? "Settings.FirstKeyFailed" : "Settings.KeyFailed", L10n.Get("Settings.KeyInvalidOrForbidden")),
                    language.Culture + ": authorization failure explains the key problem without changing saved credentials");
            }
            L10n.SetLanguage("zh-Hans");
            Press(test); fixture.Connection.Finish(new IOException("Invalid API Key")); Pump();
            check(Find<TextBlock>(w, "Feedback").Text!.Contains("Invalid API Key") && fixture.Keys.Key == old,
                "unclassified server text is preserved, never guessed from English wording");
            Press(test); fixture.Connection.Finish(new OperationCanceledException()); Pump();
            check(fixture.Keys.Key == old && !fixture.Shortcuts.Suspended, "test timeout preserves credentials and releases the shortcut pause");
            Press(test); failSaves = true; fixture.Connection.Finish(); Pump(); failSaves = false;
            check(fixture.Keys.Key == old && Find<TextBlock>(w, "Feedback").Text!.StartsWith(L10n.Get("ShortcutWindow.SaveFailed")), "settings write failure rolls the tested key back");
            Press(test); w.SettingsPage.Leave(); fixture.Connection.Finish(); Pump();
            check(fixture.Keys.Key == old && !fixture.Shortcuts.Suspended, "leaving settings cancels a test and a late successful completion cannot save");
            w.SettingsPage.Enter(); key.Text = "accepted-key"; Press(test); fixture.Connection.Finish(); Pump();
            check(fixture.Keys.Key == "accepted-key" && string.IsNullOrEmpty(key.Text) && Find<TextBlock>(w, "Feedback").Text == L10n.Get("Settings.KeyVerified"), "successful testing saves and clears the candidate field");
            CloseSettings(w);
        }
    }

    static void SettingsRedesignChecks(Action<bool, string> check)
    {
        // First-time empty key state hides Cancel, while replacement editing state shows Cancel and never pre-fills the saved key.
        var emptyFixture = NewFixture(Data.Empty, savedKey: null);
        var emptyWin = OpenSettings(emptyFixture);
        check(emptyWin.SettingsPage.IsEditingKey && !Find<Button>(emptyWin, "CancelKeyButton").IsVisible,
            "first-time empty API key editor hides Cancel when no saved key exists");
        Press(Find<Button>(emptyWin, "GetApiKeyButton"));
        check(emptyFixture.OpenedUrls.SequenceEqual([AppState.BailianApiKeyUrl]),
            "settings Get API key button opens the official Bailian console https:// URL through the safe recorder");
        CloseSettings(emptyWin);

        // Replace -> Reveal -> Failed test -> Cancel closed-loop restores configured state and preserves original key.
        var savedFixture = NewFixture(Data.Populated, savedKey: "original-saved-key");
        var w = OpenSettings(savedFixture);
        var view = w.SettingsPage;
        var keyBox = Find<TextBox>(w, "ApiKey");
        var cancelBtn = Find<Button>(w, "CancelKeyButton");
        var testBtn = Find<Button>(w, "TestConnectionButton");

        check(!view.IsEditingKey && Find<Control>(w, "KeyConfiguredActions").IsVisible && string.IsNullOrEmpty(keyBox.Text),
            "configured settings starts in display mode without reading the saved key into ApiKey");

        Press(Find<Button>(w, "ReplaceKey")); Pump();
        var keyReveal = keyBox.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(b => b.Name == "PART_RevealButton");
        var keyTestHint = Find<TextBlock>(w, "KeyTestHint");
        check(view.IsEditingKey && cancelBtn.IsVisible && string.IsNullOrEmpty(keyBox.Text) && !keyBox.RevealPassword
            && keyTestHint.IsEffectivelyVisible && keyTestHint.Text == L10n.Get("Settings.KeyTestHint"),
            "clicking Replace enters editing mode with empty masked input, visible Cancel button and always-visible billing/privacy test hint");

        keyBox.Text = "wrong-candidate";
        keyReveal.IsChecked = true; Pump();
        check(keyBox.RevealPassword, "API key reveal button unmasks temporary candidate input");
        Deactivate(w);
        check(!keyBox.RevealPassword && keyBox.Text == "wrong-candidate",
            "window deactivation masks API key reveal state without discarding in-progress candidate text");
        keyReveal.IsChecked = true; Pump();
        Press(testBtn);
        savedFixture.Connection.Finish(new RecognitionAuthorizationException("InvalidApiKey")); Pump();
        check(Find<Control>(w, "KeyFeedbackPanel").IsVisible && keyBox.Classes.Contains("keyError"),
            "failed candidate test surfaces inline error styling");

        Press(cancelBtn); Pump();
        check(!view.IsEditingKey && Find<Control>(w, "KeyConfiguredActions").IsVisible
            && !keyBox.RevealPassword && string.IsNullOrEmpty(keyBox.Text)
            && !Find<Control>(w, "KeyFeedbackPanel").IsVisible && !keyBox.Classes.Contains("keyError")
            && savedFixture.Keys.Key == "original-saved-key",
            "clicking Cancel discards temporary key input, resets password reveal, clears errors and preserves the saved key");

        // Reveal state and temporary text reset on page switch (Leave), window hide, and successful save.
        Press(Find<Button>(w, "ReplaceKey"));
        keyBox.Text = "leave-candidate"; keyReveal.IsChecked = true; Pump();
        w.ShowDictionary(); Pump();
        check(!view.IsEditingKey && !keyBox.RevealPassword && string.IsNullOrEmpty(keyBox.Text),
            "switching away from Settings resets API key reveal state and clears temporary text");

        w.ShowSettings(); Pump();
        Press(Find<Button>(w, "ReplaceKey"));
        keyBox.Text = "hide-candidate"; keyReveal.IsChecked = true; Pump();
        w.Hide(); Pump();
        check(!view.IsEditingKey && !keyBox.RevealPassword && string.IsNullOrEmpty(keyBox.Text),
            "hiding the main window resets API key reveal state and clears temporary text");

        w.Show(); w.ShowSettings(); Pump();
        Press(Find<Button>(w, "ReplaceKey"));
        keyBox.Text = "verified-new-key"; keyReveal.IsChecked = true; Pump();
        Press(testBtn);
        savedFixture.Connection.Finish(); Pump();
        check(!view.IsEditingKey && !keyBox.RevealPassword && string.IsNullOrEmpty(keyBox.Text)
            && savedFixture.Keys.Key == "verified-new-key",
            "saving a verified API key resets password reveal and clears temporary input");
        CloseSettings(w);

        // macOS shortcut subtitle dynamically appends Fn + Up / Fn + Down hint; Windows does not.
        foreach (var kind in new[] { PlatformKind.MacOS, PlatformKind.Windows })
        {
            var scState = new AppState(Path.Combine(isolated, "sc-" + kind), ((App)Application.Current!).Themes, new Settings { Shortcut = "33" }, () => Now)
            {
                Platform = kind, Keys = new FakeKeys("k"), Microphones = () => [],
                LevelSource = _ => new FakeLevelSource(0), SaveSettings = (_, _) => { }, Hotkeys = new FakeShortcuts(),
            };
            scState.Load();
            var scWin = new MainWindow(scState);
            scWin.ShowSettings(); scWin.Show(); Pump();
            var hint = Find<TextBlock>(scWin, "ShortcutToggleHint");
            check(hint.Text == L10n.Get(kind == PlatformKind.MacOS ? "ShortcutWindow.ToggleHintMacPageUp" : "ShortcutWindow.ToggleHint"),
                kind + ": PageUp shortcut subtitle matches platform MacBook Fn + Up rule");
            scState.UpdateShortcut("34"); Pump();
            check(hint.Text == L10n.Get(kind == PlatformKind.MacOS ? "ShortcutWindow.ToggleHintMacPageDown" : "ShortcutWindow.ToggleHint"),
                kind + ": PageDown shortcut subtitle matches platform MacBook Fn + Down rule");
            scState.UpdateShortcut("116"); Pump();
            check(hint.Text == L10n.Get("ShortcutWindow.ToggleHint"),
                kind + ": non-PageUp/PageDown shortcut uses standard subtitle");
            scState.Exiting = true; scWin.Close();
        }

        // 20-segment acoustic LED meter zones, dBFS readout, live status transitions, a11y live settings and Reduce Motion behaviour.
        bool reduceMotion = false;
        DateTimeOffset meterClock = Now;
        var meterDevices = new FakeDevices();
        var meterState = new AppState(Path.Combine(isolated, "meter-motion"), ((App)Application.Current!).Themes, new Settings(), () => meterClock)
        {
            Platform = preview.Kind, Keys = new FakeKeys("k"), Microphones = meterDevices.List,
            LevelSource = _ => new FakeLevelSource(0), SaveSettings = (_, _) => { },
            ReduceMotion = () => reduceMotion, Hotkeys = new FakeShortcuts(),
        };
        meterState.Load();
        var meterWin = new MainWindow(meterState);
        meterWin.ShowSettings(); meterWin.Show(); Pump();
        var meterView = meterWin.SettingsPage;
        var micStatus = Find<TextBlock>(meterWin, "MicrophoneStatus");
        var micDbLabel = Find<TextBlock>(meterWin, "MicrophoneDbLabel");
        check(Find<StackPanel>(meterWin, "MicrophoneMeterLeds").Children.Count == SettingsView.MeterSegmentCount
            && !Find<Border>(meterWin, "MicrophoneMeter").IsVisible
            && micStatus.Text == L10n.Get("Settings.MicrophoneTestSubtitle")
            && Avalonia.Automation.AutomationProperties.GetLiveSetting(micStatus) == Avalonia.Automation.AutomationLiveSetting.Polite
            && Avalonia.Automation.AutomationProperties.GetLiveSetting(micDbLabel) == Avalonia.Automation.AutomationLiveSetting.Off,
            "20 LED meter segments are pre-built and hidden while idle, with Polite live setting only on discrete MicrophoneStatus");

        meterView.TestMicrophone_Click(null, new RoutedEventArgs()); Pump();
        check(Find<Border>(meterWin, "MicrophoneMeter").IsVisible && Find<Button>(meterWin, "TestMicrophoneButton").Classes.Contains("testing")
            && micStatus.Text == L10n.Get("MicrophoneTestSession.TestingLocally"),
            "starting microphone test reveals the 20-segment LED meter, switches button to Jade testing outline and shows live local-testing prompt");

        meterClock = meterClock.AddSeconds(3);
        meterView.MicrophoneTest.Tick(); Pump();
        check(micStatus.Text == L10n.Get("MicrophoneTestSession.NoSound"),
            "silent microphone test reaching the 3-second threshold displays MicrophoneTestSession.NoSound prompt");

        // Normal motion interpolates gradually toward -14 dB (~0.20 RMS) and transitions status to SoundDetected.
        meterView.FeedMeterRmsForTest(0.20f);
        check(meterView.LitMeterSegments is > 0 and < 16 && micStatus.Text == L10n.Get("MicrophoneTestSession.SoundDetected"),
            $"with animations enabled, first meter tick interpolates smoothly ({meterView.LitMeterSegments} segments) and updates status to SoundDetected");

        // Reduce motion jumps immediately to exact target dBFS and zone label without multi-tick smoothing.
        reduceMotion = true;
        meterView.FeedMeterRmsForTest(0f);
        check(meterView.LitMeterSegments == 0 && Find<TextBlock>(meterWin, "MicrophoneDbLabel").Text == L10n.Format("Settings.MeterWaiting", -54),
            "reduce motion snaps silent input immediately to 0 segments and -54 dB waiting label");
        meterView.FeedMeterRmsForTest(0.025f); // ~ -32 dBFS -> quiet zone
        check(meterView.LitMeterSegments is >= 8 and <= 10 && Find<TextBlock>(meterWin, "MicrophoneDbLabel").Text!.Contains("-32 dB"),
            "reduce motion snaps quiet speech immediately to emerald zone and dB readout");
        meterView.FeedMeterRmsForTest(MathF.Pow(10f, -14f / 20f)); // exact -14 dBFS -> 16 segments (14 emerald-jade + 2 amber)
        check(meterView.LitMeterSegments == 16 && Find<TextBlock>(meterWin, "MicrophoneDbLabel").Text == L10n.Format("Settings.MeterClear", -14),
            "reduce motion snaps -14 dB speech immediately to 16 lit segments and Clear input readout");
        meterView.FeedMeterRmsForTest(0.75f); // ~ -2.5 dBFS -> 20 segments (rose-red peak zone)
        check(meterView.LitMeterSegments >= 19 && Find<TextBlock>(meterWin, "MicrophoneDbLabel").Text!.Contains(L10n.Format("Settings.MeterPeak", -2)[..2]),
            "reduce motion snaps overload speech immediately to rose-red peak segments 19-20");

        meterState.Exiting = true; meterWin.Close();

        // Cross-platform 988x685 minimum-window layout guard across all 3 languages (including 3-key chord + macOS permissions + active meter + key editor).
        foreach (var kind in new[] { PlatformKind.MacOS, PlatformKind.Windows })
        {
            var minPerm = kind == PlatformKind.MacOS ? new FakePermissions(PermissionState.Granted, PermissionState.Missing, PermissionState.Granted) : null;
            var minState = new AppState(Path.Combine(isolated, "settings-min-" + kind), ((App)Application.Current!).Themes, new Settings { Shortcut = "CtrlAltSpace" }, () => Now)
            {
                Platform = kind, Keys = new FakeKeys("k"), Microphones = meterDevices.List,
                LevelSource = _ => new FakeLevelSource(0.2f), SaveSettings = (_, _) => { },
                Permissions = minPerm, Hotkeys = new FakeShortcuts(),
            };
            Seed(minState, Data.Populated);
            var minWin = new MainWindow(minState) { Width = 988, Height = 685 };
            minWin.ShowSettings(); minWin.Show();
            minWin.SettingsPage.TestMicrophone_Click(null, new RoutedEventArgs());
            minWin.SettingsPage.SetPreviewMeterDb(-14f);
            Pump();
            var settingsNavBar = Find<Button>(minWin, "SettingsNav").GetVisualDescendants().OfType<Border>().Single(x => x.Classes.Contains("navBar"));
            var homeNavBar = Find<Button>(minWin, "HomeNav").GetVisualDescendants().OfType<Border>().Single(x => x.Classes.Contains("navBar"));
            check(minWin.Classes.Contains("windowsFrame") == (kind == PlatformKind.Windows)
                && settingsNavBar.IsEffectivelyVisible == (kind == PlatformKind.Windows)
                && (kind != PlatformKind.Windows || (settingsNavBar.Bounds.Width == 3 && settingsNavBar.Bounds.Height == 16 && UsesToken(settingsNavBar.Background, minWin, "Accent")))
                && !homeNavBar.IsVisible,
                $"navigation selection indicator matches {kind} frame convention on SettingsNav");
            foreach (var lang in L10n.Languages)
            {
                L10n.SetLanguage(lang.Culture); Pump();
                var configuredIssues = LayoutIssues(minWin, $"settings-min-configured/{kind}/{lang.Culture}").ToList();
                check(configuredIssues.Count == 0, $"988x685 settings configured state fits cleanly on {kind} in {lang.Culture}: " + string.Join("; ", configuredIssues));
            }
            minWin.SettingsPage.TestMicrophone_Click(null, new RoutedEventArgs());
            Press(Find<Button>(minWin, "ReplaceKey"));
            Find<TextBox>(minWin, "ApiKey").Text = "sk-verbic-candidate-8f3a";
            Pump();
            foreach (var lang in L10n.Languages)
            {
                L10n.SetLanguage(lang.Culture); Pump();
                var editingIssues = LayoutIssues(minWin, $"settings-min-editing/{kind}/{lang.Culture}").ToList();
                check(editingIssues.Count == 0, $"988x685 settings key-editing state fits cleanly on {kind} in {lang.Culture}: " + string.Join("; ", editingIssues));
            }
            L10n.SetLanguage("zh-Hans"); Pump();
            minState.Exiting = true; minWin.Close();
        }
    }

    static void BusySettingsChecks(Action<bool, string> check)
    {
        var fixture = NewFixture(Data.Populated, busy: true); var w = OpenSettings(fixture);
        foreach (string name in new[] { "CaptureButton", "ResetShortcut", "Microphones", "LowerOtherAudio", "RecordingSounds", "StreamingOutput", "Polish", "ContextEnhancement", "ApiKey", "TestConnectionButton", "TestMicrophoneButton", "ExportBackupButton", "RestoreBackupButton", "Retention", "ClearButton" })
            check(!Find<Control>(w, name).IsEnabled, "active dictation disables " + name);
        check(!w.TranscriptionPage.Options.StreamingOutput.IsEnabled && !w.TranscriptionPage.Options.Polish.IsEnabled && !w.TranscriptionPage.Options.ContextEnhancement.IsEnabled,"both recognition entry points use the active-dictation gate");
        w.ShowDictionary(); Pump();
        var wordCard = w.DictionaryPage.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("wordCard"));
        var editWordBtn = wordCard.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "EditWordButton");
        var deleteWordBtn = wordCard.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DeleteWordButton");
        check(!editWordBtn.IsEnabled && !deleteWordBtn.IsEnabled, "active dictation disables inline word hover edit/delete buttons");
        w.ShowSettings(); Pump();
        SelectAppearance(w, AppearanceMode.Dark);
        check(fixture.State.Config.Theme == AppearanceMode.Dark && Find<ComboBox>(w, "LanguagePicker").IsEnabled && !fixture.Shortcuts.Suspended,
            "active dictation allows language and appearance and keeps the stop shortcut available");
        ((FakeDictation)fixture.State.Dictation!).IsIdle = true; ((FakeDictation)fixture.State.Dictation!).Raise();
        check(Find<Button>(w, "CaptureButton").IsEnabled && Find<CheckBox>(w, "StreamingOutput").IsEnabled
            && editWordBtn.IsEnabled && deleteWordBtn.IsEnabled, "return to idle unlocks settings and dictionary word actions");
        CloseSettings(w);
    }

    static void HomeBehaviour(Action<bool,string> check)
    {
        var fixture=NewFixture(Data.Retry);var w=new MainWindow(fixture.State);w.Show();Pump();
        check(w.SelectedPage==MainPage.Transcription && w.TranscriptionPage.IsVisible && !w.SettingsPage.IsVisible && !w.DictionaryPage.IsVisible,"main window starts on transcriptions");
        check(w.HistoryPage.Rows.Count==fixture.State.History.Entries.Count && w.FindControl<TextBox>("HomeScratch") is null,"transcriptions use the full history and have no scratch input");
        check(w.TranscriptionPage.FindControl<Border>("RetryBanner") is null
            && w.HistoryPage.Rows.Any(r=>r.CanRetry), "failed recordings stay available in history without a transcription retry banner");

        // Reuse the same window while changing all mode combinations, context and language.
        var originalConfig = fixture.State.Config;
        var modeLabel = Find<TextBlock>(w.TranscriptionPage, "ModeLabel");
        foreach (var (streaming, polish, key) in new[]
        {
            (false, true, "Recognition.BatchPolished"), (false, false, "Recognition.BatchVerbatim"),
            (true, true, "Recognition.StreamingPolished"), (true, false, "Recognition.StreamingVerbatim"),
        })
        foreach (bool context in new[] { true, false })
        {
            UseSettings(fixture, s => s with { StreamingOutput = streaming, Polish = polish, ContextEnhancement = context });
            foreach (var language in L10n.Languages)
            {
                L10n.SetLanguage(language.Culture); Pump();
                string expected = context ? L10n.Format("Recognition.ModeWithContext", L10n.Get(key)) : L10n.Get(key);
                check(modeLabel.Text == expected,
                    $"mode label refreshes all segments in {language.Culture}: {key}, context={context}");
                foreach (bool minimum in new[] { false, true })
                {
                    w.Width = minimum ? 988 : 1080; w.Height = minimum ? 685 : 750; Pump();
                    var issues = LayoutIssues(w, "mode-context").ToList();
                    check(issues.Count == 0,
                        $"mode label fits {language.Culture}: {key}, context={context}, minimum={minimum}: " + string.Join("; ", issues));
                }
            }
        }
        UseSettings(fixture, _ => originalConfig);
        L10n.SetLanguage("zh-Hans"); w.Width = 1080; w.Height = 750; Pump();

        w.TranscriptionPage.ModePopup.IsOpen = true; Pump();
        check(w.TranscriptionPage.Options.ShowSettingsLink && Find<Button>(w.TranscriptionPage.Options, "ViewSettingsButton").IsVisible
            && !w.SettingsPage.Options.ShowSettingsLink && !Find<Button>(w.SettingsPage.Options, "ViewSettingsButton").IsVisible,
            "recognition options show the Settings jump link only in the quick popover, not inside SettingsView");
        Press(Find<Button>(w.TranscriptionPage.Options, "ViewSettingsButton")); Pump();
        check(!w.TranscriptionPage.ModePopup.IsOpen && w.SelectedPage == MainPage.Settings,
            "clicking the popover's full recognition options button closes the popover and opens Settings");
        w.ShowTranscription(); Pump();

        w.ShowSettings();Pump();w.SettingsPage.TestMicrophone_Click(null,new RoutedEventArgs());
        check(w.SettingsPage.MicrophoneTest.IsRunning,"settings page can start an explicit local test");
        w.ShowDictionary();Pump();
        check(w.DictionaryPage.IsVisible && !w.SettingsPage.IsVisible && !w.SettingsPage.MicrophoneTest.IsRunning && !fixture.Shortcuts.Suspended,"navigation away from settings releases its operation");
        w.ShowTranscription();w.ShowToast(()=>L10n.Get("HistoryView.Copied"));Pump();
        check(w.Toast.IsVisible && !w.SettingsPage.IsVisible,"feedback uses a transient overlay without changing the selected page");
        w.Hide();Pump();
        check(!w.Toast.IsVisible,"hiding the main window immediately clears an active toast");
        w.Show();Pump();
        check(!w.Toast.IsVisible,"reopening the main window does not resurrect a stale toast");
        var popup=w.TranscriptionPage.ModePopup;
        var normal=popup.Child;
        popup.Child=new Grid {Width=200,Height=80,Children={new TextBlock {Name="OverlapA",Text="Probe"},new TextBlock {Name="OverlapB",Text="Probe"}}};
        popup.IsOpen=true;Pump();
        check(PlacementIssues(w,"popup probe").Any(i=>i.Contains("OverlapA") && i.Contains("overlaps")),"layout checks inspect overlapping text inside popup hosts");
        popup.IsOpen=false;popup.Child=normal;

        fixture.State.Exiting=true;w.Close();

        // Status pill three-state transition, external URL recorder safety, MacBook Fn hint, and restored-history missing-key banner.
        var permProbe = new FakePermissions(PermissionState.Granted, PermissionState.Missing, PermissionState.Granted);
        var onboarding = NewFixture(Data.Empty, savedKey: null, permissions: permProbe);
        // Inject the permission probe explicitly even on Windows headless runs so the shared three-state pill logic is verified on both heads.
        var triState = new AppState(Path.Combine(onboarding.State.Folder, "tri"), ((App)Application.Current!).Themes, new Settings(), () => Now)
        {
            Platform = PlatformKind.MacOS, Keys = onboarding.Keys, Microphones = onboarding.Devices.List,
            LevelSource = _ => new FakeLevelSource(0.2f), SaveSettings = (_, key) => onboarding.Keys.Save(key),
            Permissions = permProbe, OpenExternalUrl = url => onboarding.OpenedUrls.Add(url), Hotkeys = onboarding.Shortcuts,
        };
        triState.Load();
        triState.ConnectionState = StandbyState.Unconfigured;
        var triWindow = new MainWindow(triState);
        triWindow.Show(); Pump();
        var statusButton = Find<Button>(triWindow.TranscriptionPage, "StatusButton");
        var statusLabel = Find<TextBlock>(triWindow.TranscriptionPage, "ConnectionLabel");
        check(statusLabel.Text == L10n.Get("Transcription.StatusPermissions") && statusButton.Classes.Contains("warning") && statusButton.Classes.Contains("actionable"),
            "status pill shows amber permissions state when any macOS permission is missing");
        var standalonePage = new TranscriptionView();
        int standalonePerm = 0;
        standalonePage.PermissionsRequested += () => standalonePerm++;
        standalonePage.Initialize(triState);
        Press(Find<Button>(standalonePage, "StatusButton"));
        check(standalonePerm == 1, "clicking the missing-permissions status pill requests the permission guide");
        standalonePage.Dispose();

        permProbe.States[AppPermission.InputMonitoring] = PermissionState.Granted;
        triWindow.TranscriptionPage.RefreshState(); Pump();
        check(statusLabel.Text == L10n.Get("Transcription.StatusMissingKey") && statusButton.Classes.Contains("warning") && statusButton.Classes.Contains("actionable")
            && Find<Border>(triWindow.TranscriptionPage, "OnboardingKeyCard").IsVisible,
            "granting all permissions transitions the status pill to amber missing-key state and shows the API key onboarding card");

        Press(Find<Button>(triWindow.TranscriptionPage, "BailianGuideLink"));
        check(onboarding.OpenedUrls.SequenceEqual([AppState.BailianApiKeyUrl]),
            "clicking the Bailian guide link records the official console https:// URL without launching a browser");
        check(!triState.OpenHttpsUrl("http://bailian.console.aliyun.com") && !triState.OpenHttpsUrl("file:///tmp/test")
            && !triState.OpenHttpsUrl("javascript:alert(1)") && !triState.OpenHttpsUrl("/relative")
            && onboarding.OpenedUrls.Count == 1,
            "external URL port rejects non-https and relative URLs");

        Press(statusButton); Pump();
        check(triWindow.SelectedPage == MainPage.Settings, "clicking the missing-key status pill navigates directly to Settings");
        triWindow.ShowTranscription(); Pump();

        onboarding.Keys.Save("verified-key");
        triState.ConnectionState = StandbyState.Available;
        triWindow.TranscriptionPage.RefreshState(); Pump();
        check(statusLabel.Text == L10n.Get("MainWindow.ReadyLabel") && !statusButton.Classes.Contains("warning") && !statusButton.Classes.Contains("actionable")
            && Find<StackPanel>(triWindow.TranscriptionPage, "ReadyEmptyPanel").IsVisible,
            "configuring the API key transitions the status pill to emerald Ready and shows the ready empty state");

        // MacBook Fn + Up / Down hint on macOS when shortcut includes PageUp (0x21) or PageDown (0x22).
        triState.UpdateShortcut("33"); Pump();
        var fnBadge = Find<Border>(triWindow.TranscriptionPage, "MacBookKeyHintBadge");
        var fnText = Find<TextBlock>(triWindow.TranscriptionPage, "MacBookKeyHint");
        check(fnBadge.IsVisible && fnText.Text == L10n.Get("Transcription.MacBookPageUpHint"), "macOS PageUp shortcut displays Fn + Up hint");
        triState.UpdateShortcut("34"); Pump();
        check(fnBadge.IsVisible && fnText.Text == L10n.Get("Transcription.MacBookPageDownHint"), "macOS PageDown shortcut displays Fn + Down hint");
        triState.UpdateShortcut("116"); Pump();
        check(!fnBadge.IsVisible, "non-PageUp/PageDown shortcut hides the MacBook Fn hint");
        triState.Exiting = true; triWindow.Close();
        onboarding.State.Exiting = true;

        // Restored backup / populated history without an API key shows the top missing-key banner.
        var restoredNoKey = NewFixture(Data.Populated, savedKey: null);
        var restoredWindow = new MainWindow(restoredNoKey.State);
        restoredWindow.Show(); Pump();
        var missingBanner = Find<Border>(restoredWindow.TranscriptionPage, "MissingKeyBanner");
        check(restoredWindow.HistoryPage.IsVisible && missingBanner.IsVisible && !Find<Border>(restoredWindow.TranscriptionPage, "OnboardingKeyCard").IsVisible,
            "populated history without an API key keeps history visible and shows the compact missing-key banner above it");
        Press(Find<Button>(restoredWindow.TranscriptionPage, "BannerBailianLink"));
        check(restoredNoKey.OpenedUrls.SequenceEqual([AppState.BailianApiKeyUrl]),
            "missing-key banner Get key action records the official Bailian console URL");
        Press(Find<Button>(restoredWindow.TranscriptionPage, "BannerConfigureKey")); Pump();
        check(restoredWindow.SelectedPage == MainPage.Settings, "missing-key banner configure button navigates to Settings");
        restoredNoKey.Keys.Save("restored-key");
        restoredNoKey.State.ConnectionState = StandbyState.Configured;
        restoredWindow.ShowTranscription(); Pump();
        check(!missingBanner.IsVisible, "saving an API key hides the missing-key banner above history");
        restoredNoKey.State.Exiting = true; restoredWindow.Close();

        // Cross-platform minimum-width guard: verify Windows 3-key chord ("Ctrl + Alt + Space") + the context segment at 988x685 in all languages,
        // keeping generous horizontal slack on macOS (>= 40 DIP) so wider Windows Segoe UI / Microsoft YaHei UI glyphs still fit cleanly (>= 12 DIP).
        double minHeaderSlack = Windows ? 12 : 40;
        foreach (var (key, standby, stateName) in new (string?, StandbyState, string)[]
        {
            ("sample-key", StandbyState.Configured, "ready"),
            ("sample-key", StandbyState.Connecting, "connecting"),
            (null, StandbyState.Unconfigured, "missing-key"),
            ("sample-key", StandbyState.Failed, "reconnect"),
        })
        {
            var chordFixture = NewFixture(key is null ? Data.Empty : Data.Populated, savedKey: key);
            chordFixture.State.ConnectionState = standby;
            UseSettings(chordFixture, s => s with { Shortcut = "CtrlAltSpace", ContextEnhancement = true });
            var chordWindow = new MainWindow(chordFixture.State) { Width = 988, Height = 685 };
            chordWindow.Show(); Pump();
            var heading = Find<TextBlock>(chordWindow.TranscriptionPage, "Heading");
            var statusBtn = Find<Button>(chordWindow.TranscriptionPage, "StatusButton");
            var modeBtn = Find<Button>(chordWindow.TranscriptionPage, "ModeButton");
            var summary = Find<TextBlock>(chordWindow.TranscriptionPage, "TodaySummary");
            foreach (var lang in L10n.Languages)
            {
                L10n.SetLanguage(lang.Culture); Pump();
                var issues = LayoutIssues(chordWindow, $"chord-min/{lang.Culture}/{stateName}").ToList();
                check(issues.Count == 0, $"988x685 minimum window fits Ctrl + Alt + Space + Context segment in {lang.Culture} ({stateName}): " + string.Join("; ", issues));
                double headingRight = heading.TranslatePoint(new Point(heading.Bounds.Width, 0), chordWindow)!.Value.X;
                double statusLeft = statusBtn.TranslatePoint(default, chordWindow)!.Value.X;
                double modeRight = modeBtn.TranslatePoint(new Point(modeBtn.Bounds.Width, 0), chordWindow)!.Value.X;
                double headerSlack = (chordWindow.ClientSize.Width - 24 - headingRight) - (modeRight - statusLeft);
                check(headerSlack >= minHeaderSlack,
                    $"988x685 header retains >= {minHeaderSlack:0} DIP horizontal slack in {lang.Culture} ({stateName}), actual {headerSlack:0.#} DIP");
                if (summary.IsVisible)
                {
                    double headingBottom = heading.TranslatePoint(new Point(0, heading.Bounds.Height), chordWindow)!.Value.Y;
                    double summaryTop = summary.TranslatePoint(default, chordWindow)!.Value.Y;
                    check(summaryTop >= headingBottom - 1 && Grid.GetColumnSpan(summary) == 2,
                        $"today summary sits on row 2 spanning both columns in {lang.Culture} ({stateName})");
                }
            }
            L10n.SetLanguage("zh-Hans"); Pump();
            chordFixture.State.Exiting = true; chordWindow.Close();
        }
    }

    static void DictionaryFeedbackBehaviour(Action<bool,string> check)
    {
        DictionaryOrderingBehaviour(check);
        var fixture = NewFixture(Data.Empty);
        var window = new MainWindow(fixture.State);
        window.Show(); window.ShowDictionary(); Pump();
        var view = window.DictionaryPage;

        string path = Path.Combine(Path.GetDirectoryName(fixture.SettingsPath)!, "import.csv");
        File.WriteAllText(path, "Verbic\nDashScope\nKeychain\n");
        view.ImportFile(path); Pump();
        check(fixture.State.Vocabulary.Words.SequenceEqual(new[] { "Verbic", "DashScope", "Keychain" }) && window.Toast.IsVisible,
            "dictionary import persists words and uses the shared toast");
        L10n.SetLanguage("en"); Pump();
        check(window.Feedback.Text == L10n.Format("DictionaryView.ImportSummary", 3, 0, 3)
            && Find<TextBlock>(view, "WordCount").Text == "3 entries",
            "dictionary count and active result toast follow a live language change");
        L10n.SetLanguage("zh-Hans"); Pump();

        // Daily mode click opens DictionaryWordWindow directly without triggering multi-select.
        var firstCard = view.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("wordCard"));
        var clickPt = Center(firstCard, window);
        window.MouseDown(clickPt, MouseButton.Left);
        window.MouseUp(clickPt, MouseButton.Left);
        Pump();
        check(!view.IsBatchMode && (view.WordList.SelectedItems?.Count ?? 0) == 0 && window.ActiveWordDialog is { IsVisible: true },
            "clicking a word pill in daily mode opens DictionaryWordWindow without multi-selecting");
        var editDialog = window.ActiveWordDialog!;
        check(Find<Button>(editDialog, "SaveEdit").IsDefault && Find<Button>(editDialog, "CancelEdit").IsCancel,
            "DictionaryWordWindow wires IsDefault and IsCancel");
        Find<TextBox>(editDialog, "Word").Text = "VerbicPro";
        Press(Find<Button>(editDialog, "SaveEdit")); Pump();
        check(window.ActiveWordDialog is null && fixture.State.Vocabulary.Words.SequenceEqual(new[] { "VerbicPro", "DashScope", "Keychain" })
            && window.Feedback.Text == L10n.Get("DictionaryView.WordSaved"),
            "saving from DictionaryWordWindow renames the entry in place and shows toast feedback");

        // Local real-time filter, Escape clear, empty-filter state, and auto-clear on window hide.
        var filterBox = Find<TextBox>(view, "FilterBox");
        var clearFilter = Find<Button>(view, "ClearFilterButton");
        var filterEmpty = Find<StackPanel>(view, "FilterEmptyState");
        check(!clearFilter.IsVisible && !filterEmpty.IsVisible && view.FilteredWords.Count == 3,
            "dictionary filter starts empty with all entries visible");
        filterBox.Text = "scope"; Pump();
        check(clearFilter.IsVisible && !filterEmpty.IsVisible && view.FilteredWords.SequenceEqual(new[] { "DashScope" })
            && fixture.State.Vocabulary.Words.Count == 3,
            "dictionary filter matches entries case-insensitively without mutating persisted words");
        filterBox.Text = "nonexistent-entry"; Pump();
        check(clearFilter.IsVisible && filterEmpty.IsVisible && !view.WordList.IsVisible && view.FilteredWords.Count == 0,
            "dictionary filter displays clean no-results state when nothing matches");
        Press(Find<Button>(view, "ClearFilterEmptyButton")); Pump();
        check(string.IsNullOrEmpty(filterBox.Text) && !clearFilter.IsVisible && !filterEmpty.IsVisible && view.WordList.IsVisible,
            "clearing from the empty filter state restores all dictionary pills");
        filterBox.Focus();
        filterBox.Text = "key"; Pump();
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); Pump();
        check(string.IsNullOrEmpty(filterBox.Text) && view.FilteredWords.Count == 3,
            "pressing Escape clears a non-empty dictionary filter");
        filterBox.Text = "key"; Pump();
        window.Hide(); Pump();
        check(string.IsNullOrEmpty(filterBox.Text) && view.FilteredWords.Count == 3,
            "hiding the main window clears the dictionary filter automatically");
        window.Show(); window.ShowDictionary(); Pump();

        // Dedicated batch manage mode: select-all, Jade selected styling, Escape exit, and destructive confirmation before deletion.
        Press(Find<Button>(view, "BatchManageButton")); Pump();
        var deleteBtn = Find<Button>(view, "DeleteSelection");
        check(view.IsBatchMode && !Find<Grid>(view, "AddBar").IsVisible && Find<StackPanel>(view, "BatchHeaderActions").IsVisible && !deleteBtn.IsEnabled,
            "entering batch manage mode shows batch toolbar with Delete selected disabled while nothing is checked");
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); Pump();
        check(!view.IsBatchMode && Find<Grid>(view, "AddBar").IsVisible,
            "pressing Escape with an empty filter exits batch manage mode");

        // Escape reaches the active dictionary page across focus states: sidebar navigation focus (as Windows FocusShownPage sets),
        // clicking BatchManageButton (whose container hides on click), and inside FilterBox (first Escape clears filter, second exits batch mode).
        Find<Button>(window, "DictionaryNav").Focus(); Pump();
        Press(Find<Button>(view, "BatchManageButton")); Pump();
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); Pump();
        check(!view.IsBatchMode && Find<Grid>(view, "AddBar").IsVisible,
            "pressing Escape while sidebar navigation holds focus exits batch manage mode");

        var batchBtnPt = Center(Find<Button>(view, "BatchManageButton"), window);
        window.MouseDown(batchBtnPt, MouseButton.Left);
        window.MouseUp(batchBtnPt, MouseButton.Left);
        Pump();
        check(view.IsBatchMode, "clicking BatchManageButton enters batch manage mode");
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); Pump();
        check(!view.IsBatchMode && Find<Grid>(view, "AddBar").IsVisible,
            "pressing Escape right after clicking BatchManageButton exits batch manage mode");

        Press(Find<Button>(view, "BatchManageButton")); Pump();
        filterBox.Focus();
        filterBox.Text = "key"; Pump();
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); Pump();
        check(string.IsNullOrEmpty(filterBox.Text) && view.IsBatchMode && view.FilteredWords.Count == 3,
            "pressing Escape in a non-empty filter during batch mode clears the filter first without exiting batch mode");
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); Pump();
        check(!view.IsBatchMode && filterBox.IsFocused && Find<Grid>(view, "AddBar").IsVisible,
            "pressing Escape again in the now-empty filter exits batch manage mode");

        Press(Find<Button>(view, "BatchManageButton")); Pump();
        // Guard against deleting hidden entries when filtering in batch mode:
        // check "VerbicPro", filter down to "DashScope", click Select All, confirm batch delete -> only "DashScope" is removed.
        view.WordList.SelectedItems!.Add("VerbicPro"); Pump();
        check(Find<TextBlock>(view, "SelectionCount").Text == L10n.Format("DictionaryView.SelectedCount", 1, 3),
            "batch mode tracks initial checked entry before filtering");
        filterBox.Text = "DashScope"; Pump();
        check(!deleteBtn.IsEnabled && Find<CheckBox>(view, "SelectAllCheckBox").IsChecked == false
            && Find<TextBlock>(view, "SelectionCount").Text == L10n.Format("DictionaryView.SelectedCount", 0, 1)
            && Find<TextBlock>(view, "DeleteSelectionText").Text == L10n.Format("DictionaryView.DeleteSelectedCount", 0),
            "filtering in batch mode intersects selection with visible matches and uses visible count as denominator");
        Press(Find<CheckBox>(view, "SelectAllCheckBox")); Pump();
        check(deleteBtn.IsEnabled && Find<CheckBox>(view, "SelectAllCheckBox").IsChecked == true
            && Find<TextBlock>(view, "SelectionCount").Text == L10n.Format("DictionaryView.SelectedCount", 1, 1)
            && Find<TextBlock>(view, "DeleteSelectionText").Text == L10n.Format("DictionaryView.DeleteSelectedCount", 1),
            "select-all under an active filter checks only the visible match");
        Press(deleteBtn); Pump();
        Press(Find<Button>(view.Confirmation!, "ApplyConfirmation")); Pump();
        filterBox.Text = ""; Pump();
        check(!fixture.State.Vocabulary.Words.Contains("DashScope") && fixture.State.Vocabulary.Words.SequenceEqual(new[] { "VerbicPro", "Keychain" }),
            "confirming batch deletion under a filter deletes the visible match while preserving hidden entries");

        Press(Find<Button>(view, "BatchManageButton")); Pump();
        Press(Find<CheckBox>(view, "SelectAllCheckBox")); Pump();
        var selectedCard = view.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("wordCard"));
        check(deleteBtn.IsEnabled && (view.WordList.SelectedItems?.Count ?? 0) == 2
            && UsesToken(selectedCard.Background, window, "Selected") && UsesToken(selectedCard.BorderBrush, window, "Accent"),
            "select-all checks every visible entry using Jade Selected background and Accent border");

        Press(deleteBtn); Pump();
        check(view.Confirmation is { IsVisible: true, Destructive: true } && fixture.State.Vocabulary.Words.Count == 2,
            "clicking Delete selected opens a destructive ConfirmationWindow before mutating the store");
        Press(Find<Button>(view.Confirmation!, "CancelConfirmation")); Pump();
        check(view.Confirmation is null && fixture.State.Vocabulary.Words.Count == 2 && view.IsBatchMode,
            "cancelling batch deletion keeps entries and stays in batch mode");

        Press(deleteBtn); Pump();
        Press(Find<Button>(view.Confirmation!, "ApplyConfirmation")); Pump();
        check(fixture.State.Vocabulary.Words.Count == 0 && !view.IsBatchMode && view.EmptyHint.IsVisible && window.Toast.IsVisible,
            "confirming batch deletion removes checked entries, exits batch mode and presents empty state with toast");

        // Minimum-width (988x685) horizontal slack guard across all languages for daily & batch headers/toolbars.
        fixture.State.Vocabulary.Add(["Verbic", "DashScope", "Keychain"]);
        window.Width = window.MinWidth; window.Height = window.MinHeight;
        view.Refresh(); Pump();
        double minSlack = Windows ? 16 : 36;
        foreach (var lang in L10n.Languages)
        {
            L10n.SetLanguage(lang.Culture); Pump();
            view.ExitBatchMode(); Pump();
            var dailyIssues = LayoutIssues(window, $"dict-min-daily/{lang.Culture}").ToList();
            double headingRight = Find<TextBlock>(view, "Heading").TranslatePoint(new Point(Find<TextBlock>(view, "Heading").Bounds.Width, 0), window)!.Value.X;
            double actionsLeft = Find<StackPanel>(view, "NormalHeaderActions").TranslatePoint(default, window)!.Value.X;
            check(dailyIssues.Count == 0 && actionsLeft - headingRight >= minSlack,
                $"988x685 dictionary daily header retains >= {minSlack:0} DIP slack in {lang.Culture} (actual {actionsLeft - headingRight:0.#} DIP): " + string.Join("; ", dailyIssues));

            view.SelectWords("Verbic", "DashScope"); Pump();
            var batchIssues = LayoutIssues(window, $"dict-min-batch/{lang.Culture}").ToList();
            double batchActionsLeft = Find<StackPanel>(view, "BatchHeaderActions").TranslatePoint(default, window)!.Value.X;
            check(batchIssues.Count == 0 && batchActionsLeft - headingRight >= minSlack,
                $"988x685 dictionary batch header retains >= {minSlack:0} DIP slack in {lang.Culture} (actual {batchActionsLeft - headingRight:0.#} DIP): " + string.Join("; ", batchIssues));
        }

        fixture.State.Exiting = true; window.Close(); L10n.SetLanguage("zh-Hans");
    }

    static void DictionaryOrderingBehaviour(Action<bool, string> check)
    {
        foreach (var language in L10n.Languages)
        {
            L10n.SetLanguage(language.Culture);
            var fixture = NewFixture(Data.Empty);
            string[] oldWords = Enumerable.Range(0, 150).Select(i => $"Existing {i:000}").ToArray();
            fixture.State.Vocabulary.Add(oldWords);
            var window = new MainWindow(fixture.State);
            window.Show(); window.ShowDictionary(); Pump();
            var view = window.DictionaryPage;
            var scroll = view.WordList.GetVisualDescendants().OfType<ScrollViewer>().Single();
            void ScrollDown()
            {
                scroll.ScrollToEnd(); Pump();
                check(scroll.Offset.Y > 0, "long dictionary starts scrolled below the first row");
            }
            void FirstVisible(string word)
            {
                var first = view.WordList.ContainerFromIndex(0)!;
                var point = first.TranslatePoint(default, scroll)!.Value;
                check(view.WordList.Items[0] as string == word && scroll.Offset.Y == 0
                    && point.Y >= 0 && point.Y + first.Bounds.Height <= scroll.Viewport.Height,
                    "new dictionary first item is visible at the top: " + language.Culture);
            }
            ScrollDown();
            view.NewWord.Text = "Newest"; Press(view.AddWord); Pump();
            FirstVisible("Newest");
            check(window.Feedback.Text == L10n.Get("DictionaryView.WordAdded"), "add keeps localized success feedback");
            ScrollDown();
            view.NewWord.Text = oldWords[60]; Press(view.AddWord); Pump();
            check(fixture.State.Vocabulary.Words.SequenceEqual(new[] { "Newest" }.Concat(oldWords))
                && window.Feedback.Text == L10n.Get("DictionaryView.DuplicateWord"),
                "duplicate add retains order and localized duplicate feedback");
            string path = Path.Combine(fixture.State.Folder, "ordered.csv");
            File.WriteAllLines(path, new[] { "Import first", oldWords[60], "Import second", "Import first" });
            ScrollDown(); view.ImportFile(path); Pump();
            FirstVisible("Import first");
            check(fixture.State.Vocabulary.Words.SequenceEqual(new[] { "Import first", "Import second", "Newest" }.Concat(oldWords)),
                "import shows file order ahead of existing words");
            check(window.Feedback.Text == L10n.Format("DictionaryView.ImportSummary", 2, 2, 153),
                "import keeps localized counts and duplicate feedback");
            fixture.State.Exiting = true; window.Close();
        }
        L10n.SetLanguage("zh-Hans");
    }

    static void HistoryBehaviour(Action<bool,string> check)
    {
        var fixture=NewFixture(Data.Retry);var w=new MainWindow(fixture.State);w.Show();Pump();
        var view=w.HistoryPage;var rows=view.HistoryList.ItemsSource!.Cast<object>().ToArray();
        check(rows.OfType<HistoryDay>().Count()==view.Rows.Select(r=>r.Entry.CreatedAt.LocalDateTime.Date).Distinct().Count(),"history is grouped by local date");
        var dictation=new FakeDictation(idle:true);fixture.State.Dictation=dictation;
        var failed=view.Rows.First(r=>r.CanRetry);view.HistoryList.ScrollIntoView(failed);Pump();
        w.MouseMove(new Point(1,1));Pump();
        var retry=view.GetVisualDescendants().OfType<Button>().Single(b=>b.Name=="RowRetryButton" && ReferenceEquals(b.DataContext,failed));
        var failedSurface=retry.GetVisualAncestors().OfType<Border>().First(b=>b.Classes.Contains("historyRow"));
        var failedHoverActions=failedSurface.GetVisualDescendants().OfType<StackPanel>().Single(p=>p.Classes.Contains("rowActions"));
        check(failedSurface.Classes.Contains("retryable") && UsesToken(failedSurface.Background,w,"DangerSoft")
            && retry.IsVisible && retry.GetSelfAndVisualAncestors().OfType<Visual>().All(v=>v.Opacity==1)
            && failedHoverActions.Opacity==0,
            "retryable failed row uses DangerSoft background and keeps Retry always visible while hover-only delete stays hidden at rest");
        Press(retry);Pump();
        check(dictation.Retried.SequenceEqual(new[]{failed.Entry.Id}), "history row retry dispatches the selected failed recording");

        // Local in-memory keyword search and clear behaviour (never mutating persisted entries).
        int persistedCount = fixture.State.History.Entries.Count;
        var searchBox = Find<TextBox>(view, "SearchBox");
        var clearSearch = Find<Button>(view, "ClearSearchButton");
        var emptySearch = Find<StackPanel>(view, "SearchEmptyState");
        check(!clearSearch.IsVisible && !emptySearch.IsVisible && view.FilteredRows.Count == persistedCount,
            "history search starts empty with all entries shown");
        searchBox.Text = "macOS"; Pump();
        check(clearSearch.IsVisible && !emptySearch.IsVisible && view.FilteredRows.Count == 2
            && view.FilteredRows.All(r => r.Text.Contains("macOS", StringComparison.OrdinalIgnoreCase))
            && fixture.State.History.Entries.Count == persistedCount,
            "history search filters matching transcripts in memory without modifying persisted history");
        searchBox.Text = "Sample provider diagnostic"; Pump();
        check(view.FilteredRows.Count >= 1 && view.FilteredRows.All(r => r.Failed),
            "history search matches failure diagnostics as well as transcript text");
        searchBox.Text = "no-such-transcript-keyword"; Pump();
        check(clearSearch.IsVisible && emptySearch.IsVisible && !view.HistoryList.IsVisible && view.FilteredRows.Count == 0,
            "history search shows clean no-results state when nothing matches");
        Press(Find<Button>(view, "ClearSearchEmptyButton")); Pump();
        check(string.IsNullOrEmpty(searchBox.Text) && !clearSearch.IsVisible && !emptySearch.IsVisible
            && view.HistoryList.IsVisible && view.FilteredRows.Count == persistedCount,
            "clearing from the empty search state restores the full grouped timeline");
        searchBox.Text = "no-such-transcript-keyword"; Pump();
        w.Hide(); Pump();
        check(string.IsNullOrEmpty(searchBox.Text) && !clearSearch.IsVisible && !emptySearch.IsVisible
            && view.HistoryList.IsVisible && view.FilteredRows.Count == persistedCount,
            "hiding the main window clears the history search box so new recordings are not hidden by a stale filter");
        w.Show(); Pump();
        var row=view.Rows.First(r=>r.Completed);view.HistoryList.ScrollIntoView(row);Pump();
        var copy=view.GetVisualDescendants().OfType<Button>().Single(b=>b.Name=="RowCopyButton" && ReferenceEquals(b.DataContext,row));Press(copy);Pump();
        check(fixture.Copied.Last()==row.Text && w.Toast.IsVisible && w.ToastSuccessBadge.IsVisible && !w.ToastWarningBadge.IsVisible,"history copies complete text and shows the shared toast");
        fixture.FailCopy=true;Press(copy);Pump();fixture.FailCopy=false;
        check(w.Toast.IsVisible && w.Feedback.Text==L10n.Get("HistoryView.ClipboardBusy") && w.ToastWarningBadge.IsVisible && !w.ToastSuccessBadge.IsVisible,
            "history clipboard busy toast shows the amber warning badge instead of the success check");
        var delete=view.GetVisualDescendants().OfType<Button>().Single(b=>b.Name=="RowDeleteButton" && ReferenceEquals(b.DataContext,row));Press(delete);Pump();
        check(view.DeletePopup.IsOpen && fixture.State.History.Find(row.Entry.Id) is not null,"direct delete opens the anchored confirmation before mutation");
        Press(Find<Button>(view,"CancelConfirmation"));check(!view.DeletePopup.IsOpen,"cancel dismisses row confirmation");
        Press(delete);Press(Find<Button>(view,"ApplyConfirmation"));Pump();
        check(fixture.State.History.Find(row.Entry.Id) is null && w.ToastSuccessBadge.IsVisible && !w.ToastWarningBadge.IsVisible,"confirmed row deletion updates the store");
        view.HistoryList.ItemsSource=Enumerable.Range(0,200).Select(i=>(object)new HistoryRow(new HistoryEntry(Guid.NewGuid(),Now,HistoryStatus.Completed,"Long list sample "+i),false,view)).ToArray();Pump();
        check(view.GetVisualDescendants().OfType<Border>().Count(b=>b.Classes.Contains("historyRow"))<200,"long history realizes only the visible rows");

        fixture.State.Exiting=true;w.Close();
        var kept=NewFixture(Data.Empty);kept.State.History.SetRetention(-1);var old=AddEntry(kept,8,"Old transcript");AddEntry(kept,0,"Today's transcript");
        var keeper=OpenSettings(kept);var page=keeper.SettingsPage.HistorySettings;var retention=Find<ComboBox>(page,"Retention");
        void Choose(int days){retention.SelectedItem=((IEnumerable<RetentionChoice>)retention.ItemsSource!).Single(c=>c.Days==days);Pump();}
        Choose(7);check(page.Confirmation is { IsVisible: true, Destructive: true } && kept.State.History.RetentionDays==-1,"shortening retention waits for destructive consent");
        Press(Find<Button>(page.Confirmation!,"CancelConfirmation"));Pump();check(kept.State.History.RetentionDays==-1 && ((RetentionChoice)retention.SelectedItem!).Days==-1,"cancel preserves retention and selection");
        Choose(7); var alsoOld=AddEntry(kept,9,"Another expired transcript"); Press(Find<Button>(page.Confirmation!,"ApplyConfirmation"));Pump();check(kept.State.History.Find(old) is null && kept.State.History.Find(alsoOld) is null && kept.State.History.RetentionDays==7,"consent applies the selected deadline even when the affected count changes");
        Choose(0);check(page.Confirmation is { IsVisible: true, Destructive: true },"no saving confirms destructive deletion");Press(Find<Button>(page.Confirmation!,"ApplyConfirmation"));Pump();
        check(kept.State.History.Entries.Count==0 && kept.State.History.RetentionDays==0,"no saving clears records and persists the policy");
        Choose(30); var protectedEntry=AddEntry(kept,0,"Kept while busy");page.RequestClear();Pump();
        var confirmation=page.Confirmation!;kept.State.BeginDataTransfer();Pump();
        check(page.Confirmation is null && !confirmation.IsVisible && kept.State.History.Find(protectedEntry) is not null,
            "becoming busy dismisses clear confirmation without deleting history");
        kept.State.EndDataTransfer();CloseSettings(keeper);
    }

    // S-G1 (WPF Backup:18, 25): export defaults and the password length rule; the missing
    // microphone notice is checked on the backup-confirm target in every language.
    static void BackupBehaviour(Action<bool, string> check)
    {
        var fixture = NewFixture(Data.Empty);
        var export = new BackupWindow(fixture.State);
        int pickers = 0;
        export.PickDestination = _ => { pickers++; return Task.FromResult<IStorageFile?>(null); };
        export.Show();
        Pump();
        check(Find<CheckBox>(export, "IncludeAudio").IsChecked != true, "backup export leaves recordings out by default");
        var passwordField = Find<TextBox>(export, "Password");
        var confirmField = Find<TextBox>(export, "ConfirmPassword");
        var revealToggle = passwordField.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(b => b.Name == "PART_RevealButton");
        var confirmRevealToggle = confirmField.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(b => b.Name == "PART_RevealButton");
        check(!Find<Control>(export, "PasswordLengthBadge").IsVisible && !Find<Control>(export, "PasswordShortHint").IsVisible,
            "empty export password hides length indicators");
        export.EnterPasswords("seven77", "seven77"); Pump();
        check(!Find<Control>(export, "PasswordLengthBadge").IsVisible && Find<Control>(export, "PasswordShortHint").IsVisible,
            "short export password shows progress counter instead of ready badge");
        check(!passwordField.RevealPassword && !confirmField.RevealPassword && Avalonia.Automation.AutomationProperties.GetName(revealToggle) == L10n.Get("PasswordBox.Show"),
            "password fields mask text by default with localized reveal accessible name");
        revealToggle.IsChecked = true; confirmRevealToggle.IsChecked = true; Pump();
        check(passwordField.RevealPassword && confirmField.RevealPassword && passwordField.Text == "seven77"
            && Avalonia.Automation.AutomationProperties.GetName(revealToggle) == L10n.Get("PasswordBox.Hide")
            && Avalonia.Automation.AutomationProperties.GetName(confirmRevealToggle) == L10n.Get("PasswordBox.Hide"),
            "both export password reveal toggles unmask text without disturbing Text bindings and update accessible names");
        revealToggle.IsChecked = false; Pump();
        check(!passwordField.RevealPassword && confirmField.RevealPassword, "password reveal toggles operate independently");
        export.Proceed_Click(null, new RoutedEventArgs());
        Pump();
        check(pickers == 0 && Find<TextBlock>(export, "Status").Text == L10n.Get("BackupStore.PasswordTooShort"),
            "a backup password shorter than 8 characters is rejected without a file picker");
        export.EnterPasswords("eight888", "eight888");
        revealToggle.IsChecked = true; Pump();
        check(Find<Control>(export, "PasswordLengthBadge").IsVisible && !Find<Control>(export, "PasswordShortHint").IsVisible,
            "8+ character export password displays emerald length-ready badge");
        var restore = new BackupWindow(fixture.State, "first.verbicbackup");
        restore.Show(); Pump();
        var restorePassword = Find<TextBox>(restore, "Password");
        restore.EnterPasswords("old-password", "old-password");
        restorePassword.RevealPassword = true;
        restore.ShowSummary(new BackupData { Version=1, CreatedAt=Now, Settings=fixture.State.Config, Words=[], RetentionDays=30, Entries=[], Audio=new() }, false);
        check(!restorePassword.RevealPassword, "showing restore summary resets password reveal state");
        restorePassword.RevealPassword = true;
        restore.ChangeSource("second.verbicbackup"); Pump();
        check(Find<TextBlock>(restore,"SourceFile").Text == "second.verbicbackup" && Find<TextBox>(restore,"Password").Text == ""
            && !restorePassword.RevealPassword
            && !Find<Border>(restore,"SummaryPanel").IsVisible && Find<Button>(restore,"ProceedButton").Content as string == L10n.Get("BackupWindow.Inspect"),
            "changing a restore file clears its decrypted summary, password and reveal state and requires a fresh inspection");
        restorePassword.RevealPassword = true;
        restore.ShowSummary(new BackupData { Version=1, CreatedAt=Now, Settings=fixture.State.Config, Words=[], RetentionDays=30, Entries=[], Audio=new() }, false);
        restore.Complete(() => L10n.Get("BackupWindow.Restored") + "rollback.verbicbackup");
        L10n.SetLanguage("en"); Pump();
        check(!Find<Border>(restore, "SummaryPanel").IsVisible && !Find<Button>(restore, "ProceedButton").IsVisible
            && Find<Button>(restore, "CancelButton").Content as string == L10n.Get("BackupWindow.Done")
            && Find<TextBlock>(restore, "Status").Text == L10n.Get("BackupWindow.Restored") + "rollback.verbicbackup",
            "switching languages after restore completion refreshes completed copy without resurrecting SummaryPanel");
        L10n.SetLanguage("zh-Hans"); Pump();
        restorePassword.RevealPassword = true;
        restore.Close();
        export.Close();
        check(!passwordField.RevealPassword && !confirmField.RevealPassword && !restorePassword.RevealPassword
            && string.IsNullOrEmpty(passwordField.Text) && string.IsNullOrEmpty(confirmField.Text),
            "closing backup dialogs resets password reveal states and clears temporary passwords");
    }

    // S-H1 (WPF TrayMenu:25, 26, 30, 32, 34, 37, 63): structure and dispatch of the tray menu
    // the app builds. Clicks arrive the way the system menu delivers them; a disabled item is
    // never delivered by the system menu, so for those the checks assert IsEnabled. Only the
    // macOS menu (Avalonia.Native) raises NativeMenu.Opening; the Win32 tray menu never does, so
    // the Opening check covers macOS only and Windows refreshes the last result otherwise (3b).
    static void TrayBehaviour(TrayMenu tray, Action<bool> hasResult, Action<bool, string> check)
    {
        var items = tray.Menu.Items;
        var commands = items.OfType<NativeMenuItem>().Where(i => i is not NativeMenuItemSeparator).ToList();
        check(items.Count == 10 && items[2] is NativeMenuItemSeparator && items[7] is NativeMenuItemSeparator && commands.Count == 8,
            "tray menu: two separators split navigation, settings and the app items");
        var version = (NativeMenuItem)items[8];
        var lastResult = (NativeMenuItem)items[5];
        var actions = new List<TrayAction>();
        void Record(TrayAction action) => actions.Add(action);
        tray.ActionRequested += Record;
        foreach (var item in commands.Where(i => i != version)) Click(item);
        check(lastResult.IsEnabled && actions.SequenceEqual([TrayAction.Home, TrayAction.Dictionary, TrayAction.Settings, TrayAction.LastResult, TrayAction.Help, TrayAction.Exit]),
            "tray menu: each item dispatches its own action, in menu order");
        check(!version.IsEnabled && !version.HasClickHandlers && version.Command is null
            && version.Header == L10n.Get("TrayMenu.Version") + Assembly.GetEntryAssembly()!.GetName().Version!.ToString(3),
            "tray menu: the version item shows the current version and is not an action");
        hasResult(false);
        RaiseOpening(tray.Menu);
        bool withoutResult = !lastResult.IsEnabled;
        hasResult(true);
        RaiseOpening(tray.Menu);
        check(withoutResult && lastResult.IsEnabled, "tray menu (macOS menu opening path): opening it refreshes whether the last result can be shown");
        tray.ActionRequested -= Record;
    }

    // §4.2: the existing tray menu follows a language switch through its own subscription
    // (checked before Run calls RefreshState), against the pack itself rather than L10n.Get.
    static void TrayLanguage(TrayMenu tray, LanguagePack pack, bool hasResult, Action<bool, string> check)
    {
        string?[] keys = ["TrayMenu.Open", "TrayMenu.Dictionary", null, "TrayMenu.Settings", "TrayMenu.SelectMicrophone", "TrayMenu.LastResult", "Help.Title", null, null, "TrayMenu.Exit"];
        var items = tray.Menu.Items;
        var headers = items.OfType<NativeMenuItem>().Where(i => i is not NativeMenuItemSeparator).Select(i => i.Header).ToList();
        string version = pack.Messages["TrayMenu.Version"].Text + Assembly.GetEntryAssembly()!.GetName().Version!.ToString(3);
        check(items.Count == 10 && items[2] is NativeMenuItemSeparator && items[7] is NativeMenuItemSeparator
            && keys.Select((key, i) => key is null || items[i] is NativeMenuItem item && item.Header == pack.Messages[key].Text).All(ok => ok)
            && items[8] is NativeMenuItem { IsEnabled: false } versionItem && versionItem.Header == version
            && items[5] is NativeMenuItem lastResult && lastResult.IsEnabled == hasResult
            && headers.Count == 8 && headers.All(h => !string.IsNullOrWhiteSpace(h)) && headers.Distinct().Count() == 8
            && tray.ToolTip == pack.Messages["MainWindow.Title"].Text,
            pack.Culture + ": tray menu items, version and tooltip follow the language");
    }

    // S-F1 (WPF Interaction:93–112): a control that becomes disabled while it is under the pointer
    // (a button the user just pressed, a history menu left open as recording starts) drops its
    // hover feedback or highlight and its hand cursor, as the WPF IsEnabled triggers do; the
    // switch's outer area stays clear. Each sample is hovered while enabled (the feedback must
    // show, or the check proves nothing), then disabled without moving the pointer. The cursor is
    // read on the control and on the element under the pointer: a disabled control is not
    // hit-tested, so the pointer shows what lies under it. Menu and drop-down items inherit the
    // cursor of the control that opens them; enabled ones keep it, disabled ones show the arrow.
    static void DisabledStates(Dictionary<string, Window> windows, Action<bool, string> check)
    {
        var app = (App)Application.Current!;
        var dictionary = ((MainWindow)windows["dictionary"]).DictionaryPage;
        ControlTheme Theme(IResourceHost owner, string key) => (ControlTheme)owner.FindResource(key)!;
        static Control? Part(Control control, string name) => control.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name);
        static bool Clear(IBrush? brush) => brush is null || brush is ISolidColorBrush { Color.A: 0 };
        // Where each sample shows hover: a feedback layer's opacity, a highlight background or AccentHover.
        static bool Shows(Control control)
            => Part(control, "Feedback") is { Opacity: > 0 } || Part(control, "Item") is Border item && !Clear(item.Background)
                || Part(control, "HitArea") is Border area && !Clear(area.Background)
                || Part(control, "Border") is Border border && UsesToken(border.Background, control, "AccentHover")
                || Part(control, "Track") is Border track && UsesToken(track.Background, control, "AccentHover");
        var samples = new (string Name, Func<Control> Create)[]
        {
            ("button", () => new Button { Content = L10n.Get("DictionaryWordWindow.Save") }),
            ("window control", () => new Button { Content = "×", Theme = Theme(app, "WindowControl") }),
            ("switch", () => new CheckBox { IsChecked = true }),
            ("dictionary selection", () => new CheckBox { Theme = Theme(dictionary, "WordSelection") }),
            ("dialog action", () => new Button { Content = L10n.Get("HistoryView.Cancel"), Theme = Theme(app, "Primary") }),
            ("standalone option", () => new ComboBoxItem { Content = L10n.Get("Transcription.Transcription") }),
            ("recording action", () => new Button { Content = "×", Background = new SolidColorBrush(Avalonia.Media.Color.FromRgb(66, 66, 66)), Theme = Theme(windows["overlay-recording"], "RecordingButton") }),
        };
        foreach (var (mode, themeName) in Themes)
        {
            app.Themes.Apply(mode);
            var board = new StackPanel { Spacing = 12, Margin = new Thickness(24) };
            var controls = samples.Select(s => (s.Name, Control: s.Create())).ToList();
            foreach (var (_, control) in controls) { control.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left; board.Children.Add(control); }
            // Lists that open from another control: the history row menu (default menu), a
            // text box menu and the microphone drop-down.
            Button Opener() { var button = new Button { Content = L10n.Get("DictionaryView.ImportCsv") }; board.Children.Add(button); return button; }
            MenuItem Entry(string key, ControlTheme? theme = null)
            {
                var item = new MenuItem { Header = L10n.Get(key), Padding = new Thickness(12, 8, 12, 8) };
                if (theme is not null) item.Theme = theme;
                return item;
            }
            var historyMenu = new ContextMenu { Items = { Entry("HistoryView.DeleteEntry"), Entry("TextBox.Copy") } };
            var historyOpener = Opener();
            historyOpener.ContextMenu = historyMenu;
            var field = new TextBox { Text = "Verbic", Width = 200, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
            board.Children.Add(field);
            var textMenu = new MenuFlyout { Items = { Entry("TextBox.Cut"), Entry("TextBox.Paste") } };
            var dropDown = new ComboBox { Width = 200, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Items = { new ComboBoxItem { Content = "Studio USB Microphone" }, new ComboBoxItem { Content = "AirPods Pro" } } };
            board.Children.Add(dropDown);
            var window = new Window { Width = 360, Height = 760, Content = board };
            window.Show();
            Pump();
            string? CursorUnderPointer(Control control) => (window.InputHitTest(Center(control, window)) as InputElement)?.Cursor?.ToString();
            void Hover(Control control)
            {
                window.MouseMove(Center(control, window));
                Pump();
            }
            foreach (var (name, control) in controls)
            {
                Hover(control);
                bool hovered = control.IsPointerOver && Shows(control);
                control.IsEnabled = false;
                Pump();
                check(hovered && !Shows(control) && control.Cursor?.ToString() != "Hand" && CursorUnderPointer(control) != "Hand",
                    $"{themeName}: a {name} disabled under the pointer drops its hover feedback and hand cursor");
            }
            var enabledSwitch = new CheckBox { IsChecked = true };
            board.Children.Add(enabledSwitch);
            Pump();
            Hover(enabledSwitch);
            var disabledSwitch = controls.Single(c => c.Name == "switch").Control;
            check(enabledSwitch.IsPointerOver && Part(enabledSwitch, "Surface") is Border { } hovered2 && Clear(hovered2.Background)
                && Part(enabledSwitch, "Track") is Border { } hoverTrack && UsesToken(hoverTrack.Background, window, "AccentHover")
                && Part(disabledSwitch, "Surface") is Border { } off && Clear(off.Background),
                $"{themeName}: the switch's outer area stays transparent, enabled under the pointer and disabled");
            window.MouseDown(Center(enabledSwitch, window), MouseButton.Left);
            Pump();
            check(Part(enabledSwitch, "Track") is Border { } pressedTrack && UsesToken(pressedTrack.Background, window, "AccentPressed"),
                $"{themeName}: checked switch pressed uses AccentPressed");
            window.MouseMove(new Point(1, 1));
            window.MouseUp(new Point(1, 1), MouseButton.Left);
            Pump();

            // Hover an entry while enabled, then disable it in place. expected: the cursor an enabled
            // entry shows (inherited from the opener: the button's hand, the word menu's own hand,
            // nothing for a text box menu, the drop-down's hand).
            void CheckList(string name, Action open, Action close, Control entry, string? expected)
            {
                open();
                Pump();
                Hover(entry);
                bool highlighted = entry.IsPointerOver && Shows(entry);
                string? enabledCursor = CursorUnderPointer(entry);
                entry.IsEnabled = false;
                Pump();
                check(highlighted && enabledCursor == expected && !Shows(entry) && entry.Cursor?.ToString() != "Hand" && CursorUnderPointer(entry) == "Arrow",
                    $"{themeName}: a {name} disabled under the pointer drops its highlight and shows the arrow; enabled, it shows the opener's cursor");
                close();
                Pump();
            }
            CheckList("menu item", () => historyMenu.Open(historyOpener), historyMenu.Close, historyMenu.Items.OfType<MenuItem>().First(), "Hand");
            CheckList("text box menu item", () => textMenu.ShowAt(field), textMenu.Hide, textMenu.Items.OfType<MenuItem>().First(), null);
            CheckList("drop-down option", () => dropDown.IsDropDownOpen = true, () => dropDown.IsDropDownOpen = false, dropDown.Items.OfType<ComboBoxItem>().Last(), "Hand");
            window.Close();
        }
    }
}
