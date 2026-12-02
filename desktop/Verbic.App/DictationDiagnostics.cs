using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Threading;

namespace Verbic;

// End-to-end checks of the dictation assembly (DictationBridge + DictationHost + the real
// capsule and result card) on Avalonia's headless dispatcher, started by the platform head.
// Neither entry shows a window or touches the keyboard, mouse, clipboard or microphone:
//   --dictation-selftest <report.json>: simulated microphone, recognition and input; the head
//     (SelfTestPlatform) declares its platform, wraps each simulated device as it wraps its native
//     one, supplies its tray icon and adds its platform checks after the shared scenario, in the
//     same report. Checks worded for one platform are named for the head's.
//   --dictation-cloud <wav> <report.json> [realtime|batch|batch-cancel]: public WAV input
//     and real provider calls with the stored key. Batch replay is accelerated locally.
internal static partial class DictationDiagnostics
{
    const string SelfTestUsage = "--dictation-selftest <report.json>";
    const string CloudUsage = "--dictation-cloud <16 kHz mono 16-bit PCM wav> <report.json> [realtime|batch|batch-cancel]";
    internal const string FinalText = "琢言自测：自然说，清晰表达。";
    const string PartialText = "琢言自测";
    // The head's platform: the windows' presentation and the names of platform-worded checks.
    static PlatformKind platform;
    static bool Windows => platform == PlatformKind.Windows;
    static string Tray => Windows ? "tray" : "menu-bar";

