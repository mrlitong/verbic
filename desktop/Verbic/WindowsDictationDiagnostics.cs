using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using static Verbic.DictationDiagnostics;

namespace Verbic;

// The Windows part of --dictation-selftest, run by DictationDiagnostics after the shared scenario and
// written to the same report (MacDictationDiagnostics is the macOS counterpart): streaming into an
// input target, a microphone failure with the card's retry, the clipboard sequence the insert narrows,
// the port composition, the shortcut adapter's context rule, the single-instance lock and show request,
// key import, the data folder and the startup failure card. Simulated devices and isolated data: no
// hooks, windows, clipboard, credentials or the real instance names are touched.
internal static class WindowsDictationDiagnostics
{
    // NAudio's errors need no wrapper (MicrophoneTestSession maps their HRESULTs), so simulated devices
    // run as they are, as the app runs NAudio's; the tray checks load the real icon.
    public static int RunSelfTest(string[] args) => DictationDiagnostics.RunSelfTest(args,
        new SelfTestPlatform(PlatformKind.Windows, device => device, WindowsPlatform.TrayIcon, WindowsChecksAsync));

    static async Task WindowsChecksAsync(App app, string root, Report report)
    {
        foreach (var language in L10n.Languages)
        {
            L10n.SetLanguage(language.Culture);
            await PlatformDiagnostics.MicrophoneOpeningChecks(app, root, report, device => device, MicrophoneStartError.Describe,
            [
                (new COMException("Element not found", unchecked((int)0x80070490)), null, L10n.Get("App.NoMicrophone")),
                (new COMException("Element not found", unchecked((int)0x80070490)), "missing", L10n.Get("App.SelectedMicrophoneUnavailable")),
                (new COMException("Device invalidated", unchecked((int)0x88890004)), "unplugged", L10n.Get("App.SelectedMicrophoneUnavailable")),
                (new UnauthorizedAccessException("Access denied"), null, L10n.Get("MicrophoneTestSession.AccessDenied")),
                (new IOException("unknown device failure"), null, L10n.Get("App.MicrophoneError") + "unknown device failure"),
            ]);
        }
        L10n.SetLanguage("zh-Hans");
        await StreamingChecksAsync(app, root, report);
        await DeviceFailureChecksAsync(app, root, report);
        PortChecks(report);
        await InstanceChecksAsync(report);
        await SessionEndChecksAsync(app, root, report);
        TargetClientChecks(report);
        PlatformDiagnostics.KeyImportChecks(root, report, error => error is Win32Exception);
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Verbic");
        report.Check(Settings.Folder == folder, @"the app's data and diagnostics folder is %LOCALAPPDATA%\Verbic", Settings.Folder);
        await PlatformDiagnostics.StartupFailureChecks(root, report);
    }

    // The Windows streaming output: a field that takes revisions receives the transcript while it is
    // spoken (no paste, no card); when it stops accepting, the card takes over (the shared scenario
    // covers a recording that finds no target at all).
    static async Task StreamingChecksAsync(App app, string root, Report report)
    {
        using (var f = new Fixture(app, root, device => device, new Settings { StreamingOutput = true }))
        {
            var target = new SimulatedTarget(accepts: true);
            f.StreamingTarget = () => Task.FromResult<IStreamingInput?>(target);
            await f.Dictation.ToggleAsync();
            var mic = f.Microphones.Single();
            report.Check(await Until(() => mic.Emitted == 10 && target.Updates.Count > 0) && !f.Result.IsVisible,
                "streaming with an input target: the live transcript goes to the target, not the card");
            f.Overlay.RequestFinish();
            report.Check(await Until(() => f.Dictation.IsIdle), "streaming with an input target: the capsule's Finish ends the recording");
            await f.Dictation.Controller.Completion;
            report.Info["streaming.updates"] = target.Updates.ToArray();
            report.Check(target.Updates.LastOrDefault() == FinalText && f.Insertions.Count == 0 && !f.Result.IsVisible
                && f.State.History.Entries.Single().Status == HistoryStatus.Completed,
                "streaming with an input target: the final transcript is written there, nothing is pasted and no card shows");
        }

        using (var f = new Fixture(app, root, device => device, new Settings { StreamingOutput = true }))
        {
            var target = new SimulatedTarget(accepts: false);
            f.StreamingTarget = () => Task.FromResult<IStreamingInput?>(target);
            await f.Dictation.ToggleAsync();
            report.Check(await Until(() => target.Updates.Count > 0 && f.Result.IsVisible && f.Result.TitleText.Text == L10n.Get("ResultWindow.Streaming")),
                "streaming target that stops accepting: the card takes over the live transcript");
            f.Overlay.RequestFinish();
            report.Check(await Until(() => f.Dictation.IsIdle), "streaming target that stops accepting: Finish ends the recording");
            await f.Dictation.Controller.Completion;
            report.Check(target.Updates.Count == 1 && f.Insertions.Count == 0 && f.Result.IsVisible && f.Result.TitleText.Text == L10n.Get("ResultWindow.CopyLast")
                && f.Result.Result.Text == FinalText, "streaming target that stops accepting: it is not written again, the final transcript stays in the card, nothing is pasted");
        }
    }

