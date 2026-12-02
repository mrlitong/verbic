using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
namespace Verbic;

internal static partial class PreviewDiagnostics
{
    static IEnumerable<PreviewTarget> SettingsTargets()
    {
        PreviewTarget Target(string name, Fixture fixture, Action<MainWindow>? prepare = null, bool minimum = false)
            => new(name, () => { var main = new MainWindow(fixture.State); main.ShowSettings(); if (minimum) { main.Width = main.MinWidth; main.Height = main.MinHeight; } return main; }, (w, check) =>
            {
                var heading = Find<TextBlock>(w, "SettingsHeading");
                var divider = Find<Border>(w, "SettingsHeaderDivider");
                var scroll = Find<ScrollViewer>(w, "SettingsScroll");
                double headingBottom = heading.TranslatePoint(new Point(0, heading.Bounds.Height), w)!.Value.Y;
                double scrollTop = scroll.TranslatePoint(default, w)!.Value.Y;
                var restoreLabel = (TextBlock)Find<Button>(w, "RestoreBackupButton").Content!;
                var exportLabel = (TextBlock)Find<Button>(w, "ExportBackupButton").Content!;
                check(heading.Text == L10n.Get("TrayMenu.Settings") && heading.Bounds.Height >= 28
                    && divider.IsEffectivelyVisible && divider.Bounds.Height == 1 && UsesToken(divider.Background, w, "Line")
                    && scrollTop - headingBottom >= 10
                    && restoreLabel.Padding.Right >= 3 && exportLabel.Padding.Right >= 3,
                    name + ": title preserves descender height with a 1 px divider, >= 10 DIP scroll clearance and ellipsis padding on backup buttons");
                if (name.StartsWith("settings-diagnostics", StringComparison.Ordinal) || name.StartsWith("settings-audio", StringComparison.Ordinal))
                    check(Find<Button>(w, "ExportDiagnosticsButton").IsEnabled == (fixture.State.CanChangeData && fixture.State.SettingsActivity == SettingsActivity.None),
                        name + ": export obeys activity state");
                if (name is "settings-audio" or "settings-audio-minimum")
                    check(((MainWindow)w).SettingsPage.MicrophoneTest.IsRunning && ((MainWindow)w).SettingsPage.LitMeterSegments == 16
                        && Find<TextBlock>(w, "MicrophoneDbLabel").Text == L10n.Format("Settings.MeterClear", -14),
                        name + ": active 20-segment meter renders deterministic -14 dB with 16 lit segments");
                if (name is "settings-key-editing" or "settings-key-editing-minimum")
                    check(((MainWindow)w).SettingsPage.IsEditingKey && Find<Button>(w, "CancelKeyButton").IsVisible
                        && Find<Button>(w, "TestConnectionButton").IsEnabled && !Find<TextBox>(w, "ApiKey").RevealPassword,
                        name + ": key replacement editor shows masked input, Cancel and enabled Test & Save");
                if (!Windows && name == "settings-bottom")
                    check(Find<Control>(w, "PermissionsMissing").IsVisible && !Find<Control>(w, "PermissionsGranted").IsVisible
                        && Find<TextBlock>(w, "PermissionSummary").Text == L10n.Format("Permissions.SummaryMissing", 2),
                        name + ": permission section shows missing-permissions summary");
                if (name == "settings-history-unavailable")
                {
                    check(Find<TextBlock>(w, "HistoryCountHint").Text == fixture.State.History.Warning
                        && Find<TextBlock>(w, "RetentionHint").Text == L10n.Get("HistoryView.RetentionHint"),
                        name + ": history unavailable warning appears once on local history row without duplicating onto retention row");
                    if (!Windows)
                        check(Find<Control>(w, "PermissionsGranted").IsVisible && !Find<Control>(w, "PermissionsMissing").IsVisible
                            && Find<TextBlock>(w, "PermissionSummary").Text == L10n.Get("Permissions.SummaryGranted"),
                            name + ": permission section shows all-granted summary");
                }
                check(((MainWindow)w).SelectedPage == MainPage.Settings, name + ": settings live in the main window");
            }, prepare is null ? null : w => prepare((MainWindow)w), "Paper");

        static void PrepareKeyEditing(MainWindow w)
        {
            if (!w.SettingsPage.IsEditingKey) Press(Find<Button>(w, "ReplaceKey"));
            var keyBox = Find<TextBox>(w, "ApiKey");
            keyBox.CaretBlinkInterval = TimeSpan.FromHours(1);
            keyBox.RevealPassword = false;
            keyBox.Text = "sk-verbic-preview-key-8f3a";
            var scroll = Find<ScrollViewer>(w, "SettingsScroll");
            scroll.ScrollToHome();
            if (w.Height <= w.MinHeight)
            {
                w.UpdateLayout();
                Find<Control>(w, "KeyActions").BringIntoView();
            }
        }

        static void PrepareActiveAudio(MainWindow w)
        {
            if (!w.SettingsPage.MicrophoneTest.IsRunning) w.SettingsPage.TestMicrophone_Click(null, new RoutedEventArgs());
            w.SettingsPage.SetPreviewMeterDb(-14f);
            w.UpdateLayout();
            var scroll = Find<ScrollViewer>(w, "SettingsScroll");
            var heading = Find<TextBlock>(w, "AudioHeading");
            double maxOffset = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
            scroll.Offset = new Vector(0, Math.Min(heading.Bounds.Y, maxOffset));
        }

        var configured = NewFixture();
        foreach (var (name, stage) in new[] { ("default", UpdateStage.Idle), ("ready", UpdateStage.Ready), ("busy", UpdateStage.Ready),
            ("off", UpdateStage.Idle), ("latest", UpdateStage.Latest), ("downloading", UpdateStage.Downloading),
            ("failed", UpdateStage.Failed), ("dev", UpdateStage.Idle) })
        {
            var sample = NewFixture();
            sample.State.StableBuild = name != "dev";
            sample.State.Config.AutomaticUpdates = name != "off";
            if (name == "busy") sample.State.BeginDataTransfer();
            sample.State.Update(stage, "1.0.2");
            yield return Target("update-" + name, sample, w => w.SettingsPage.UpdateSection.BringIntoView());
        }
        yield return Target("settings", configured);
        yield return Target("settings-minimum", NewFixture(), minimum: true);
        yield return Target("settings-key-editing", NewFixture(), PrepareKeyEditing);
        yield return Target("settings-key-editing-minimum", NewFixture(), PrepareKeyEditing, minimum: true);
        foreach (string status in Windows ? new[] { "off", "on", "pending-on", "pending-off", "failed" } : new[] { "off", "on", "pending-on", "pending-off", "approval", "failed" })
        {
            var login = NewFixture();
            var system = new FakeLoginStartup
            {
                State = status is "on" or "pending-off" ? LoginStartupState.On : status == "approval" ? LoginStartupState.RequiresApproval : LoginStartupState.Off,
                Success = status != "failed",
            };
            login.State.LoginStartup = new(system.Ports);
            if (status == "failed") _ = login.State.LoginStartup.ChangeAsync(true);
            else _ = login.State.LoginStartup.RefreshAsync();
            if (status.StartsWith("pending-", StringComparison.Ordinal))
            {
                system.Pending = new();
                _ = login.State.LoginStartup.ChangeAsync(status == "pending-on");
            }
            yield return Target("settings-login-" + status, login);
            yield return Target("settings-login-" + status + "-minimum", login, minimum: true);
        }
        var missingPermissions = new FakePermissions(PermissionState.Granted, PermissionState.Missing, PermissionState.NotDetermined);
        yield return Target("settings-recognition", NewFixture(), w => w.SettingsPage.Options.BringIntoView());
        yield return Target("settings-bottom", NewFixture(permissions: missingPermissions), w => Find<ScrollViewer>(w, "SettingsScroll").ScrollToEnd());
        yield return Target("settings-diagnostics-minimum", NewFixture(permissions: missingPermissions), w => Find<ScrollViewer>(w, "SettingsScroll").ScrollToEnd(), minimum: true);
        yield return Target("settings-diagnostics-exporting", NewFixture(), w =>
        {
            if (!w.State.TransferringData) w.State.BeginDataTransfer();
            w.SettingsPage.SetDiagnosticStatus(SettingsView.DiagnosticExportState.Exporting);
            Find<ScrollViewer>(w, "SettingsScroll").ScrollToEnd();
        });
        yield return Target("settings-diagnostics-busy", NewFixture(busy: true), w => Find<ScrollViewer>(w, "SettingsScroll").ScrollToEnd());
        foreach (var status in new[] { SettingsView.DiagnosticExportState.Complete, SettingsView.DiagnosticExportState.Incomplete, SettingsView.DiagnosticExportState.Failed })
            yield return Target("settings-diagnostics-" + status.ToString().ToLowerInvariant(), NewFixture(), w =>
            { w.SettingsPage.SetDiagnosticStatus(status); Find<ScrollViewer>(w, "SettingsScroll").ScrollToEnd(); });
        yield return Target("settings-audio", NewFixture(), PrepareActiveAudio);
        yield return Target("settings-audio-minimum", NewFixture(), PrepareActiveAudio, minimum: true);
        foreach (bool enabled in new[] { false, true })
        {
            var audio = NewFixture(); UseSettings(audio, s => s with { LowerOtherAudio = enabled, RecordingSounds = enabled });
            yield return Target(enabled ? "settings-audio-on" : "settings-audio-off", audio,
                w => Find<CheckBox>(w, "RecordingSounds").BringIntoView());
        }
        yield return Target("settings-capturing", NewFixture(), w => { w.SettingsPage.Capture_Click(null, new RoutedEventArgs()); Find<Button>(w, "CaptureButton").BringIntoView(); });
        yield return Target("settings-capturing-minimum", NewFixture(), w => { w.SettingsPage.Capture_Click(null, new RoutedEventArgs()); Find<Button>(w, "CaptureButton").BringIntoView(); }, minimum: true);
        yield return Target("settings-busy", NewFixture(busy: true));
        yield return Target("settings-busy-minimum", NewFixture(busy: true), minimum: true);
        yield return Target("settings-history-unavailable", Unavailable(NewFixture()), w => Find<ScrollViewer>(w, "SettingsScroll").ScrollToEnd());
        var disconnected = NewFixture(); UseSettings(disconnected, s => s with { MicrophoneId = "disconnected" });
        yield return Target("settings-microphone-disconnected", disconnected, w => Find<Border>(w, "MicrophoneTestPanel").BringIntoView());
        var none = NewFixture(); none.Devices.Connected = false;
        yield return Target("settings-no-microphones", none, w => Find<Border>(w, "MicrophoneTestPanel").BringIntoView());
        yield return Target("settings-key-empty", NewFixture(Data.Empty, savedKey: null), w => Find<TextBox>(w, "ApiKey").BringIntoView());
        var testing = NewFixture();
        yield return Target("settings-key-testing", testing, w =>
        {
            if (testing.State.SettingsActivity != SettingsActivity.Connection)
            { Press(Find<Button>(w, "ReplaceKey")); Find<TextBox>(w, "ApiKey").Text = "sample-candidate"; Press(Find<Button>(w, "TestConnectionButton")); }
            Find<TextBox>(w, "ApiKey").BringIntoView();
        });
        foreach (string outcome in new[] { "failed", "other-error", "verified", "correction-unavailable", "save-failed" })
        {
            var fixture = NewFixture();
            yield return Target("settings-key-" + outcome, fixture, w =>
            {
                Press(Find<Button>(w, "ReplaceKey")); Find<TextBox>(w, "ApiKey").Text = "sample-candidate";
                Press(Find<Button>(w, "TestConnectionButton"));
                failSaves = outcome == "save-failed";
                fixture.Connection.Finish(outcome == "failed" ? new RecognitionAuthorizationException("InvalidApiKey: Invalid API Key") : outcome == "other-error" ? new System.IO.IOException("Service temporarily unavailable") : null, new(outcome != "correction-unavailable"));
                Pump(); failSaves = false;
                Find<TextBlock>(w, "Feedback").BringIntoView();
            });
        }
    }
}
