using System.IO;
using Avalonia.Threading;
using static Verbic.DictationDiagnostics;

namespace Verbic;

// Self-test checks of shared code that each platform head adds to its part of --dictation-selftest
// (MacDictationDiagnostics, WindowsDictationDiagnostics), so both heads run them against their own
// wiring. Isolated data only: nothing reads or writes the user's settings, credentials or folders.
internal static class PlatformDiagnostics
{
    internal static async Task MicrophoneOpeningChecks(App app, string root, Report report,
        Func<IAudioRecording, IAudioRecording> wrap, Func<Exception, string?, string> describe,
        IReadOnlyList<(Exception Error, string? Device, string Expected)> cases)
    {
        foreach (bool streaming in new[] { false, true })
        foreach (bool construction in new[] { false, true })
        foreach (var test in cases)
        {
            using var f = new Fixture(app, root, wrap, new Settings { StreamingOutput = streaming, MicrophoneId = test.Device }, startMessage: describe);
            if (construction) f.MicrophoneOpenError = test.Error;
            else f.NextMicrophone = () => new SimulatedMicrophone(0, test.Error);
            await f.Dictation.ToggleAsync();
            report.Check(await Until(() => f.Dictation.IsIdle && f.Result.IsVisible), "microphone opening: ends with visible feedback");
            report.Check(f.Result.IsToast && f.Result.ToastText.Text == test.Expected && !f.Result.Retry.IsVisible,
                $"microphone opening ({streaming}, constructor {construction}): localized toast for {test.Device ?? "default"}");
            report.Check(f.State.History.Entries.Count == 0 && !f.Overlay.IsVisible && !f.CancelEnabled && f.Insertions.Count == 0,
                "microphone opening: no history, retry audio, overlay, cancellation shortcut or insertion");
        }
    }

    // KeyImport with an in-memory store (the head's real store is never written by the self-test).
    public static void KeyImportChecks(string root, Report report, Func<Exception, bool> storeFailed)
    {
        report.Check(KeyImport.Parse(["# comment", "OTHER=1", "  DASHSCOPE_API_KEY= sk-import-test \r"]) == "sk-import-test",
            "key import: finds the DASHSCOPE_API_KEY line and trims spaces and CR");
        report.Check(KeyImport.Parse(["DASHSCOPE_API_KEY="]) is null && KeyImport.Parse(["OTHER=1"]) is null,
            "key import: an empty or missing key is rejected");
        var keys = new MemoryKeys { Key = "previous" };
        string file = Path.Combine(root, "import.env");
        int Run(params string[] args) => KeyImport.Run(args, keys, "test store", storeFailed, root);
        File.WriteAllText(file, "OTHER=1\nDASHSCOPE_API_KEY=sk-import-test\n");
        report.Check(Run(file) == 0 && keys.Key == "sk-import-test", "key import: the key is saved to the key store");
        File.WriteAllText(file, "OTHER=1\n");
        report.Check(Run(file) == 2 && keys.Key == "sk-import-test", "key import: a file without a key leaves the store unchanged");
        report.Check(Run(Path.Combine(root, "missing.env")) == 1 && Run() == 2,
            "key import: unreadable file and missing argument fail without saving");
        File.Delete(file);
    }

    // Decision 7: a failed startup leaves startup-error.log and explains itself in the result card
    // (not a message box); the app quits once the card is dismissed. With --tray it quits silently.
    public static async Task StartupFailureChecks(string root, Report report)
    {
        var launch = new TaskCompletionSource<bool>();
        var presentations = new List<bool>();
        var pending = App.DispatchLaunch(launch.Task, false, presentations.Add, null, () => { });
        report.Check(presentations.Count == 0, "login launch: no initialization or failure presentation before the Apple Event");
        launch.SetResult(true); await pending;
        report.Check(presentations.SequenceEqual([true]), "login launch: primary initialization receives quiet intent");
        int shows = 0, duplicateExits = 0;
        foreach (var intent in new[] { (Login: true, Tray: false), (Login: false, Tray: true), (Login: false, Tray: false) })
            await App.DispatchLaunch(Task.FromResult(intent.Login), intent.Tray,
                _ => throw new InvalidOperationException("A duplicate must not initialize the app"), () => shows++, () => duplicateExits++);
        report.Check(shows == 1 && duplicateExits == 3, "login launch: only a manual second instance raises the existing window");
        await App.DispatchLaunch(Task.FromResult(false), false, presentations.Add, null, () => { });
        report.Check(presentations.SequenceEqual([true, false]), "login launch: manual launch still initializes with presentation enabled");
        string folder = Path.Combine(root, "startup-" + Guid.NewGuid().ToString("N"));
        var error = new IOException("simulated settings failure");
        var exits = new List<int>();
        App.LogStartupFailure(error, folder);
        await LocalDiagnostics.For(folder).FlushAsync();
        string log = Path.Combine(folder, "diagnostics", "events-0.jsonl");
        report.Check(File.Exists(log) && !File.ReadAllText(log).Contains("simulated settings failure", StringComparison.Ordinal)
            && File.ReadAllText(log).Contains("Io", StringComparison.Ordinal),
            "startup failure: a safe error category is written without exception text");
        var card = App.ShowStartupFailure(error, trayOnly: false,
            () => new ResultWindow(PreviewDiagnostics.NoPlatformWindows, _ => Task.CompletedTask) { Offscreen = true }, exits.Add);
        try
        {
            report.Check(card is { IsVisible: true, IsToast: false } && !card.TitleGroup.IsVisible
                && card.Reason.Text == L10n.Get("App.StartupFailed") + Environment.NewLine + error.Message && !card.Retry.IsVisible && exits.Count == 0,
                "startup failure: the result card explains the failure and the app waits for it");
            card?.Dismiss();
            report.Check(exits.SequenceEqual([1]), "startup failure: dismissing the card quits with exit code 1");
        }
        finally { card?.Close(); }
        var quiet = App.ShowStartupFailure(error, trayOnly: true, () => throw new InvalidOperationException("no card with --tray"), exits.Add);
        await Until(() => exits.Count == 2);
        report.Check(quiet is null && exits.SequenceEqual([1, 1]), "startup failure with --tray: no card, the app quits with exit code 1");
        Dispatcher.UIThread.RunJobs();
        Directory.Delete(folder, true);
    }
}