    // The macOS head's "device failure" scenario with a Windows audio error: the recording ends with the
    // device's reason, the audio is kept and the card's Retry recognizes it again.
    static async Task DeviceFailureChecksAsync(App app, string root, Report report)
    {
        using var f = new Fixture(app, root, device => device);
        await f.Dictation.ToggleAsync();
        var mic = f.Microphones.Single();
        report.Check(await Until(() => mic.Emitted >= 3), "device failure: recording under way");
        mic.Stop();
        // AUDCLNT_E_DEVICE_INVALIDATED, as WASAPI reports an unplugged device.
        var failure = new COMException("The audio endpoint device has been unplugged.", unchecked((int)0x88890004));
        mic.Fail(failure);
        report.Check(await Until(() => f.Dictation.IsIdle && f.Result.IsVisible), "device failure ends the recording");
        report.Info["failure.reason"] = f.Result.Reason.Text;
        report.Check(f.Result.Reason.Text == L10n.Get("App.MicrophoneError") + failure.Message && f.Result.Retry.IsVisible,
            "device failure: the device's reason and retry offered");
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

    // The port composition (WindowsPlatform.Create) as declared values; nothing in it is invoked here.
    static void PortChecks(Report report)
    {
        var platform = WindowsPlatform.Create(null);
        byte[] icon = new byte[4];
        int read;
        using (var stream = platform.WindowIcon!()) read = stream.Read(icon);
        report.Check(platform.Kind == PlatformKind.Windows && platform.Permissions is null && platform.SystemIsDark is null && platform.LoadKeyForUser is null
            && ReferenceEquals(platform.Keys, KeyStore.Instance), "Windows ports: Credential Manager, no permission probe, no appearance cross-check");
        report.Check(read == 4 && icon.SequenceEqual(new byte[] { 0, 0, 1, 0 }) && !platform.TrayIcon.IsTemplate && platform.TrayIcon.ClickOpensMain,
            "Windows ports: verbic.ico for the window and the tray, not a template, a left click opens the main window");
        report.Check(platform.Floating.ScreenScaling && UiFonts.Families == WindowsPlatform.Fonts && WindowsPlatform.Fonts == "Segoe UI, Microsoft YaHei UI",
            "Windows ports: the capsule and card convert with the target display's scaling; the UI fonts are Segoe UI, Microsoft YaHei UI");
        var target = platform.CaptureStreamingTarget();
        report.Check(target.IsCompletedSuccessfully && target.Result is null, "Windows ports: before the shortcut listener exists there is no streaming target");

        // A null context would make Hotkeys create a WPF Dispatcher on the UI thread (负责人取舍第 7 条).
        bool refused = false;
        try { using var listener = new WindowsShortcutListener(null); }
        catch (ArgumentNullException) { refused = true; }
        report.Check(refused, "shortcut listener: a null synchronization context is refused before any hook is installed");
    }

    // WindowsInstance on a name of its own, so the running app (Local\Verbic.Desktop) is never involved,
    // and with a recording grant instead of AllowSetForegroundWindow (which would grant the user's real app).
    static async Task InstanceChecksAsync(Report report)
    {
        report.Check(WindowsInstance.Name == @"Local\Verbic.Desktop", @"single instance: the mutex keeps the WPF client's name Local\Verbic.Desktop");
        string name = @"Local\Verbic.SelfTest." + Guid.NewGuid().ToString("N");
        using (var first = WindowsInstance.TryAcquire(name))
        {
            using (var second = WindowsInstance.TryAcquire(name))
                report.Check(first is not null && second is null, "single instance: a second lock on the same name is refused");
            if (first is null) return;
            // Nothing listens yet, so the auto-reset event keeps a signal: it must not be set at the grant.
            using var probe = EventWaitHandle.OpenExisting(name + ".Show");
            bool signalledAtGrant = true;
            bool sent = WindowsInstance.RequestShow(name, () => signalledAtGrant = probe.WaitOne(0));
            report.Check(sent && !signalledAtGrant && probe.WaitOne(0),
                "single instance: a second launch grants the running app the foreground before it signals the show request");
            // The running app's side as App.Start wires it: AppPlatform.ShowRequests with its ShowMain.
            var platform = WindowsPlatform.Create(first);
            int shown = 0;
            bool onUiThread = false;
            using (platform.ShowRequests(SynchronizationContext.Current, () => { shown++; onUiThread = Dispatcher.UIThread.CheckAccess(); }))
            {
                bool requested = WindowsInstance.RequestShow(name, () => { });
                report.Check(requested && await Until(() => shown == 1) && onUiThread,
                    "single instance: the request runs the app's show callback (ShowMain) once, on the UI thread, through the head's ShowRequests port");
            }
            WindowsInstance.RequestShow(name, () => { });
            await Task.Delay(100);
            report.Check(shown == 1, "single instance: requests stop once the app stops listening");
        }
        using (var again = WindowsInstance.TryAcquire(name))
            report.Check(again is not null, "single instance: the lock is free again after release");
        bool granted = false;
        report.Check(!WindowsInstance.RequestShow(name + ".none", () => granted = true) && !granted,
            "single instance: without a running app nothing is granted and the request is dropped");
        report.Check(WindowsInstance.Peers(10, 1, [(10, 1), (20, 1), (30, 2)]).SequenceEqual([20]),
            "single instance: the foreground grant goes to the other processes of this executable in this session only");
    }

    // Windows, as the WPF client, never refuses the end of the session (AppExit without
    // refuseSessionEnd): a logoff during a recording or a busy backup is not cancelled; the recording is
    // cancelled as far as the session allows and the busy backup dialog closes. The request is raised on
    // a stand-in lifetime: the real one would shut the self-test's dispatcher down.
    static async Task SessionEndChecksAsync(App app, string root, Report report)
    {
        using (var f = new Fixture(app, root, device => device))
        {
            var lifetime = new SessionLifetime();
            using var exit = new AppExit(lifetime.Lifetime, f.State, f.Dictation, () => { }, () => { }, refuseSessionEnd: false);
            Guid id = f.State.History.Begin();
            f.State.History.SaveAudio(id, [1, 2, 3, 4]);
            f.State.History.Fail(id, "original partial", "original failure");
            var original = f.State.History.Find(id)!;
            f.PendingSessions.Enqueue(new SimulatedRecognition(FinalText)
                { ConnectGate = new(TaskCreationOptions.RunContinuationsAsynchronously) });
            await f.Dictation.RetryHistoryAsync(id);
            var request = lifetime.Request();
            report.Check(!request.Cancel && f.State.EndingSession && f.State.History.Find(id) == original
                && f.AudioExists(id) && f.State.History.CanRetry(original),
                "session end during retry: original failed entry and PCM restored before asynchronous cleanup");
            await f.Dictation.Controller.Completion;
            report.Check(await Until(() => f.Dictation.IsIdle) && !f.Result.IsVisible,
                "session end during retry: cleanup completes silently");
        }

        using (var f = new Fixture(app, root, device => device))
        {
            var lifetime = new SessionLifetime();
            int stops = 0, shutdowns = 0;
            using var exit = new AppExit(lifetime.Lifetime, f.State, f.Dictation, () => stops++, () => shutdowns++, refuseSessionEnd: false);
            await f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Microphones.Single().Emitted >= 2), "session end while recording: recording under way");
            Guid firstRecordingId = f.State.History.Entries.Single().Id;
            var request = lifetime.Request();
            report.Check(!request.Cancel && f.State.Exiting && f.State.EndingSession && stops == 1 && shutdowns == 0,
                "session end while recording: Windows logoff or shutdown is not refused");
            report.Check(await Until(() => f.Dictation.IsIdle) && f.State.History.Entries.Count == 0
                && !f.AudioExists(firstRecordingId) && f.Microphones.Single().Disposals == 1,
                "session end during first recording: history and PCM are deleted and the microphone released");
        }

