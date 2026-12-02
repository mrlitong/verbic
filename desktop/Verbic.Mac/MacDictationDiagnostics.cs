using System.IO;
using static Verbic.DictationDiagnostics;

namespace Verbic;

// The macOS part of --dictation-selftest, run by DictationDiagnostics after the shared scenario
// and written to the same report: native audio and Keychain errors in the language pack through
// the dictation flow and the settings page's microphone test (MacErrors, LocalizedMicrophone),
// the single-instance lock, key import, the data folder and the startup failure card (the last two
// shared with the Windows head, PlatformDiagnostics). Check names are unchanged from the
// single-project self-test.
internal static class MacDictationDiagnostics
{
    // The app wraps every native microphone in LocalizedMicrophone (MacPlatform), so every simulated
    // one is wrapped too, in the shared scenario as well; the tray check uses the real menu-bar icon.
    public static int RunSelfTest(string[] args)
        => DictationDiagnostics.RunSelfTest(args, new SelfTestPlatform(PlatformKind.MacOS, Localized, MacPlatform.TrayIcon, MacChecksAsync));

    static IAudioRecording Localized(IAudioRecording device) => new LocalizedMicrophone(device);

    static async Task MacChecksAsync(App app, string root, Report report)
    {
        using (var f = new Fixture(app, root, Localized, startMessage: MacErrors.DescribeStart))
        {
            f.NextMicrophone = () => new SimulatedMicrophone(10, new MacAudioException("Microphone access is denied in System Settings.", -3));
            await f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Dictation.IsIdle), "denied microphone ends the attempt");
            report.Info["denied.reason"] = f.Result.Reason.Text;
            report.Check(f.Result.IsVisible && !f.Result.TitleGroup.IsVisible
                && f.Result.Reason.Text == L10n.Get("Mac.MicrophoneDenied") && !f.Result.Retry.IsVisible,
                "denied microphone: localized reason in the card, no retry");
            report.Check(f.State.History.Entries.Count == 0 && !f.Overlay.IsVisible && !f.CancelEnabled,
                "denied microphone: no history entry, capsule hidden");
        }

        using (var f = new Fixture(app, root, Localized, startMessage: MacErrors.DescribeStart))
        {
            await f.Dictation.ToggleAsync();
            var mic = f.Microphones.Single();
            report.Check(await Until(() => mic.Emitted >= 3), "device failure: recording under way");
            mic.Stop();
            mic.Fail(new MacAudioException("The microphone stopped.", 0));
            report.Check(await Until(() => f.Dictation.IsIdle && f.Result.IsVisible), "device failure ends the recording");
            string expected = L10n.Get("App.MicrophoneError") + L10n.Get("MicrophoneTestSession.Disconnected");
            report.Info["failure.reason"] = f.Result.Reason.Text;
            report.Check(f.Result.Reason.Text == expected && f.Result.Retry.IsVisible, "device failure: localized reason and retry offered");
            var entry = f.State.History.Entries.Single();
            report.Check(entry.Status == HistoryStatus.Failed && f.State.History.CanRetry(entry), "device failure: audio kept for retry");
            int captured = mic.Snapshot().Length;
            f.Result.RequestRetry();
            report.Check(await Until(() => f.Insertions.Count == 0 && f.Dictation.IsIdle && f.Result.Result.Text == FinalText), "card Retry re-recognizes the saved audio");
            await f.Dictation.Controller.Completion;
            report.Check(f.Microphones.Count == 1 && f.Sessions.Count == 1 && f.Sessions[0].Bytes == captured,
                "retry uploads the saved audio without reopening the microphone");
            report.Check(f.State.History.Entries.Single() is { Status: HistoryStatus.Completed, Text: FinalText } retried && retried.Id == entry.Id
                && !f.AudioExists(entry.Id), "retry completes the same history entry");
        }

        foreach (var language in L10n.Languages)
        {
            L10n.SetLanguage(language.Culture);
            using (var f = new Fixture(app, root, Localized, startMessage: MacErrors.DescribeStart))
            {
                f.AuthorizeMicrophone = () => MacPlatform.AuthorizeMicrophoneAsync(MicrophoneAuthorization.NotDetermined, () => Task.FromResult(false));
                await f.Dictation.ToggleAsync();
                report.Check(await Until(() => f.Dictation.IsIdle) && f.Microphones.Count == 0 && f.Sessions.Count == 0,
                    language.Culture + ": first authorization denial opens neither microphone nor recognition");
                report.Check(f.Result.Reason.Text == L10n.Get("Mac.MicrophoneDenied") && !f.CancelEnabled && f.State.History.Entries.Count == 0,
                    language.Culture + ": first authorization denial uses macOS guidance and releases the attempt");
            }
            await PlatformDiagnostics.MicrophoneOpeningChecks(app, root, report, Localized, MacErrors.DescribeStart,
            [
                (MacErrors.Localize(new MacAudioException("not found", -2)), null, L10n.Get("App.NoMicrophone")),
                (MacErrors.Localize(new MacAudioException("not found", -2)), "missing", L10n.Get("App.SelectedMicrophoneUnavailable")),
                (MacErrors.Localize(new MacAudioException("denied", -3)), null, L10n.Get("Mac.MicrophoneDenied")),
                (MacErrors.Localize(new MacAudioException("device list unavailable", 0)), null, L10n.Get("App.NoMicrophone")),
                (MacErrors.Localize(new MacAudioException("device list unavailable", 0)), "missing", L10n.Get("App.SelectedMicrophoneUnavailable")),
                (MacErrors.Localize(new MacAudioException("engine failure", -7)), null, L10n.Format("Mac.MicrophoneStartFailed", -7)),
            ]);
        }
        L10n.SetLanguage("zh-Hans");
        ErrorMappingChecks(report);

        string lockPath = Path.Combine(root, "instance.lock");
        using (var first = InstanceLock.TryAcquire(lockPath))
        {
            using var second = InstanceLock.TryAcquire(lockPath);
            report.Check(first is not null && second is null, "single instance: a second lock on the same file is refused");
        }
        using (var again = InstanceLock.TryAcquire(lockPath))
            report.Check(again is not null, "single instance: the lock is free again after release");

        PlatformDiagnostics.KeyImportChecks(root, report, error => error is MacKeychainException);

        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "Verbic");
        report.Check(Settings.Folder == folder, "the app's data and diagnostics folder is ~/Library/Application Support/Verbic", Settings.Folder);

        await PlatformDiagnostics.StartupFailureChecks(root, report);
    }

    // Every language: native codes become language-pack text, and the settings page's
    // microphone test shows the same text through MicrophoneTestSession.
    static void ErrorMappingChecks(Report report)
    {
        foreach (var language in L10n.Languages)
        {
            L10n.SetLanguage(language.Culture);
            string c = language.Culture + ": ";
            var missing = MacErrors.Localize(new MacAudioException("The selected microphone was not found.", -2));
            report.Check(missing.Message == L10n.Get("MicrophoneTestSession.Disconnected") && missing.HResult == unchecked((int)0x80070490)
                && missing.InnerException is MacAudioException, c + "audio -2 maps to the disconnected text");
            report.Check(MacErrors.Localize(new MacAudioException("The microphone stopped.", 0)).Message == L10n.Get("MicrophoneTestSession.Disconnected"),
                c + "audio runtime failure maps to the disconnected text");
            report.Check(MacErrors.Localize(new MacAudioException("Microphone access is denied in System Settings.", -3)).Message == L10n.Get("Mac.MicrophoneDenied"),
                c + "audio -3 maps to the permission text");
            foreach (int code in new[] { -4, -5, -6, -7, -99 })
            {
                var error = MacErrors.Localize(new MacAudioException("The audio engine could not start.", code));
                string expected = L10n.Format("Mac.MicrophoneStartFailed", code);
                report.Check(error.Message == expected && MacErrors.DescribeStart(error, null) == expected
                    && MacErrors.DescribeStart(error, "selected") == expected,
                    c + $"audio {code} keeps the localized start failure text for default and selected microphones");
            }
            var keychain = MacErrors.Localize(new MacKeychainException(-25308));
            report.Check(keychain.Message == L10n.Format("Mac.KeychainFailed", -25308) && !keychain.Message.Contains("OSStatus", StringComparison.Ordinal),
                c + "Keychain OSStatus maps to the language pack");
            var other = new InvalidOperationException("unchanged");
            report.Check(ReferenceEquals(MacErrors.Localize(other), other), c + "other exceptions pass through");

            foreach (var (code, expected) in new[] { (-2, L10n.Get("MicrophoneTestSession.Disconnected")),
                (-3, L10n.Get("MicrophoneTestSession.TestFailed") + L10n.Get("Mac.MicrophoneDenied")) })
            {
                using var test = new MicrophoneTestSession(_ => new LocalizedMicrophone(new SimulatedMicrophone(0, new MacAudioException("native", code))), action => action());
                test.Start(null);
                report.Check(test.Status == expected && !test.IsRunning, c + $"settings microphone test shows audio {code} in the language pack");
            }
        }
        L10n.SetLanguage("zh-Hans");
    }

}
