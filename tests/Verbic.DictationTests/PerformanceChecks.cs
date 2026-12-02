using System.IO;
using System.IO.Compression;
using System.Text.Json;
using Verbic;

internal static partial class Program
{
    static async Task PerformanceChecks()
    {
        using (var f = new Fixture())
        {
            WireDiagnostics(f); f.Host.Polish = false;
            await f.Controller.ToggleAsync();
            var running = await LocalDiagnostics.PerformanceAsync(f.Root);
            Check(running.Entries.Single().Outcome == PerformanceOutcome.Active, "confirmed live attempt is active before completion");
            f.Host.Microphones.Single().Emit(new byte[32000]);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            var completed = await LocalDiagnostics.PerformanceAsync(f.Root);
            var attempt = completed.Entries.Single();
            Check(attempt.Outcome == PerformanceOutcome.Completed && attempt.AudioSeconds == 1 && attempt.FinishWait is >= 0,
                "controller stores one merged attempt with actual audio duration and post-stop wait");
            Check(attempt.Record.Configuration.Strategy == RecognitionStrategy.Batch && !attempt.Record.Configuration.Polish,
                "attempt preserves its effective configuration");
            var disk = new PerformanceStore(f.Root).Read();
            Check(disk.Entries.Single().Id == attempt.Id, "statistics survive a reader restart");
            await LocalDiagnostics.PerformanceAsync(f.Root, clear: true);
            Check((await LocalDiagnostics.PerformanceAsync(f.Root)).Entries.Count == 0 && f.History.Entries.Count == 1,
                "clear removes statistics without deleting dictation history or resurrecting queued summaries");
            await f.Controller.ToggleAsync(); await f.Controller.CancelAsync();
            Check((await LocalDiagnostics.PerformanceAsync(f.Root)).Entries.Single().Outcome == PerformanceOutcome.Cancelled,
                "collection resumes after clear and cancellation stays distinct from failure");
        }
        using (var f = new Fixture())
        {
            WireDiagnostics(f); f.Host.Key = null;
            await f.Controller.ToggleAsync();
            Check((await LocalDiagnostics.PerformanceAsync(f.Root)).Entries.Single().Outcome == PerformanceOutcome.Failed,
                "missing credential yields a terminal failed attempt, not permanent active state");
        }
        using (var f = new Fixture())
        {
            WireDiagnostics(f);
            await f.Controller.ActivateAsync(Press()); await f.Controller.CancelAsync();
            Check((await LocalDiagnostics.PerformanceAsync(f.Root)).Entries.Count == 0, "unconfirmed shortcut candidates are excluded from performance totals");
        }
        using (var f = new Fixture())
        {
            WireDiagnostics(f); f.Host.StreamingOutput = true;
            await f.Controller.ToggleAsync(); f.Host.Sessions.Single().Update("first");
            f.Host.Microphones.Single().Emit(new byte[64000]);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            var attempt = (await LocalDiagnostics.PerformanceAsync(f.Root)).Entries.Single();
            Check(attempt.Record.Configuration.Strategy == RecognitionStrategy.Continuous && attempt.FirstResultWait is >= 0
                && attempt.RecognitionWait is >= 0 && attempt.AudioSeconds == 2, "instant mode records first result and post-stop recognition separately from audio duration");
        }
        var now = DateTimeOffset.UtcNow;
        var config = new AttemptConfiguration(false, true, false, Guid.NewGuid(), RecognitionStrategy.Batch);
        PerformanceEntry Sample(int n, AttemptOutcome outcome = AttemptOutcome.Success, bool retry = false, int seconds = 20)
        {
            var trace = new DictationTrace(false, retry); trace.Begin(config);
            var summary = trace.Complete(outcome, outcome == AttemptOutcome.Failure ? FailureKind.Timeout : FailureKind.None, false, true) with
            {
                StartedAt = now.AddMinutes(-n), CapturedBytes = seconds * 32000,
                Stages = new Dictionary<AttemptStage, long> { [AttemptStage.StopRequested] = 20000, [AttemptStage.DeliveryFinished] = 20000 + n * 100 },
                Correction = CorrectionOutcome.Timeout, DeliveryReason = nameof(InputReason.ClipboardBusy)
            };
            return new(new(1, Guid.NewGuid(), summary.Id, summary.StartedAt, summary.Build, config, retry, summary));
        }
        var dispatched = Sample(1);
        dispatched = dispatched with { Record = dispatched.Record with { Summary = dispatched.Summary! with
        {
            Stages = new Dictionary<AttemptStage, long> { [AttemptStage.StopRequested] = 100, [AttemptStage.DeliveryStarted] = 200,
                [AttemptStage.PasteDispatched] = 300, [AttemptStage.DeliveryFinished] = 10300 }
        } } };
        Check(dispatched.FinishWait == 200 && dispatched.DeliveryWait == 100 && dispatched.Outcome == PerformanceOutcome.Completed,
            "user waiting ends at paste dispatch, excluding ten-second retention or later transfer/restore");
        var samples = Enumerable.Range(1, 20).Select(n => Sample(n)).ToArray();
        var metrics = PerformanceStatistics.Metrics(samples);
        Check(metrics.Median == 1050 && metrics.P95 == 1900 && metrics.CorrectionFallbacks == 20 && metrics.InputErrors == 20,
            "median/P95 include completed text with correction fallback and input errors");
        Check(PerformanceStatistics.Metrics(samples.Take(19).ToArray()).P95 is null, "small samples do not claim a stable P95");
        var mixed = samples.Concat([Sample(30, AttemptOutcome.Failure), Sample(31, AttemptOutcome.Cancelled)]).ToArray();
        var mixedMetrics = PerformanceStatistics.Metrics(mixed);
        Check(mixedMetrics.Completed == 20 && mixedMetrics.Failed == 1 && mixedMetrics.Cancelled == 1 && mixedMetrics.CompletionRate == 2000d / 21
            && mixedMetrics.WaitSamples == 20 && mixedMetrics.Timeouts == 1, "completion denominator excludes cancellation and counts each main outcome once");
        Check(Sample(1, seconds: 9).DurationGroup == AudioDurationGroup.Short && Sample(1, seconds: 10).DurationGroup == AudioDurationGroup.Medium
            && Sample(1, seconds: 30).DurationGroup == AudioDurationGroup.Long && Sample(1, seconds: 0).DurationGroup == AudioDurationGroup.Unknown,
            "audio buckets distinguish exact boundaries and unknown duration");
        using (var f = new Fixture())
        {
            var legacy = Sample(1).Record;
            var legacyConfig = legacy.Configuration with { Model = "local-qwen3-asr-1.7b-bf16" };
            legacy = legacy with { Configuration = legacyConfig, Summary = legacy.Summary! with { Configuration = legacyConfig, Model = legacyConfig.Model } };
            string folder = Path.Combine(f.Root, "performance"); Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "attempts-0.jsonl");
            string json = JsonSerializer.Serialize(legacy, LocalDiagnostics.Json) + "\n";
            File.WriteAllText(path, json);
            var snapshot = new PerformanceStore(f.Root, clock: () => now).Read();
            Check(snapshot.Rejected == 0 && snapshot.Entries.Single().Record.Configuration.Model == "local-qwen3-asr-1.7b-bf16"
                && File.ReadAllText(path) == json && PerformanceStatistics.Metrics(snapshot.Entries).Completed == 1,
                "legacy local-model records load and aggregate without rewriting historical JSONL");
        }
        var filtered = PerformanceStatistics.Filter(new([Sample(1), Sample(2, retry: true)]), now, 7, false);
        Check(filtered.Length == 1 && !filtered[0].Record.Retry, "manual retries remain outside ordinary performance aggregates");
        Check(config != config with { Strategy = RecognitionStrategy.Sentences } && config != config with { CredentialRevision = Guid.NewGuid() }
            && config != config with { CorrectionModel = "other-model" }, "recognition strategy, credential revision and correction model split comparison groups");
        using (var f = new Fixture())
        {
            var store = new PerformanceStore(f.Root, clock: () => now);
            var id = Guid.NewGuid(); var session = Guid.NewGuid();
            store.Append(new(1, session, 1, now, "test-build", new(DiagnosticArea.Runtime, DiagnosticCode.Started)
            { Operation = id, Configuration = config, SourceAt = now }, 0, 0));
            Check(store.Read(new HashSet<Guid> { id }).Entries.Single().Outcome == PerformanceOutcome.Active
                && store.Read().Entries.Single().Outcome == PerformanceOutcome.Incomplete,
                "missing terminal record is incomplete as soon as operation is no longer active, including same-process loss");
            string log = Path.Combine(f.Root, "performance", "attempts-0.jsonl");
            File.AppendAllText(log, "{\"unfinished\":\n{\"private\":\"" + PrivateCanary + "\"}\n");
            var damaged = store.Read();
            Check(damaged.Rejected == 2 && damaged.Entries.Count == 1, "partial and foreign records report gaps without fabricating statistics");
            var old = new PerformanceRecord(1, session, Guid.NewGuid(), now.AddDays(-91), "test-build", config, false, null);
            File.AppendAllText(log, JsonSerializer.Serialize(old, LocalDiagnostics.Json) + "\n");
            new PerformanceStore(f.Root, clock: () => now).Prune();
            Check(!File.ReadAllText(log).Contains(old.Id.ToString()), "ninety-day retention removes old rows even inside a recent file");
            string zipPath = Path.Combine(f.Root, "performance.zip");
            await LocalDiagnostics.ExportAsync(f.Root, zipPath);
            using var zip = ZipFile.OpenRead(zipPath);
            using var reader = new StreamReader(zip.GetEntry("performance.jsonl")!.Open());
            string text = await reader.ReadToEndAsync();
            Check(!text.Contains(PrivateCanary) && text.Contains(id.ToString()), "statistics export reserializes the whitelist and links the operation ID");
        }
        using (var f = new Fixture())
        {
            var store = new PerformanceStore(f.Root, fileBytes: 600, fileCount: 2, clock: () => now);
            for (int i = 0; i < 12; i++) store.Append(new(1, Guid.NewGuid(), i, now, "test-build", new(DiagnosticArea.Runtime, DiagnosticCode.Started)
            { Operation = Guid.NewGuid(), Configuration = config, SourceAt = now }, 0, 0));
            Check(store.Read().CapacityLimited && Directory.GetFiles(Path.Combine(f.Root, "performance"), "*.jsonl").Length <= 2,
                "storage capacity is bounded and explicitly reported");
        }
        using (var f = new Fixture())
        {
            File.WriteAllText(Path.Combine(f.Root, "performance"), "blocks directory creation");
            WireDiagnostics(f); await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Host.Insertions.Count == 1 && (await LocalDiagnostics.PerformanceAsync(f.Root)).WriteFailures > 0,
                "performance write failure cannot interrupt text delivery and remains visible in coverage");
        }
        using (var f = new Fixture())
        {
            Guid? initial = CredentialRevision.Read(f.Root); string key = "old";
            CredentialRevision.Save(f.Root, () => { Check(CredentialRevision.Read(f.Root) is null, "credential generation is invalid during replacement"); key = "new"; });
            Check(key == "new" && CredentialRevision.Read(f.Root) is { } revision && revision != initial,
                "existing installations get a local generation and successful replacement rotates it");
            try { CredentialRevision.Save(f.Root, () => throw new IOException("key save failure")); } catch (IOException) { }
            Check(CredentialRevision.Read(f.Root) is null, "failed key replacement never reuses the previous comparable generation");
        }
        using (var f = new Fixture())
        {
            string marker = Path.Combine(f.Root, "credential-revision.txt");
            string key = "old";
            CredentialRevision.Save(f.Root, () => { key = "new"; File.Delete(marker); Directory.CreateDirectory(marker); });
            Check(key == "new" && CredentialRevision.Read(f.Root) is null,
                "key save stays successful when revision stamping fails, without reusing an old generation");
            await LocalDiagnostics.FlushAsync(f.Root);
        }
        using (var f = new Fixture())
        {
            f.Host.CredentialRevision = Guid.NewGuid();
            f.Host.OnKeyRead = () => f.Host.CredentialRevision = Guid.NewGuid();
            WireDiagnostics(f); await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check((await LocalDiagnostics.PerformanceAsync(f.Root)).Entries.Single().Record.Configuration.CredentialRevision is null,
                "a credential revision changed during key loading cannot be assigned to the old comparison group");
        }
        var expired = new DiagnosticWriter.PerformanceQuery(true); expired.Expire();
        Check(!expired.Start() && expired.Completion.Task.IsFaulted, "expired queued clear cannot start later");
        var started = new DiagnosticWriter.PerformanceQuery(true); Check(started.Start(), "clear can start before its queue deadline"); started.Expire();
        Check(!started.Completion.Task.IsCompleted, "executing clear waits for its definite result rather than reporting a late timeout");
    }
}