        using (var f = new Fixture(app, root, device => device))
        {
            var lifetime = new SessionLifetime();
            using var exit = new AppExit(lifetime.Lifetime, f.State, f.Dictation, () => { }, () => { }, refuseSessionEnd: false);
            var backup = new BackupWindow(f.State);
            var panel = new TaskCompletionSource<Avalonia.Platform.Storage.IStorageFile?>();
            backup.PickDestination = _ => panel.Task;
            backup.Show();
            backup.EnterPasswords("sample-password", "sample-password");
            backup.Proceed_Click(null, new Avalonia.Interactivity.RoutedEventArgs());
            backup.Close();
            bool keptOpen = backup.IsVisible;
            f.State.BeginDataTransfer();
            var request = lifetime.Request();
            backup.Close();
            report.Check(keptOpen && !request.Cancel && f.State.EndingSession && !backup.IsVisible,
                "session end during a backup: not refused, and the busy backup dialog closes (it stays open otherwise)");
            f.State.EndDataTransfer();
            panel.TrySetResult(null);
        }
    }

    // The card's client size after it follows the pointer to a 1.5x display while created at 1.0
    // (FloatingWindow.Apply → TargetClient): that display's scaling, as the placement converts with.
    static void TargetClientChecks(Report report)
    {
        var primary = new FloatingDisplay(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1.0);
        var left = new FloatingDisplay(new PixelRect(-2880, 0, 2880, 1600), new PixelRect(-2880, 0, 2880, 1560), 1.5);
        string? key = null;
        var target = FloatingPlacement.Follow(ref key, new PixelPoint(-1000, 700), p => left.Bounds.Contains(p) ? left : primary.Bounds.Contains(p) ? primary : null, primary, force: true);
        var card = new Size(424, 202);
        var created = FloatingPlacement.ClientPixels(card, 1.0);
        var resized = target is { } d ? FloatingWindow.TargetClient(card, d, created) : null;
        report.Check(target == left && resized == new PixelSize(636, 303) && FloatingWindow.TargetClient(card, left, new PixelSize(636, 303)) is null,
            $"card size on another display: the client is resized to that display's scaling ({resized}), not the 1.0 it was created with");
    }

    // A lifetime that is never started (Avalonia's lifetime interfaces are not implementable): the
    // request reaches its ShutdownRequested handlers (AppExit) without the shutdown that follows, which
    // would close the self-test's windows and stop its dispatcher.
    sealed class SessionLifetime
    {
        public readonly ClassicDesktopStyleApplicationLifetime Lifetime = new() { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        // A logoff as Win32Platform raises it for WM_QUERYENDSESSION.
        public ShutdownRequestedEventArgs Request()
        {
            var e = new ShutdownRequestedEventArgs();
            var handlers = typeof(ClassicDesktopStyleApplicationLifetime).GetField("ShutdownRequested", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(Lifetime) as EventHandler<ShutdownRequestedEventArgs>
                ?? throw new MissingFieldException("ClassicDesktopStyleApplicationLifetime.ShutdownRequested (Avalonia changed; update the session end self-test)");
            handlers(Lifetime, e);
            return e;
        }
    }

    // A focused field that takes revisions (StreamingInput), or one that refuses them.
    sealed class SimulatedTarget(bool accepts) : IStreamingInput
    {
        public bool MayHaveWritten => Updates.Count > 0;
        public readonly List<string> Updates = [];
        public Task<bool> UpdateAsync(Transcript update, Func<bool> active, CancellationToken token)
        {
            Updates.Add(update.Text);
            return Task.FromResult(accepts);
        }
    }
}