    // The head's part (SelfTestPlatform): Microphone wraps every simulated device the way the head
    // wraps its native one, so the scenarios run through the same layer as the app; TrayIcon is the
    // head's (AppPlatform); Checks runs on the UI thread after the shared scenario, before the idle
    // quit check that ends the dispatcher loop.
    public static int RunSelfTest(string[] args, SelfTestPlatform head)
    {
        platform = head.Kind;
        var microphone = head.Microphone;
        var trayIcon = head.TrayIcon;
        var platformChecks = head.Checks;
        if (args.Length < 1 || args[0].StartsWith("--", StringComparison.Ordinal)) return Usage(SelfTestUsage);
        string reportPath = Path.GetFullPath(args[0]);
        var report = new Report();
        string root = Path.Combine(Path.GetDirectoryName(reportPath)!, "dictation-data-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            RunHeadless(async app => { await SelfTestAsync(app, root, microphone, trayIcon, report); await CorrectionChecksAsync(app, root, microphone, report); await platformChecks(app, root, report); },
                TimeSpan.FromSeconds(60), report);
            // Last: an accepted shutdown stops the dispatcher, so it runs after the scenario loop.
            IdleQuitCheck((App)Application.Current!, root, microphone, report);
        }
        catch (Exception error) { report.Check(false, "self-test started", error.ToString()); }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { report.Info["cleanup"] = error.Message; }
        }
        return report.Write(reportPath, new { mode = "selftest" });
    }

    // keys: the head's credential store, read with throwOnError.
    public static int RunCloud(string[] args, IKeyStore keys, PlatformKind kind)
    {
        platform = kind;
        if (args.Length < 2 || args[0].StartsWith("--", StringComparison.Ordinal) || args[1].StartsWith("--", StringComparison.Ordinal))
            return Usage(CloudUsage);
        bool streaming = args.Length < 3 || args[2] == "realtime";
        if (args.Length > 3 || (args.Length == 3 && args[2] is not ("realtime" or "batch" or "batch-cancel"))) return Usage(CloudUsage);
        string wav = Path.GetFullPath(args[0]), reportPath = Path.GetFullPath(args[1]);
        var report = new Report();
        string root = Path.Combine(Path.GetDirectoryName(reportPath)!, "dictation-cloud-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] pcm = ReadPcm(wav);
            Directory.CreateDirectory(root);
            RunHeadless(app => CloudAsync(app, root, pcm, keys, report, streaming, args.Length == 3 && args[2] == "batch-cancel"), TimeSpan.FromSeconds((streaming ? pcm.Length / 32000.0 : 0) + 120 * (1 + pcm.Length / BatchRecognition.MaxChunkBytes) + 30), report);
        }
        catch (Exception error) { report.Check(false, "cloud test started", error.Message); }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { report.Info["cleanup"] = error.Message; }
        }
        return report.Write(reportPath, new { mode = "cloud", model = streaming ? DashScopeSession.Model : BatchRecognition.Model });
    }

    static int Usage(string usage)
    {
        Console.Error.WriteLine("Usage: " + usage);
        return 2;
    }

    // The scenario runs on the UI thread with Avalonia's synchronization context, as the app does.
    static void RunHeadless(Func<App, Task> scenario, TimeSpan limit, Report report)
    {
        AppBuilder.Configure<App>().UseSkia().UseHarfBuzz()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .With(UiFonts.Options).SetupWithoutStarting();
        var app = (App)Application.Current!;
        report.Check(app.ApplicationLifetime is null && app.State is null, "headless run has no desktop lifetime, tray, settings or hotkeys");
        var stop = new CancellationTokenSource(limit);
        bool finished = false;
        Dispatcher.UIThread.Post(async () =>
        {
            try { await scenario(app); finished = true; }
            catch (Exception error) { report.Check(false, "scenario completed", error.ToString()); }
            finally { stop.Cancel(); }
        });
        Dispatcher.UIThread.MainLoop(stop.Token);
        if (!finished) report.Check(false, $"scenario finished within {limit.TotalSeconds} s");
    }

    static async Task SelfTestAsync(App app, string root, Func<IAudioRecording, IAudioRecording> microphone, TrayIconImage trayIcon, Report report)
    {
        L10n.SetLanguage("zh-Hans");
        report.Info["synchronizationContext"] = SynchronizationContext.Current?.GetType().FullName;
        report.Check(SynchronizationContext.Current is not null && Dispatcher.UIThread.CheckAccess(),
            "scenario runs on the UI thread with a synchronization context");

        using (var f = new Fixture(app, root, microphone))
        {
            long pressed = System.Diagnostics.Stopwatch.GetTimestamp();
            var activation = new ShortcutActivation(1, ShortcutActivationKind.Pressed, pressed, pressed);
            await f.Dictation.ActivateAsync(activation);
            report.Check(f.Microphones.Count == 1 && !f.Overlay.IsVisible && !f.Result.IsVisible
                && f.State.History.Entries.Count == 0 && f.Sessions.Count == 0,
                "candidate: shared bridge opens capture without showing UI, history or recognition");
            await f.Dictation.ActivateAsync(activation with { Kind = ShortcutActivationKind.Cancelled });
            report.Check(f.Dictation.IsIdle && f.Microphones.Single().Disposals == 1 && f.State.History.Entries.Count == 0,
                "candidate: shared bridge silently releases cancelled capture");
        }

        using (var f = new Fixture(app, root, microphone))
        {
            long pressed = System.Diagnostics.Stopwatch.GetTimestamp();
            await f.Dictation.ActivateAsync(new(2, ShortcutActivationKind.Confirmed, pressed, pressed));
            await Until(() => f.Microphones.Single().Emitted == 10);
            await f.Dictation.Controller.StopAsync(); await f.Dictation.Controller.Completion;
            report.Check(f.Summaries.Single().PressToConfirmationMs == 0 && f.Summaries.Single().PressToFirstAudioMs >= 0,
                "press timings cross the shared bridge and the head's microphone wrapper");
        }

        using (var f = new Fixture(app, root, microphone))
        {
            long pressed = System.Diagnostics.Stopwatch.GetTimestamp();
            var activation = new ShortcutActivation(3, ShortcutActivationKind.Pressed, pressed, pressed);
            await f.Dictation.ActivateAsync(activation);
            await f.Dictation.ActivateAsync(activation with { Kind = ShortcutActivationKind.Confirmed, Held = true });
            await f.Dictation.ActivateAsync(activation with { Kind = ShortcutActivationKind.Released, Held = true });
            await f.Dictation.Controller.Completion;
            await f.Dictation.ActivateAsync(activation with { Kind = ShortcutActivationKind.Released, Held = true });
            report.Check(f.Dictation.IsIdle && f.Microphones.Count == 1 && f.Microphones[0].Disposals == 1,
                "hold confirmation and release finish one capture through the bridge without restarting");
        }

        using (var f = new Fixture(app, root, microphone))
        {
            f.Keys.Key = null;
            await f.Dictation.ToggleAsync();
            report.Check(f.KeyPrompts == 1 && f.Microphones.Count == 1 && f.Microphones[0].Disposals == 1 && f.State.History.Entries.Count == 0 && f.Dictation.IsIdle,
                "missing key: settings prompt, early microphone released, no history entry");
        }

        using (var f = new Fixture(app, root, microphone))
        {
            f.State.BeginDataTransfer();
            await f.Dictation.ToggleAsync();
            report.Check(f.Microphones.Count == 0 && f.Dictation.IsIdle, "shortcut is ignored during backup or restore");
            f.State.EndDataTransfer();
        }

        foreach (var activity in new[] { SettingsActivity.Shortcut, SettingsActivity.Microphone, SettingsActivity.Connection })
        using (var f = new Fixture(app, root, microphone))
        {
            report.Check(f.State.BeginSettingsActivity(activity), "settings operation starts while idle: " + activity);
            await f.Dictation.ToggleAsync();
            report.Check(f.Microphones.Count == 0 && f.Dictation.IsIdle, "queued shortcut cannot start during settings operation: " + activity);
            f.State.EndSettingsActivity(activity);
        }

        using (var f = new Fixture(app, root, microphone))
        {
            await f.Dictation.ToggleAsync();
            var mic = f.Microphones.Single();
            report.Check(f.Dictation.Controller.Phase == DictationPhase.Recording && f.Overlay.IsVisible && f.CancelEnabled
                && !f.State.CanChangeData && !f.Result.IsVisible, "toggle: recording, capsule shown, Escape enabled, data locked");
            report.Check(await Until(() => mic.Emitted == 10), "simulated microphone delivers 10 frames from a background thread");
            await f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Dictation.IsIdle), "second toggle finishes and returns to idle");
            await f.Dictation.Controller.Completion;
            var session = f.Sessions.Single();
            var insertion = f.Insertions.SingleOrDefault();
            report.Info["paste.text"] = insertion.Text;
            report.Check(insertion.Text == FinalText, "final transcript goes to the paste path");
            report.Check(insertion.Active, "paste receives the live session predicate");
            report.Check(insertion.Keys is not null && insertion.Keys.SequenceEqual(ShortcutBinding.Parse(f.State.Config.Shortcut).Keys),
                "paste waits for the configured shortcut keys");
            report.Check(session.Bytes == 10 * 3200 && session.Bytes == mic.Snapshot().Length, "recognition receives every captured frame");
            report.Check(f.Sessions.Count == 1 && !f.Result.IsVisible, "batch recognition publishes no intermediate result card");
            var entry = f.State.History.Entries.Single();
            report.Check(entry.Status == HistoryStatus.Completed && entry.Text == FinalText && !f.AudioExists(entry.Id),
                "history entry completed with the transcript and no retry audio");
            report.Check(!f.Overlay.IsVisible && !f.CancelEnabled && !f.Result.IsVisible && f.State.CanChangeData,
                "after delivery: capsule hidden, Escape released, no card, data unlocked");
            report.Check(f.Phases.SequenceEqual([DictationPhase.Connecting, DictationPhase.Recording, DictationPhase.Finishing, DictationPhase.Idle]),
                "activity notifications: connecting, recording, finishing, idle", string.Join(",", f.Phases));
            report.Check(mic.Disposals == 1 && session.Disposals == 1, "microphone and recognition released once");
            report.Check(f.Dictation.Controller.CanShowLastResult, Tray + " last result is enabled");
            f.Dictation.Controller.ShowLastResult();
            report.Check(f.Result.IsVisible && f.Result.Result.Text == FinalText && f.Result.TitleText.Text == L10n.Get("App.CurrentResult"),
                Tray + " last result opens the card with the transcript");
        }

        using (var f = new Fixture(app, root, microphone, new Settings { StreamingOutput = true }))
        {
            await f.Dictation.ToggleAsync();
            var mic = f.Microphones.Single();
            report.Check(await Until(() => mic.Emitted == 10), "streaming: microphone delivers frames");
            report.Check(await Until(() => f.Result.IsVisible && f.Result.TitleText.Text == L10n.Get("ResultWindow.Streaming")
                && f.Result.Result.Text == PartialText), "streaming output shows the live transcript in the card");
            f.Overlay.RequestFinish();
            report.Check(await Until(() => f.Dictation.IsIdle), "capsule Finish button ends the recording");
            await f.Dictation.Controller.Completion;
            // The shared fixture has no streaming input target (macOS has none; Windows finds none here):
            // the card shows the live transcript. The Windows head checks a target that takes it.
            report.Check(f.Insertions.Single().Text == FinalText && !f.Result.IsVisible, "streaming without a target pastes once at completion and closes the preview card");
            f.Dictation.Controller.ShowLastResult();
            report.Check(f.Result.IsVisible && f.Result.Result.Text == FinalText, "the tray can recover the final streaming transcript after paste");
            report.Check(f.State.History.Entries.Single().Status == HistoryStatus.Completed, "streaming: history entry completed");
        }

        using (var f = new Fixture(app, root, microphone))
        {
            f.PendingSessions.Enqueue(new SimulatedRecognition(FinalText, new IOException("simulated upload failure")));
            await f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Microphones.Single().Emitted == 10), "recognition failure: recording under way");
            await f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Dictation.IsIdle && f.Result.IsVisible && f.Result.Retry.IsVisible),
                "recognition failure shows the card with retry");
            await f.Dictation.Controller.Completion;
            report.Check(f.Insertions.Count == 0 && f.State.History.Entries.Single().Status == HistoryStatus.Failed,
                "recognition failure: nothing pasted, history entry failed");
        }

        using (var f = new Fixture(app, root, microphone))
        {
            await f.Dictation.ToggleAsync();
            var mic = f.Microphones.Single();
            report.Check(await Until(() => mic.Emitted >= 2), "cancel: recording under way");
            f.Overlay.RequestCancel();
            report.Check(await Until(() => f.Dictation.IsIdle), "capsule Cancel button ends the recording");
            report.Check(f.State.History.Entries.Count == 0 && f.Insertions.Count == 0 && !f.Result.IsVisible && !f.Overlay.IsVisible
                && mic.Disposals == 1 && f.Sessions.Count == 0 && !f.CancelEnabled,
                "cancel: no history, no paste, no card, resources released");
        }

        using (var f = new Fixture(app, root, microphone))
        {
            await f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Microphones.Single().Emitted >= 2), "Escape: recording under way");
            await f.Dictation.CancelAsync();
            report.Check(f.Dictation.IsIdle && f.State.History.Entries.Count == 0, "shortcut Cancel (Escape) cancels the recording");
        }

        await GovernanceChecksAsync(app, root, microphone, report);

        using (var tray = new TrayMenu(app, trayIcon, () => false, () => L10n.Get("App.TrayTitle") + ShortcutBinding.Parse(ShortcutBinding.DefaultSetting).Label))
            report.Check(tray.ToolTip == L10n.Get("App.TrayTitle") + ShortcutBinding.Parse(ShortcutBinding.DefaultSetting).Label,
                Tray + " tooltip comes from the app (title and shortcut)");

        await RetryCancellationChecksAsync(app, root, microphone, report);
        await QuitChecksAsync(app, root, microphone, report);
    }

    // e42e2e9: recording while the prepared connection reconnects, recording without a readable
    // history, and the bounded local diagnostics file (the head checks where its data folder is).
    static async Task GovernanceChecksAsync(App app, string root, Func<IAudioRecording, IAudioRecording> microphone, Report report)
    {
        await MicrophoneWarningChecksAsync(app, root, microphone, report);
        await AudioExitBudgetChecksAsync(app, root, microphone, report);
        string reconnecting = L10n.Get("Overlay.Reconnecting");
        using (var f = new Fixture(app, root, microphone))
        {
            f.State.CommitSettings(f.State.Config with { StreamingOutput = true }, () => { });
            f.Reconnecting = true;
            var session = new SimulatedRecognition(FinalText) { ConnectGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            f.PendingSessions.Enqueue(session);
            var starting = f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Overlay.IsVisible && f.Overlay.Status.Text == reconnecting),
                "reconnecting: recording starts at once and the capsule says it is reconnecting");
            report.Check(f.Overlay.Width == 268 && f.Overlay.ReconnectFinishButton.IsVisible && f.Overlay.BusyCancelButton.IsVisible
                && !f.Overlay.RecordingControls.IsVisible && f.Dictation.Controller.Phase == DictationPhase.Recording,
                "reconnecting: the same 268 DIP capsule keeps Finish and Cancel while audio is captured");
            session.ConnectGate.SetResult();
            await starting;
            report.Check(f.Overlay.Width == 268 && f.Overlay.RecordingControls.IsVisible && !f.Overlay.StatusControls.IsVisible,
                "reconnected: the capsule returns to the recording waveform");
            await f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Dictation.IsIdle && f.Result.Result.Text == FinalText), "reconnected recording finishes normally");
            await f.Dictation.Controller.Completion;
        }

        using (var f = new Fixture(app, root, microphone))
        {
            f.State.CommitSettings(f.State.Config with { StreamingOutput = true }, () => { });
            f.Reconnecting = true;
            var session = new SimulatedRecognition(FinalText) { ConnectGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            f.PendingSessions.Enqueue(session);
            var starting = f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Overlay.IsVisible && f.Microphones.Count == 1 && f.Microphones[0].Emitted >= 3),
                "finish while reconnecting: audio is captured during the reconnect");
            int stops = 0;
            f.Overlay.FinishRequested += () => stops++;
            f.Overlay.RequestFinish(); f.Overlay.RequestFinish();
            report.Check(stops == 1 && f.Dictation.Controller.Phase == DictationPhase.Finishing && f.Overlay.IsVisible && f.Overlay.Status.Text == L10n.Get("Overlay.Finishing"),
                "finish while reconnecting: the capsule's Finish ends the recording once");
            session.ConnectGate.SetResult();
            await starting;
            report.Check(await Until(() => f.Dictation.IsIdle && f.Result.Result.Text == FinalText), "finish while reconnecting: the buffered audio is recognized and pasted");
            await f.Dictation.Controller.Completion;
            report.Check(session.Bytes == f.Microphones.Single().Snapshot().Length, "finish while reconnecting: every captured frame reaches recognition");

            var summary = f.Summaries.LastOrDefault();
            report.Check(f.Summaries.Count == 1 && summary is { Outcome: AttemptOutcome.Success, Failure: FailureKind.None }
                && summary.Stages.ContainsKey(AttemptStage.Connected) && summary.Stages[AttemptStage.DeliveryFinished] >= summary.Stages[AttemptStage.Stopped],
                "diagnostics: one summary with the measured client stages");
            await f.FlushDiagnosticsAsync();
            report.Check(File.Exists(f.DiagnosticsPath), "diagnostics: written in the background to dictation.jsonl in the data folder");
            string log = File.Exists(f.DiagnosticsPath) ? File.ReadAllText(f.DiagnosticsPath) : "";
            report.Check(summary is not null && !log.Contains(FinalText, StringComparison.Ordinal) && !log.Contains(PartialText, StringComparison.Ordinal)
                && !log.Contains(f.Keys.Key!, StringComparison.Ordinal) && log.Contains(summary.Id.ToString(), StringComparison.Ordinal),
                "diagnostics: the line identifies the attempt without transcript or key");
        }

        using (var f = new Fixture(app, root, microphone))
        {
            string index = Path.Combine(f.Folder, "history", "history.json");
            Directory.CreateDirectory(Path.GetDirectoryName(index)!);
            File.WriteAllText(index, "{broken");
            f.State.Load();
            report.Check(!f.State.History.IsAvailable && f.State.CanChangeData, "unavailable history: the startup load keeps the app usable");
            await f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Microphones.Single().Emitted == 10), "unavailable history: recording is allowed");
            await f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Dictation.IsIdle && f.Insertions.Count == 1), "unavailable history: the transcript is still pasted");
            await f.Dictation.Controller.Completion;
            report.Check(!f.Result.IsVisible && f.Notices.Count == 1, "unavailable history: successful delivery leaves a main-window notice without opening the result card");
            report.Check(File.ReadAllText(index) == "{broken" && f.State.History.Entries.Count == 0
                && !Directory.EnumerateFiles(Path.Combine(f.Folder, "history"), "*.pcm").Any(),
                "unavailable history: the damaged file is kept and no history or audio is written");
            report.Check(f.Summaries.SingleOrDefault()?.HistoryWarning == true, "unavailable history: the diagnostic records the persistence warning");
        }
    }

    // Quit, logout and shutdown reach the app as ShutdownRequested on the desktop lifetime, which
    // then closes every window (macOS aborts the logout when that fails). A real lifetime tracks
    // the windows here; only its main loop is not run.
    static ClassicDesktopStyleApplicationLifetime? quitLifetime;

    static ClassicDesktopStyleApplicationLifetime QuitLifetime()
    {
        if (quitLifetime is not null) return quitLifetime;
        var lifetime = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // Start() subscribes the window tracking first; it is private, as Start also runs the loop.
        var track = typeof(ClassicDesktopStyleApplicationLifetime).GetMethod("BeforeInit", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMethodException("ClassicDesktopStyleApplicationLifetime.BeforeInit (Avalonia changed; update the quit self-test)");
        track.Invoke(lifetime, null);
        return quitLifetime = lifetime;
    }

    static async Task RetryCancellationChecksAsync(App app, string root, Func<IAudioRecording, IAudioRecording> microphone, Report report)
    {
        foreach (bool streaming in new[] { false, true })
        foreach (string route in new[] { "capsule Cancel", "Escape", "tray Exit", "system quit" })
        using (var f = new Fixture(app, root, microphone, new Settings { StreamingOutput = streaming }))
        {
            Guid id = f.State.History.Begin();
            byte[] pcm = [1, 2, 3, 4];
            f.State.History.SaveAudio(id, pcm);
            f.State.History.Fail(id, PartialText, "original failure");
            var original = f.State.History.Find(id)!;
            var session = new SimulatedRecognition(FinalText)
            { ConnectGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            f.PendingSessions.Enqueue(session);
            Task starting = f.Dictation.RetryHistoryAsync(id);
            report.Check(await Until(() => f.Sessions.Count == 1) && f.CancelEnabled
                && f.State.History.Find(id)!.Status == HistoryStatus.Processing,
                route + ": retry is pending and cancellable");
            int shutdowns = 0;
            using (var exit = new AppExit(QuitLifetime(), f.State, f.Dictation, () => { }, () => shutdowns++))
            {
                switch (route)
                {
                    case "capsule Cancel": f.Overlay.RequestCancel(); break;
                    case "Escape": await f.Dictation.CancelAsync(); break;
                    case "tray Exit": await exit.ExitAsync(); break;
                    case "system quit":
                        report.Check(!QuitLifetime().TryShutdown(), "system quit: retry cancellation precedes shutdown");
                        break;
                }
                await starting;
                await f.Dictation.Controller.Completion;
                report.Check(await Until(() => f.Dictation.IsIdle) && f.State.History.Find(id) == original
                    && f.AudioExists(id) && f.State.History.ReadAudio(id).SequenceEqual(pcm)
                    && f.State.History.CanRetry(original),
                    route + ": original failure, partial text and PCM are restored for retry");
                report.Check(!f.Result.IsVisible && !f.Overlay.IsVisible && !f.CancelEnabled
                    && f.Insertions.Count == 0 && f.Microphones.Count == 0,
                    route + ": cancellation is silent and opens no microphone");
                if (route is "tray Exit" or "system quit")
                {
                    report.Check(await Until(() => shutdowns == 1) && f.State.Exiting,
                        route + ": exits after restoring the failed retry");
                    var reloaded = new HistoryStore(Path.Combine(f.Folder, "history")); reloaded.Load();
                    report.Check(reloaded.Find(id) == original && reloaded.CanRetry(original),
                        route + ": next launch retains the original failed entry and retry audio");
                }
                else
                {
                    report.Check(f.Dictation.Controller.CanShowLastResult, route + ": tray last result is enabled");
                    f.Dictation.Controller.ShowLastResult();
                    report.Check(f.Result.IsVisible && f.Result.Retry.IsVisible && f.Result.Result.Text == PartialText
                        && f.Result.Reason.Text == original.Error, route + ": tray card offers Retry with the original failure");
                    f.Result.RequestRetry();
                    report.Check(await Until(() => f.Dictation.IsIdle && f.State.History.Find(id)!.Status == HistoryStatus.Completed)
                        && !f.AudioExists(id), route + ": Retry succeeds on the restored history row");
                }
            }
        }
    }

    static async Task QuitChecksAsync(App app, string root, Func<IAudioRecording, IAudioRecording> microphone, Report report)
    {
        var lifetime = QuitLifetime();
        using var f = new Fixture(app, root, microphone);
        // Before any quit handling: the hidden main window closes for a system request (close
        // reason ApplicationShutdown) although the app is not exiting. The window after it plays
        // the reviewed failure, a hidden window that always cancels: TryShutdown fails.
        var hidden = new MainWindow(f.State);
        hidden.Show(); hidden.Close();
        bool block = true;
        var blocker = new Window { Width = 120, Height = 80 };
        blocker.Closing += (_, e) => e.Cancel = block;
        blocker.Show(); blocker.Hide();
        report.Check(!lifetime.TryShutdown() && lifetime.Windows.Contains(blocker),
            "quit: a hidden window that always cancels closing makes TryShutdown fail (the reviewed failure)");
        report.Check(!lifetime.Windows.Contains(hidden) && !f.State.Exiting,
            "quit: a system request closes the hidden main window even when the app is not exiting");
        block = false; blocker.Close();

        int stops = 0, shutdowns = 0;
        using var exit = new AppExit(lifetime, f.State, f.Dictation, () => stops++, () => shutdowns++);
        var main = new MainWindow(f.State);
        main.Show(); main.Close();
        report.Check(lifetime.Windows.Contains(main) && !main.IsVisible && !f.State.Exiting,
            "quit: the user closing the main window only hides it");

        f.State.BeginDataTransfer();
        report.Check(!lifetime.TryShutdown() && lifetime.Windows.Contains(main) && !f.State.Exiting && stops == 0,
            "quit: refused while a backup or restore transfers data");
        f.State.EndDataTransfer();

        var audioOpening = new TaskCompletionSource<IDisposable?>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.StartAudioDucking = () => audioOpening.Task;
        await f.Dictation.ToggleAsync();
        report.Check(await Until(() => f.Microphones.Single().Emitted >= 2), "quit while recording: recording under way");
        Guid firstRecordingId = f.State.History.Entries.Single().Id;
        Task cancelling = f.Dictation.CancelAsync();
        report.Check(await Until(() => f.Microphones.Single().Disposals > 0) && !cancelling.IsCompleted,
            "quit during cancellation: audio restoration still owns the recording");
        report.Check(!lifetime.TryShutdown() && lifetime.Windows.Contains(main),
            "quit while recording: the request waits for the recording to be cancelled");
        report.Check(shutdowns == 0, "quit during cancellation: repeated cancel does not bypass pending audio restoration");
        audioOpening.SetResult(null);
        await cancelling;
        report.Check(await Until(() => shutdowns == 1) && f.Dictation.IsIdle && f.State.History.Entries.Count == 0
            && !f.AudioExists(firstRecordingId) && f.State.Exiting && stops == 1,
            "quit during first recording: history and PCM are removed, then the app shuts down (tray Exit path)");
        main.Close();
        report.Check(!lifetime.Windows.Contains(main), "quit: once exiting, the main window closes");
    }

    // Runs after the dispatcher loop: TryShutdown succeeds only when every window closed, and
    // then shuts the dispatcher down.
    static void IdleQuitCheck(App app, string root, Func<IAudioRecording, IAudioRecording> microphone, Report report)
    {
        if (quitLifetime is not { } lifetime) { report.Check(false, "quit when idle: lifetime prepared by the scenario"); return; }
        using var f = new Fixture(app, root, microphone);
        int stops = 0, shutdowns = 0;
        using var exit = new AppExit(lifetime, f.State, f.Dictation, () => stops++, () => shutdowns++);
        var main = new MainWindow(f.State);
        var dialog = new Window { Width = 120, Height = 80 };
        main.Show(); dialog.Show(main); main.Close();
        bool exited = false;
        lifetime.Exit += (_, _) => exited = true;
        bool accepted = lifetime.TryShutdown();
        report.Check(accepted && exited && lifetime.Windows.Count == 0 && !main.IsVisible && f.State.Exiting && stops == 1 && shutdowns == 0,
            "quit when idle: TryShutdown succeeds with the main window hidden and an owned dialog open, so logout and shutdown proceed",
            $"accepted={accepted} exited={exited} windows={lifetime.Windows.Count} exiting={f.State.Exiting}");
    }

    static async Task CloudAsync(App app, string root, byte[] pcm, IKeyStore keys, Report report, bool streaming, bool cancel)
    {
        L10n.SetLanguage("zh-Hans");
        var clock = Stopwatch.StartNew();
        var state = NewState(Path.Combine(root, "data"), app, new Settings { StreamingOutput = streaming }, keys);
        state.Load();
        string? key = state.Keys.Load(throwOnError: true);
        if (string.IsNullOrWhiteSpace(key)) { report.Check(false, Windows ? "API key found in Credential Manager" : "API key found in the Keychain"); return; }
        if (!streaming)
        {
            using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var connected = await AppState.ConnectToCloud(key, false, state.Config.Polish, state.Vocabulary.Snapshot(), probe.Token);
            report.Check(connected.CorrectionAvailable, "batch connection test validates speech and text services");
        }
        var overlay = new Overlay(PreviewDiagnostics.NoPlatformWindows) { Offscreen = true };
        var result = new ResultWindow(PreviewDiagnostics.NoPlatformWindows, _ => Task.CompletedTask) { Offscreen = true };
        TimedRecognition? timed = null;
        ReplayMicrophone? microphone = null;
        var insertions = new List<string>();
        AttemptSummary? attempt = null;
        var ports = new DictationPorts
        {
            Correct = (key, text, vocabulary, token) => new TranscriptCorrection(key).CorrectAsync(text, vocabulary, token),
            Microphone = _ => microphone = new ReplayMicrophone(pcm, streaming),
            Transcribe = (k, audio, trace, token) => new BatchRecognition(k, state.Vocabulary.Snapshot(), []).TranscribeAsync(audio, trace, token),
            Recognition = k => timed = new TimedRecognition(DictationPorts.DashScope(state, k, null), clock),
            Insert = (text, _, _, _, _) => { insertions.Add(text); return Task.FromResult(new InputDelivery(true, false, "")); },
            CaptureStreamingTarget = NoStreamingTarget,
            EnableCancel = _ => { },
            ConfigureKey = () => report.Check(false, "API key available"),
            HistoryMessage = _ => { },
            Reconnecting = () => false,
            // Stage timings only, kept in the report instead of the user's diagnostics file.
            RecordDiagnostic = summary => attempt = summary,
        };
        var dictation = new DictationBridge(state, overlay, result, ports);
        try
        {
            double started = clock.Elapsed.TotalSeconds;
            await dictation.ToggleAsync();
            report.Check(microphone is not null && (streaming ? timed is not null : timed is null) && dictation.Controller.Phase == DictationPhase.Recording,
                "recording started using the selected recognition mode", result.IsVisible ? result.Reason.Text : null);
            if (microphone is null || dictation.IsIdle) return;
            await microphone.Done.WaitAsync(TimeSpan.FromSeconds(pcm.Length / 32000.0 + 30));
            double stopped = clock.Elapsed.TotalSeconds;
            await dictation.ToggleAsync();
            if (cancel)
            {
                await Task.Delay(500);
                bool processing = dictation.Controller.Phase == DictationPhase.Finishing;
                await dictation.CancelAsync();
                await dictation.Controller.Completion;
                report.Check(processing && dictation.IsIdle && insertions.Count == 0 && state.History.Entries.Count == 0
                    && !overlay.IsVisible && !result.IsVisible, "cancelling a real batch request stops processing without delivery or retained cancelled audio");
                report.Info["cancelledAfterSeconds"] = clock.Elapsed.TotalSeconds - stopped;
                report.Info["diagnostic.recognition"] = attempt?.Recognition;
                return;
            }
            bool idle = await Until(() => dictation.IsIdle, 65_000 * (1 + pcm.Length / BatchRecognition.MaxChunkBytes));
            double done = clock.Elapsed.TotalSeconds;
            await dictation.Controller.Completion;
            string text = streaming ? result.Result.Text ?? "" : insertions.SingleOrDefault() ?? "";
            report.Info["text"] = text;
            report.Info["audioSeconds"] = pcm.Length / 32000.0;
            report.Info["connectSeconds"] = timed?.ConnectSeconds - started;
            report.Info["firstUpdateSeconds"] = timed?.FirstUpdateAt - started;
            report.Info["afterEndSeconds"] = done - stopped;
            report.Info["history"] = state.History.Entries.FirstOrDefault()?.Status.ToString();
            if (attempt is not null)
            {
                report.Info["diagnostic.stagesMs"] = attempt.Stages.ToDictionary(s => s.Key.ToString(), s => s.Value);
                report.Info["diagnostic.recognition"] = attempt.Recognition.Select(t => new { t.RequestedMs, t.ReadyMs, t.UploadFinishedMs, t.ResultMs, t.Bytes, t.Frames, t.SendWaitMs }).ToArray();
            }
            if (result.IsVisible) report.Info["card"] = result.Reason.Text;
            report.Check(idle, "recognition finished within the bounded per-request budget");
            report.Check(text.Length > 0, "a transcript reached the selected output path");
            report.Check(state.History.Entries.SingleOrDefault()?.Status == HistoryStatus.Completed, "isolated history entry completed");
        }
        finally
        {
            await dictation.CancelAsync();
            overlay.Close(); result.Close();
        }
    }

    internal static async Task<bool> Until(Func<bool> done, int milliseconds = 5000)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.ElapsedMilliseconds > milliseconds) return false;
            await Task.Delay(5);
        }
        return true;
    }

    // RIFF/WAVE with a PCM fmt chunk: 1 channel, 16 kHz, 16 bits (the recognition input format).
    static byte[] ReadPcm(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        if (file.Length < 12 || !file.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !file.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("Not a RIFF/WAVE file: " + path);
        bool format = false;
        for (int pos = 12; pos + 8 <= file.Length;)
        {
            var id = file.AsSpan(pos, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(pos + 4));
            int body = pos + 8;
            if (size < 0 || body + size > file.Length) size = file.Length - body;
            if (id.SequenceEqual("fmt "u8))
            {
                var fmt = file.AsSpan(body, size);
                if (fmt.Length < 16 || BinaryPrimitives.ReadInt16LittleEndian(fmt) != 1 || BinaryPrimitives.ReadInt16LittleEndian(fmt[2..]) != 1
                    || BinaryPrimitives.ReadInt32LittleEndian(fmt[4..]) != 16000 || BinaryPrimitives.ReadInt16LittleEndian(fmt[14..]) != 16)
                    throw new InvalidDataException("Expected 16 kHz mono 16-bit PCM: " + path);
                format = true;
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (!format) throw new InvalidDataException("The data chunk precedes the fmt chunk: " + path);
                return file.AsSpan(body, size & ~1).ToArray();
            }
            pos = body + size + (size & 1);
        }
        throw new InvalidDataException("No PCM data chunk: " + path);
    }

    // What the shared self-test takes from the platform head (see RunSelfTest).
    internal sealed record SelfTestPlatform(PlatformKind Kind, Func<IAudioRecording, IAudioRecording> Microphone, TrayIconImage TrayIcon,
        Func<App, string, Report, Task> Checks);

    internal sealed class Report
    {
        public readonly List<string> Passed = [];
        public readonly List<object> Failures = [];
        public readonly Dictionary<string, object?> Info = [];

        public void Check(bool ok, string label, string? detail = null)
        {
            if (ok) Passed.Add(label); else Failures.Add(new { label, detail });
            Console.WriteLine((ok ? "PASS " : "FAIL ") + label + (ok || detail is null ? "" : ": " + detail));
        }

        public int Write(string path, object header)
        {
            bool ok = Failures.Count == 0 && Passed.Count > 0;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new { ok, header, passed = Passed.Count, failed = Failures.Count, checks = Passed, failures = Failures, info = Info },
                new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            Console.WriteLine($"{Passed.Count} passed, {Failures.Count} failed: {path}");
            return ok ? 0 : 1;
        }
    }

    internal sealed class MemoryKeys : IKeyStore
    {
        public string? Key = "selftest-key";
        public string? Load(bool throwOnError = false) => Key;
        public void Save(string? key) => Key = key;
    }

    internal static Task<IStreamingInput?> NoStreamingTarget() => Task.FromResult<IStreamingInput?>(null);

    // An isolated state for the dictation flow; the settings page's services are not part of it.
    static AppState NewState(string folder, App app, Settings config, IKeyStore keys) => new(folder, app.Themes, config)
    {
        Platform = platform,
        Keys = keys,
        Microphones = () => [], // The tray lists simulated devices only.
        LevelSource = _ => throw new NotSupportedException("The dictation self-test has no settings page."),
        SaveSettings = (_, _) => throw new NotSupportedException("The dictation self-test never saves settings."),
        TestConnection = (_, _, _, _, _) => throw new NotSupportedException("The dictation self-test has no settings page."),
    };

    static async Task MicrophoneWarningChecksAsync(App app, string root, Func<IAudioRecording, IAudioRecording> microphone, Report report)
    {
        using var f = new Fixture(app, root, microphone);
        f.State.CommitSettings(f.State.Config with { StreamingOutput = true }, () => { });
        f.Reconnecting = true;
        f.NextMicrophone = () => new SimulatedMicrophone(0);
        var session = new SimulatedRecognition(FinalText) { ConnectGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        f.PendingSessions.Enqueue(session);
        var watch = Stopwatch.StartNew();
        Task start = f.Dictation.ToggleAsync();
        report.Check(await Until(() => f.Overlay.ReconnectMicrophoneWarning.IsVisible),
            "silent microphone: real dispatcher timer warns before recognition connects");
        report.Check(watch.Elapsed >= TimeSpan.FromSeconds(3) && !start.IsCompleted
            && f.Dictation.Controller.Phase == DictationPhase.Recording && f.Overlay.ReconnectFinishButton.IsEnabled
            && f.Overlay.BusyCancelButton.IsEnabled && !f.Result.IsVisible,
            "silent microphone: three-second reminder keeps recording and both actions available");
        session.ConnectGate.SetResult();
        await start;
        report.Check(f.Overlay.MicrophoneWarning.IsVisible && f.Overlay.RecordingControls.IsVisible && f.Overlay.Height == 64,
            "silent microphone: connecting successfully retains the warning and waveform");
        f.Microphones.Single().EmitLevel(.02f);
        report.Check(await Until(() => !f.Overlay.MicrophoneWarning.IsVisible) && f.Overlay.Width == 268,
            "silent microphone: a sound callback clears the warning and restores capsule width");
        await f.Dictation.CancelAsync();
        await f.Dictation.Controller.Completion;

        f.Reconnecting = false;
        f.State.CommitSettings(f.State.Config with { StreamingOutput = false }, () => { });
        f.NextMicrophone = () => new SimulatedMicrophone(0);
        await f.Dictation.ToggleAsync();
        report.Check(await Until(() => f.Overlay.MicrophoneWarning.IsVisible),
            "silent microphone: the timer restarts for a new batch recording");
        f.Overlay.RequestFinish();
        report.Check(!f.Overlay.MicrophoneWarning.IsVisible && f.Overlay.IsVisible
            && f.Overlay.Status.Text == L10n.Get("Overlay.Finishing"),
            "silent microphone: Finish removes the warning and keeps the transcription status");
        report.Check(await Until(() => f.Dictation.IsIdle),
            "silent microphone: finishing completes before the fixture is removed");
        await f.Dictation.Controller.Completion;
    }

    static async Task CorrectionChecksAsync(App app, string root, Func<IAudioRecording, IAudioRecording> microphone, Report report)
    {
        foreach (bool streaming in new[] { false, true })
        foreach (bool polish in new[] { false, true })
        {
            using var f = new Fixture(app, root, microphone, new Settings { StreamingOutput = streaming, Polish = polish });
            f.State.Vocabulary.Add(["sudo", "Typeless"]);
            f.Correct = (_, _, _) => Task.FromResult(new CorrectionResult("corrected fixture text", CorrectionOutcome.Success));
            await f.Dictation.ToggleAsync();
            await Until(() => f.Microphones.Count > 0 && f.Microphones[0].Snapshot().Length > 0);
            await f.Dictation.Controller.StopAsync(); await f.Dictation.Controller.Completion;
            bool expected = !streaming && polish;
            report.Check(f.Corrections.Count == (expected ? 1 : 0)
                && f.State.History.Entries.Single().Text == (expected ? "corrected fixture text" : FinalText),
                "correction wiring: only polished batch uses the text stage and stores final delivery");
            if (expected) report.Check(f.Corrections[0].Vocabulary.SequenceEqual(new[] { "sudo", "Typeless" })
                && f.Insertions.Single().Text == "corrected fixture text", "correction wiring: complete dictionary snapshot and one corrected insertion");
        }
        using (var f = new Fixture(app, root, microphone))
        {
            var main = new MainWindow(f.State);
            try
            {
                f.Correct = (text, _, _) => Task.FromResult(new CorrectionResult(text, CorrectionOutcome.Timeout));
                await f.Dictation.ToggleAsync();
                await Until(() => f.Microphones.Count > 0 && f.Microphones[0].Snapshot().Length > 0);
                await f.Dictation.Controller.StopAsync(); await f.Dictation.Controller.Completion;
                report.Check(f.State.CorrectionFallback && main.Feedback.Text == L10n.Get("App.CorrectionFallback")
                    && !main.IsVisible && !f.Result.IsVisible && f.Insertions.Single().Text == FinalText,
                    "correction fallback: original delivered once, existing home status updated without a popup or activation");
                L10n.SetLanguage("en");
                report.Check(main.Feedback.Text == L10n.Get("App.CorrectionFallback"), "correction status retranslates in the existing hidden window");
                L10n.SetLanguage("zh-Hans");
                await f.Dictation.ToggleAsync();
                report.Check(!f.State.CorrectionFallback && string.IsNullOrEmpty(main.Feedback.Text), "next recording clears the previous fallback status");
                await f.Dictation.CancelAsync(); await f.Dictation.Controller.Completion;
                await f.FlushDiagnosticsAsync();
                string diagnostics = File.ReadAllText(f.DiagnosticsPath);
                report.Check(!diagnostics.Contains(FinalText) && !diagnostics.Contains("selftest-key") && !diagnostics.Contains("Typeless"),
                    "correction diagnostics contain no transcript, key or dictionary words");
            }
            finally { f.State.Exiting = true; main.Close(); }
        }
    }

    // The real assembly with simulated platform ports and offscreen windows, over an isolated folder.
    // microphone wraps each simulated device the way the head wraps its native one.
    internal sealed class Fixture : IDisposable
    {
        readonly string folder;
        readonly List<Task> diagnosticWrites = [];
        public readonly MemoryKeys Keys = new();
        public readonly AppState State;
        public readonly Overlay Overlay = new(PreviewDiagnostics.NoPlatformWindows) { Offscreen = true };
        public readonly ResultWindow Result = new(PreviewDiagnostics.NoPlatformWindows, _ => Task.CompletedTask) { Offscreen = true };
        public readonly DictationBridge Dictation;
        public readonly List<SimulatedMicrophone> Microphones = [];
        public readonly List<SimulatedRecognition> Sessions = [];
        public readonly Queue<SimulatedRecognition> PendingSessions = new();
        public readonly List<(string Text, bool Active, int[] Keys)> Insertions = [];
        public readonly List<string> Notices = [];
        public readonly List<DictationPhase> Phases = [];
        public Func<SimulatedMicrophone>? NextMicrophone;
        public Exception? MicrophoneOpenError;
        public Func<Task> AuthorizeMicrophone = () => Task.CompletedTask;
        public Func<Task<IDisposable?>> StartAudioDucking = () => Task.FromResult<IDisposable?>(null);
        // The streaming input target the platform finds when a streaming recording starts.
        public Func<Task<IStreamingInput?>> StreamingTarget = NoStreamingTarget;
        public bool CancelEnabled, Reconnecting;
        public int KeyPrompts;
        public readonly List<AttemptSummary> Summaries = [];

        public Fixture(App app, string root, Func<IAudioRecording, IAudioRecording> microphone, Settings? config = null, Func<Exception, string?, string>? startMessage = null)
        {
            folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
            State = NewState(folder, app, config ?? new Settings(), Keys);
            State.Load();
            var ports = new DictationPorts
            {
                MicrophoneStartMessage = startMessage ?? MicrophoneStartError.Describe,
                Correct = (key, text, vocabulary, token) =>
                {
                    Corrections.Add((text, vocabulary.ToArray()));
                    return Correct(text, vocabulary, token);
                },
                StartMicrophone = start => { start(); return Task.CompletedTask; },
                AuthorizeMicrophone = () => AuthorizeMicrophone(),
                StartAudioDucking = () => StartAudioDucking(),
                Microphone = _ =>
                {
                    if (MicrophoneOpenError is { } openError) throw openError;
                    var device = NextMicrophone?.Invoke() ?? new SimulatedMicrophone(10);
                    NextMicrophone = null;
                    Microphones.Add(device);
                    return microphone(device);
                },
                Transcribe = async (key, audio, trace, token) =>
                {
                    var session = PendingSessions.Count > 0 ? PendingSessions.Dequeue() : new SimulatedRecognition(FinalText);
                    Sessions.Add(session);
                    await using (session)
                    {
                        ((IRecognitionSession)session).AttachTrace(trace);
                        await session.ConnectAsync(token);
                        var channel = Channel.CreateUnbounded<byte[]>();
                        channel.Writer.TryWrite(audio); channel.Writer.TryComplete();
                        return await session.RunAsync(channel.Reader, token);
                    }
                },
                Recognition = _ =>
                {
                    var session = PendingSessions.Count > 0 ? PendingSessions.Dequeue() : new SimulatedRecognition(FinalText);
                    Sessions.Add(session);
                    return session;
                },
                Insert = (text, active, keys, token, report) =>
                {
                    Insertions.Add((text, active(), keys));
                    return Task.FromResult(new InputDelivery(true, false, ""));
                },
                CaptureStreamingTarget = () => StreamingTarget(),
                EnableCancel = enabled => CancelEnabled = enabled,
                ConfigureKey = () => KeyPrompts++,
                HistoryMessage = text => Notices.Add(text()),
                Reconnecting = () => Reconnecting,
                // The app's writer (DictationPorts.Diagnostics) over the isolated data folder, keeping
                // each background write so Dispose can wait for it.
                RecordDiagnostic = summary => { Summaries.Add(summary); diagnosticWrites.Add(DictationPorts.WriteDiagnostic(State, summary)); },
            };
            Dictation = new DictationBridge(State, Overlay, Result, ports);
            State.Dictation = Dictation;
            Dictation.ActivityChanged += () => Phases.Add(Dictation.Controller.Phase);
        }

        public string Folder => folder;
        public readonly List<(string Text, string[] Vocabulary)> Corrections = [];
        public Func<string, IReadOnlyList<string>, CancellationToken, Task<CorrectionResult>> Correct =
            (text, _, _) => Task.FromResult(new CorrectionResult(text, CorrectionOutcome.Success));
        public string DiagnosticsPath => Path.Combine(folder, "diagnostics", "events-0.jsonl");
        public Task FlushDiagnosticsAsync() => Task.WhenAll(diagnosticWrites);
        public bool AudioExists(Guid id) => File.Exists(Path.Combine(folder, "history", id.ToString("N") + ".pcm"));

        public void Dispose()
        {
            Overlay.Close(); Result.Close();
            // dictation.jsonl is appended on the thread pool and the app does not wait for it. Removing
            // the folder while the last append still has the file open fails on Windows (sharing
            // violation), and an append after the removal would recreate the folder; so wait first.
            Task.WaitAll(diagnosticWrites);
            LocalDiagnostics.FlushAsync(folder).GetAwaiter().GetResult();
            Directory.Delete(folder, true);
        }
    }

    // A native-like device: frames and levels arrive on a background thread, 100 ms of
    // 16 kHz mono 16-bit PCM (a 440 Hz tone) each.
    internal sealed class SimulatedMicrophone(int frames, Exception? startError = null) : IAudioRecording
    {
        readonly List<byte> audio = [];
        readonly object gate = new();
        readonly CancellationTokenSource stop = new();
        Task pump = Task.CompletedTask;
        int emitted;
        public int Emitted => Volatile.Read(ref emitted);
        public int Disposals;
        public event Action<byte[]>? Frame;
        public event Action<long>? FirstAudio;
        public event Action<float>? Level;
        public event Action<Exception>? Failed;

        public void Start()
        {
            if (startError is not null) throw startError;
            pump = Task.Run(async () =>
            {
                for (int i = 0; i < frames && !stop.IsCancellationRequested; i++)
                {
                    byte[] frame = Tone(i);
                    if (i == 0) FirstAudio?.Invoke(System.Diagnostics.Stopwatch.GetTimestamp());
                    lock (gate) audio.AddRange(frame);
                    Frame?.Invoke(frame);
                    Level?.Invoke(0.2f);
                    Interlocked.Increment(ref emitted);
                    await Task.Delay(5);
                }
            });
        }

        public void Stop() => stop.Cancel();
        public void EmitLevel(float value) => _ = Task.Run(() => Level?.Invoke(value));
        public void Fail(Exception error) => _ = Task.Run(() => Failed?.Invoke(error));
        public async Task<byte[]> StopAsync() { stop.Cancel(); await pump; return Snapshot(); }
        public byte[] Seal() { stop.Cancel(); return Snapshot(); }
        public byte[] Snapshot() { lock (gate) return audio.ToArray(); }
        public void Dispose() { stop.Cancel(); Disposals++; }

        static byte[] Tone(int index)
        {
            var frame = new byte[3200];
            for (int i = 0; i < 1600; i++)
            {
                double t = (index * 1600 + i) / 16000.0;
                BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(i * 2), (short)(Math.Sin(2 * Math.PI * 440 * t) * 0.3 * short.MaxValue));
            }
            return frame;
        }
    }

    // Reads the controller's frames like DashScopeSession; updates come from a worker thread.
    internal sealed class SimulatedRecognition(string text, Exception? runError = null) : IRecognitionSession
    {
        public int Bytes, Disposals;
        public bool UpdatedOffUiThread;
        // Holds the connection open (a reconnect in progress) until released.
        public TaskCompletionSource? ConnectGate;
        public event Action<Transcript>? Updated;
        public async Task ConnectAsync(CancellationToken token)
        {
            await Task.Delay(20, token);
            if (ConnectGate is not null) await ConnectGate.Task.WaitAsync(token);
        }

        public async Task<string> RunAsync(ChannelReader<byte[]> audio, CancellationToken token)
        {
            int frames = 0;
            await foreach (var frame in audio.ReadAllAsync(token))
            {
                Bytes += frame.Length;
                if (++frames == 2)
                    await Task.Run(() => { UpdatedOffUiThread = !Dispatcher.UIThread.CheckAccess(); Updated?.Invoke(new(PartialText, false)); }, token);
            }
            if (runError is not null) throw runError;
            await Task.Run(() => Updated?.Invoke(new(text, true, text)), token);
            return text;
        }

        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }

    // Replay from a background thread. Real-time recognition is paced; batch tests
    // accelerate local capture and measure only the real HTTP processing after stop.
    sealed class ReplayMicrophone(byte[] pcm, bool paced) : IAudioRecording
    {
        readonly CancellationTokenSource stop = new();
        readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int position;
        public Task Done => done.Task;
        public event Action<byte[]>? Frame;
        public event Action<long>? FirstAudio { add { } remove { } }
        public event Action<float>? Level;
        public event Action<Exception>? Failed;

        public void Start() => _ = Task.Run(async () =>
        {
            var clock = Stopwatch.StartNew();
            try
            {
                for (int pos = 0; pos < pcm.Length && !stop.IsCancellationRequested; pos += 3200)
                {
                    int size = Math.Min(3200, pcm.Length - pos);
                    var due = TimeSpan.FromSeconds((pos + size) / 32000.0) - clock.Elapsed;
                    if (paced && due > TimeSpan.Zero) await Task.Delay(due, stop.Token);
                    Frame?.Invoke(pcm.AsSpan(pos, size).ToArray());
                    Level?.Invoke(0.1f);
                    Volatile.Write(ref position, pos + size);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Failed?.Invoke(error); }
            finally { done.TrySetResult(); }
        });

        public async Task<byte[]> StopAsync() { stop.Cancel(); await done.Task; return Snapshot(); }
        public byte[] Seal() { stop.Cancel(); return Snapshot(); }
        public byte[] Snapshot() => pcm.AsSpan(0, Volatile.Read(ref position)).ToArray();
        public void Dispose() => stop.Cancel();
    }

    sealed class TimedRecognition(IRecognitionSession inner, Stopwatch clock) : IRecognitionSession
    {
        public double? ConnectSeconds, FirstUpdateAt;
        public event Action<Transcript>? Updated;
        bool subscribed;

        public async Task ConnectAsync(CancellationToken token)
        {
            if (!subscribed)
            {
                subscribed = true;
                inner.Updated += update =>
                {
                    if (FirstUpdateAt is null && update.Text.Length > 0) FirstUpdateAt = clock.Elapsed.TotalSeconds;
                    Updated?.Invoke(update);
                };
            }
            await inner.ConnectAsync(token);
            ConnectSeconds = clock.Elapsed.TotalSeconds;
        }

        public Task<string> RunAsync(ChannelReader<byte[]> audio, CancellationToken token) => inner.RunAsync(audio, token);
        public void AttachTrace(DictationTrace trace) => inner.AttachTrace(trace);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
