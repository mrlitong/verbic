using System.IO;
using System.Text.Json;
using Verbic;

internal static partial class Program
{
    static async Task GovernanceChecks()
    {
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            f.Host.Stream = new FakeStream { RequiresSentenceRecognition = true };
            var inner = f.Host.QueueSession();
            var failure = Gate<string>(); inner.RunOverride = (_, _) => failure.Task;
            await f.Controller.ToggleAsync();
            var mic = f.Host.Microphones.Single(); mic.Emit([1, 2]);
            failure.SetException(new IOException("provider disconnected " + f.Host.Key));
            await f.Controller.Completion.WaitAsync(TimeSpan.FromSeconds(2));
            Check(f.Controller.IsIdle && mic.Stops == 1 && mic.Disposals == 1 && inner.Disposals == 1,
                "inner sentence failure stops the microphone and releases resources without more audio");
            var entry = f.History.Entries.Single();
            Check(f.History.CanRetry(entry) && f.Host.Results.Single().Retry
                && f.Host.Results.Single().Message.Contains("provider disconnected"), "inner failure preserves retry audio and original reason");
            Check(f.Host.Summaries.Single().Outcome == AttemptOutcome.Failure
                && f.Host.Summaries.Single().Failure == FailureKind.Transport, "failed attempt has one diagnostic with a bounded failure category");
            await f.Controller.RetryLastAsync(); await f.Controller.Completion;
            Check(f.Host.Microphones.Count == 1 && f.Host.Summaries.Last().Retry, "sentence failure retries the original audio without reopening microphone");
            await f.Controller.ToggleAsync(); await f.Controller.CancelAsync(); await f.Controller.Completion;
            Check(f.Host.Microphones.Count == 2 && f.Host.Summaries.Last().Outcome == AttemptOutcome.Cancelled,
                "a new recording starts after sentence failure and cancellation is diagnosed once");
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            var result = Gate<string>(); f.Host.QueueSession().RunOverride = (_, _) => result.Task;
            await f.Controller.ToggleAsync();
            var mic = f.Host.Microphones.Single(); mic.Emit([1, 2]); mic.StopGate = Gate<byte[]>();
            result.SetException(new IOException("simulated failure"));
            await Until(() => f.Controller.Phase == DictationPhase.Cancelling);
            await Task.Delay(25); // Controlled slow microphone shutdown, not a network latency assertion.
            mic.StopGate.SetResult([1, 2]); await f.Controller.Completion;
            var summary = f.Host.Summaries.Single();
            Check(summary.Stages[AttemptStage.AudioStopped] - summary.Stages[AttemptStage.Failed] >= 20
                && summary.Stages[AttemptStage.ResourcesReleased] >= summary.Stages[AttemptStage.HistoryHandled]
                && summary.HistoryWaitMs > 0, "failure timestamp is distinct from slow shutdown, history I/O and resource cleanup");
        }
        // The locked variant relies on Windows sharing modes blocking the index replace; POSIX has no equivalent lock.
        if (!OperatingSystem.IsWindows())
            Console.WriteLine("SKIP locked history during recording (4 checks): requires Windows file sharing locks");
        foreach (bool corrupted in OperatingSystem.IsWindows() ? new[] { false, true } : new[] { true })
        using (var f = new Fixture())
        {
            string index = Path.Combine(f.Root, "history.json");
            if (corrupted) { File.WriteAllText(index, "{broken"); f.History.LoadForRecording(); }
            using var locked = corrupted ? null : new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.Read);
            await f.Controller.ToggleAsync();
            var mic = f.Host.Microphones.Single(); mic.Emit([1, 2]); mic.Fail("microphone failure");
            await Until(() => f.Controller.IsIdle);
            Check(f.Host.Results.Last().Retry && f.History.Entries.Count == 0,
                "unavailable or locked history permits recording and memory-only failure retry");
            await f.Controller.RetryLastAsync(); await f.Controller.Completion;
            Check(f.Host.Insertions.Count == 0 && f.Host.Results.Last().Text == "recognized" && f.Host.Microphones.Count == 1,
                "memory-only retry is independent of history pruning and writes");
            await f.Controller.ToggleAsync(); await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Host.Insertions.Count == 1 && f.Host.Summaries.Last().HistoryWarning,
                "history failure still delivers a successful new transcription and records its persistence warning");
            if (corrupted) Check(File.ReadAllText(index) == "{broken", "recording never overwrites corrupt history");
            Check(!Directory.EnumerateFiles(f.Root, "*.pcm").Any(), "degraded recording never persists audio");
        }
        using (var f = new Fixture())
        {
            await f.Controller.ToggleAsync(); await f.Controller.StopAsync(); await f.Controller.Completion;
            var summary = f.Host.Summaries.Single();
            Check(summary.Outcome == AttemptOutcome.Success && summary.Stages.ContainsKey(AttemptStage.Recognized)
                && summary.Stages[AttemptStage.DeliveryFinished] >= summary.Stages[AttemptStage.Stopped], "successful summary identifies measured client stages");
            string folder = Path.Combine(f.Root, "diagnostics");
            await LocalDiagnostics.WriteAsync(folder, summary);
            string log = File.ReadAllText(Path.Combine(folder, "diagnostics", "events-0.jsonl"));
            Check(!log.Contains("recognized") && !log.Contains(f.Host.Key!), "diagnostic whitelist excludes transcript and configured key");
            using var parsed = JsonDocument.Parse(log);
            Check(parsed.RootElement.GetProperty("Event").GetProperty("Summary").GetProperty("Id").GetGuid() == summary.Id, "written summary retains attempt identity");
            await LocalDiagnostics.WriteAsync(Path.Combine(f.Root, "history.json"), summary);
            Check(f.Controller.IsIdle, "diagnostic I/O failure does not affect completed dictation");
        }
    }
}
