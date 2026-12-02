using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using Verbic;

internal static partial class Program
{
    const string PrivateCanary = "PRIVATE_TRANSCRIPT_KEY_PATH_CANARY_7921";
    static void WireDiagnostics(Fixture f)
    {
        LocalDiagnostics.For(f.Root).StartSession();
        f.Host.DiagnosticSink = e => LocalDiagnostics.Record(f.Root, e);
        f.Host.SummarySink = summary => _ = LocalDiagnostics.WriteAsync(f.Root, summary);
    }
    static async Task<(DiagnosticEvent[] Events, JsonElement Manifest, string Text)> ExportFixture(string folder, DiagnosticWriter? writer = null)
    {
        string path = Path.Combine(folder, "feedback.zip");
        if (writer is null) await LocalDiagnostics.ExportAsync(folder, path);
        else await DiagnosticWriter.ExportAsync(folder, path, writer, null);
        using var zip = ZipFile.OpenRead(path);
        Check(zip.Entries.Select(e => e.FullName).Order().SequenceEqual(new[] { "events.jsonl", "manifest.json", "performance.jsonl" }), "diagnostics export has only the three allowed entries");
        using var log = new StreamReader(zip.GetEntry("events.jsonl")!.Open());
        string text = await log.ReadToEndAsync();
        using var manifestStream = zip.GetEntry("manifest.json")!.Open();
        using var manifest = await JsonDocument.ParseAsync(manifestStream);
        var events = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<DiagnosticEnvelope>(line, LocalDiagnostics.Json)!.Event).ToArray();
        Check(!text.Contains(PrivateCanary) && !manifest.RootElement.GetRawText().Contains(PrivateCanary), "export excludes private text, keys, paths and raw error bodies");
        return (events, manifest.RootElement.Clone(), text);
    }
    static async Task DiagnosticChecks()
    {
        foreach (int status in new[] { 401, 429, 503 })
        using (var f = new Fixture())
        using (var client = new HttpClient(new HttpFixture((_, _) =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new UnreadableErrorBody() };
            response.Headers.Add("x-request-id", "01234567-89ab-cdef-0123-456789abcdef");
            return Task.FromResult(response);
        })))
        {
            WireDiagnostics(f); f.Host.Polish = false;
            f.Host.BatchOverride = (audio, trace, token) => new BatchRecognition(PrivateCanary, new Dictionary<string, int>(), [], client).TranscribeAsync(audio, trace, token);
            File.WriteAllText(Path.Combine(f.Root, "startup-error.log"), PrivateCanary);
            File.WriteAllText(Path.Combine(f.Root, "hotkeys.log"), PrivateCanary);
            File.WriteAllText(Path.Combine(f.Root, "dictation.jsonl"), PrivateCanary);
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]); await f.Controller.StopAsync(); await f.Controller.Completion;
            var result = await ExportFixture(f.Root);
            Check(result.Events.Any(e => e.HttpStatus == status && e.RequestId == "01234567-89ab-cdef-0123-456789abcdef")
                && result.Events.Any(e => e.Summary?.Outcome == AttemptOutcome.Failure) && f.Host.Insertions.Count == 0,
                $"HTTP {status} survives the real batch/controller/export path without reading an error body");
        }
        using (var f = new Fixture())
        using (var client = new HttpClient(new HttpFixture(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return JsonResponse("{}"); })) { Timeout = TimeSpan.FromMilliseconds(20) })
        {
            WireDiagnostics(f);
            f.Host.BatchOverride = (audio, trace, token) => new BatchRecognition(PrivateCanary, new Dictionary<string, int>(), [], client).TranscribeAsync(audio, trace, token);
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]); await f.Controller.StopAsync(); await f.Controller.Completion;
            var result = await ExportFixture(f.Root);
            Check(result.Events.Any(e => e.Error == DiagnosticError.Timeout) && result.Events.Any(e => e.Summary?.Failure == FailureKind.Timeout), "actual HTTP timeout reaches the feedback package as timeout");
        }
        using (var f = new Fixture())
        {
            WireDiagnostics(f); f.Host.OpenError = new UnauthorizedAccessException(PrivateCanary);
            await f.Controller.ToggleAsync();
            var result = await ExportFixture(f.Root);
            Check(result.Events.Any(e => e.Area == DiagnosticArea.Microphone && e.Error == DiagnosticError.AccessDenied)
                && f.Host.Microphones.Single().Disposals == 1, "microphone permission/start failure is classified and capture is released before export");
        }
        foreach (bool confirmed in new[] { false, true })
        using (var f = new Fixture())
        {
            WireDiagnostics(f);
            if (confirmed) await f.Controller.ToggleAsync(); else await f.Controller.ActivateAsync(Press());
            await f.Controller.CancelAsync();
            var result = await ExportFixture(f.Root);
            Check(result.Events.Any(e => e.Code == DiagnosticCode.Cancelled) && result.Events.Any(e => e.Stage == AttemptStage.ResourcesReleased)
                && f.Host.Microphones.Single().Disposals == 1 && f.History.Entries.Count == 0,
                $"{confirmed}: candidate/confirmed cancellation leaves lifecycle evidence and releases resources");
            if (!confirmed) Check(!result.Events.Any(e => e.Code == DiagnosticCode.Summary), "preconfirmation cancellation exports lifecycle only");
        }
        foreach (string scenario in new[] { "held", "no-target", "own", "closed", "restricted", "clipboard-changed", "target-changed", "snapshot", "snapshot-changed", "partial-snapshot", "busy", "write-failed", "write-cleared", "target-changed-after-write", "paste-rejected", "unknown", "unnamed", "editable", "uia-timeout", "uia-failed", "restore-failed", "new-copy", "throw" })
        using (var f = new Fixture())
        {
            WireDiagnostics(f); f.Host.Polish = false;
            var port = new DeliveryPort(scenario);
            f.Host.InputOverride = (text, active) => InsertTestAsync(port, text, active);
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]); await f.Controller.StopAsync(); await f.Controller.Completion;
            var result = await ExportFixture(f.Root);
            var delivery = result.Events.Single(e => e.Area == DiagnosticArea.Delivery && e.Code == DiagnosticCode.Completed);
            var expected = scenario switch
            {
                "held" => InputReason.ShortcutHeld, "no-target" => InputReason.NoTarget, "own" => InputReason.OwnApplication,
                "closed" => InputReason.TargetClosed, "restricted" => InputReason.RestrictedTarget,
                "snapshot-changed" => InputReason.ClipboardChanged,
                "target-changed" or "target-changed-after-write" => InputReason.TargetChanged,
                "busy" or "write-failed" or "write-cleared" => InputReason.ClipboardBusy,
                "paste-rejected" => InputReason.PasteRejected, "throw" => InputReason.InputException, _ => InputReason.PasteDispatched,
            };
            Check(delivery.Input == expected && result.Events.Any(e => e.Summary?.Outcome == AttemptOutcome.Success), scenario + ": real insertion flow/controller/export retains exact reason alongside transcription success");
            if (scenario == "uia-timeout") Check(delivery.Accessibility == AccessibilityStatus.Timeout, "UIA/AX timeout is distinct from unknown editor");
            if (scenario == "uia-failed") Check(delivery.Accessibility == AccessibilityStatus.Failed && delivery.AccessibilityNativeStatus == -25211, "AX/UIA failure retains its native status");
            bool dispatched = expected == InputReason.PasteDispatched;
            Check(delivery.PasteDispatched == dispatched && delivery.ResultPanel == !dispatched
                && f.Host.Results.Count == (dispatched ? 0 : 1), scenario + ": dispatched paste stays quiet; blocked delivery retains the copy card");
            Check(port.Pastes == (dispatched || scenario == "paste-rejected" ? 1 : 0), scenario + ": paste is attempted at most once and never after a blocking check");
            if (dispatched)
            {
                Check(f.Controller.CanShowLastResult, scenario + ": quiet delivery keeps the last result available");
                f.Controller.ShowLastResult();
                Check(f.Host.Results.Single().Text == "recognized", scenario + ": the tray action can recover the full transcript for copying");
            }
            if (scenario == "editable") Check(delivery.PasteDispatched == true && delivery.ResultPanel == false && delivery.KeyboardFocus == true && delivery.ControlType == 50004, "editable target records focus and control type without target content");
            if (scenario == "restore-failed") Check(delivery.ClipboardRestore == ClipboardRestoreStatus.Failed, "clipboard restore failure remains visible after paste");
            if (scenario == "partial-snapshot") Check(delivery.ClipboardRestore == ClipboardRestoreStatus.Partial && port.Restores == 1, "readable formats are restored and partial preservation is explicit");
            if (scenario == "snapshot") Check(delivery.ClipboardRestore == ClipboardRestoreStatus.Unavailable && port.Pastes == 1, "unavailable backup does not block the single paste");
            if (scenario == "clipboard-changed") Check(port.Restores == 1, "recording-time clipboard changes do not block delivery");
            if (scenario == "new-copy") Check(delivery.ClipboardRestore == ClipboardRestoreStatus.Changed && port.Restores == 0, "new user clipboard is preserved and described");
            Check(port.Snapshots == port.Disposals, scenario + ": every acquired clipboard snapshot is disposed");
        }
        using (var f = new Fixture())
        using (var client = new HttpClient(new HttpFixture((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new UnreadableErrorBody() }))))
        {
            WireDiagnostics(f);
            f.Host.CorrectOverride = (text, vocabulary, token) => new TranscriptCorrection(PrivateCanary, client).CorrectAsync(text, vocabulary, token);
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]); await f.Controller.StopAsync(); await f.Controller.Completion;
            var result = await ExportFixture(f.Root);
            Check(result.Events.Any(e => e.Area == DiagnosticArea.Correction && e.HttpStatus == 429)
                && result.Events.Any(e => e.Summary?.Correction == CorrectionOutcome.HttpFailure && e.Summary.CorrectionModel == TranscriptCorrection.Model), "text-model HTTP failure retains status and the actual model while original transcript is delivered");
        }
        foreach (string body in new[] { "{", "[]", "{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"content\":\"" + PrivateCanary + "\"}}]}" })
        using (var f = new Fixture())
        using (var client = new HttpClient(new HttpFixture((_, _) => Task.FromResult(JsonResponse(body)))))
        {
            WireDiagnostics(f);
            f.Host.CorrectOverride = (text, vocabulary, token) => new TranscriptCorrection(PrivateCanary, client).CorrectAsync(text, vocabulary, token);
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]); await f.Controller.StopAsync(); await f.Controller.Completion;
            var result = await ExportFixture(f.Root);
            Check(result.Events.Any(e => e.Area == DiagnosticArea.Correction && e.Code == DiagnosticCode.Failed && e.Error == DiagnosticError.InvalidData && e.HttpStatus == 200)
                && result.Events.Any(e => e.Summary?.Correction == CorrectionOutcome.InvalidResponse), "invalid text-model JSON/structure/finish reason exports a failed response rather than a successful completion");
        }
        using (var f = new Fixture())
        {
            WireDiagnostics(f); await f.Controller.ToggleAsync();
            f.Host.Microphones.Single().StopGate = Gate<byte[]>();
            f.Host.Microphones.Single().StopGate!.SetException(new IOException(PrivateCanary));
            await f.Controller.StopAsync();
            var result = await ExportFixture(f.Root);
            Check(result.Events.Any(e => e.Area == DiagnosticArea.Microphone && e.Error == DiagnosticError.Io)
                && !result.Events.Any(e => e.Area == DiagnosticArea.Recognition && e.Code == DiagnosticCode.Failed), "stop-microphone failure is attributed to the microphone before exported cleanup evidence");
        }
        using (var f = new Fixture())
        {
            WireDiagnostics(f);
            var trace = new DictationTrace(true, false) { Sink = f.Host.DiagnosticSink };
            using var body = JsonDocument.Parse("{\"header\":{\"event\":\"task-failed\",\"task_id\":\"01234567-89ab-cdef-0123-456789abcdef\",\"error_code\":\"InvalidApiKey\",\"error_message\":\"" + PrivateCanary + "\"}}");
            try { DashScopeSession.Event(body, trace); } catch (RecognitionAuthorizationException) { }
            var result = await ExportFixture(f.Root);
            Check(result.Events.Any(e => e.Provider == ProviderCode.InvalidApiKey && e.RequestId == "01234567-89ab-cdef-0123-456789abcdef"),
                "real websocket task-failed parsing exports a mapped provider code and validated request id without its message");
        }
        await DiagnosticStorageChecks();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static WeakReference CreateUnobservedFault()
    {
        var task = Task.Run(() => throw new InvalidOperationException(PrivateCanary));
        while (!task.IsCompleted) Thread.Yield();
        return new WeakReference(task);
    }
    sealed class UnreadableErrorBody : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => throw new IOException(PrivateCanary);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
    sealed class DeliveryPort(string scenario) : IInputDeliveryPort
    {
        long sequence = scenario == "clipboard-changed" ? 99 : 7;
        int targetChecks;
        internal int Snapshots, Disposals, Restores, Pastes;
        public bool ShortcutHeld() => scenario == "held";
        public InputTarget? Target() => scenario == "no-target" ? null : new(42, scenario == "unnamed" ? null : "test.editor", scenario == "own", scenario == "closed");
        public Task<InputFocus> InspectAsync(InputTarget target) => scenario == "uia-timeout" ? Task.FromException<InputFocus>(new TimeoutException())
            : Task.FromResult(new InputFocus(scenario == "editable", scenario == "restricted", scenario switch
            { "restricted" => AccessibilityStatus.Restricted, "editable" => AccessibilityStatus.Editable, "uia-failed" => AccessibilityStatus.Failed, _ => AccessibilityStatus.Unknown },
                scenario == "uia-failed" ? -25211 : 0, 50004, KeyboardFocus: scenario == "editable"));
        public bool SameTarget(InputTarget target) { targetChecks++; return scenario != "target-changed" && !(scenario == "target-changed-after-write" && targetChecks > 1); }
        public long ClipboardSequence => sequence;
        public IInputClipboardSnapshot? Snapshot()
        {
            if (scenario == "snapshot") return null;
            if (scenario == "throw") throw new InvalidOperationException(PrivateCanary);
            if (scenario == "snapshot-changed") sequence = 99;
            Snapshots++; return new SnapshotState(this);
        }
        sealed class SnapshotState(DeliveryPort port) : IInputClipboardSnapshot
        {
            public bool Complete => port.scenario != "partial-snapshot";
            public bool Restore() { port.Restores++; return port.scenario != "restore-failed"; }
            public void Dispose() => port.Disposals++;
        }
        readonly string scenario = scenario;
        public ClipboardWrite Write(string text)
        {
            if (scenario == "busy") throw new ExternalException(PrivateCanary);
            if (scenario == "write-failed") return new(false, -1);
            sequence = 8; return new(scenario != "write-cleared", sequence);
        }
        public InputDispatch Paste() { Pastes++; if (scenario == "new-copy") sequence = 9; return scenario != "paste-rejected" ? InputDispatch.Sent : InputDispatch.Rejected; }
        public Task Delay(int milliseconds) => Task.CompletedTask;
    }
    static async Task DiagnosticStorageChecks()
    {
        string root = Path.Combine(Path.GetTempPath(), "Verbic-diagnostic-storage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var writer = new DiagnosticWriter(root, capacity: 8, fileBytes: 2048, fileCount: 3);
            writer.StartSession(); await writer.FlushAsync();
            for (int i = 0; i < 30; i++) { writer.Record(new(DiagnosticArea.Runtime, DiagnosticCode.Stage) { Phase = i }); await writer.FlushAsync(); }
            string directory = Path.Combine(root, "diagnostics");
            Check(Directory.GetFiles(directory, "events-*.jsonl").Length == 3 && Directory.GetFiles(directory, "events-*.jsonl").Sum(p => new FileInfo(p).Length) <= 6144, "rotation bounds all owned event files");
            File.WriteAllText(Path.Combine(directory, "unrelated.jsonl"), PrivateCanary);
            for (int i = 0; i < 20000; i++) writer.Record(new(DiagnosticArea.Runtime, DiagnosticCode.Stage));
            await writer.FlushAsync();
            var overrun = await ExportFixture(root, writer);
            Check(overrun.Manifest.GetProperty("Health").GetProperty("Dropped").GetInt64() > 0 && !overrun.Manifest.GetProperty("Complete").GetBoolean(), "bounded queue drops are reported in the exported manifest");
            var disk = await ExportFixture(root);
            Check(disk.Manifest.GetProperty("Health").GetProperty("Dropped").GetInt64() > 0 && disk.Manifest.GetProperty("Collection").GetString() == "disk_snapshot_no_cross_process_flush", "CLI-style snapshot preserves persisted drops and states its flush limitation");
            string markerBefore = File.ReadAllText(Path.Combine(directory, "active-session.json"));
            await ExportFixture(root);
            Check(File.ReadAllText(Path.Combine(directory, "active-session.json")) == markerBefore, "disk-only export does not create, replace or clear a running session marker");
            await writer.EndSessionAsync();
            Check(!File.Exists(Path.Combine(directory, "active-session.json")), "normal exit clears the session marker only after writing the exit event");
            string fault = Path.Combine(root, "fault"); Directory.CreateDirectory(fault); File.WriteAllText(Path.Combine(fault, "diagnostics"), PrivateCanary);
            var broken = new DiagnosticWriter(fault); broken.StartSession(); await broken.FlushAsync();
            var failed = await ExportFixture(fault, broken);
            Check(failed.Manifest.GetProperty("Health").GetProperty("WriteFailures").GetInt64() > 0 && !failed.Manifest.GetProperty("Complete").GetBoolean(), "filesystem write failure exports explicit failure/missing coverage without affecting dictation");
            string background = Path.Combine(root, "background"); Directory.CreateDirectory(background);
            bool notificationUnobserved = false;
            DiagnosticRuntime.Run(background, () =>
            {
                EventHandler<UnobservedTaskExceptionEventArgs> observer = (_, e) => notificationUnobserved = !e.Observed;
                TaskScheduler.UnobservedTaskException += observer;
                try
                {
                    var weak = CreateUnobservedFault();
                    for (int i = 0; i < 10 && weak.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Thread.Sleep(10); }
                }
                finally { TaskScheduler.UnobservedTaskException -= observer; }
                return 0;
            });
            var backgroundResult = await ExportFixture(background);
            Check(notificationUnobserved && backgroundResult.Events.Any(e => e.Code == DiagnosticCode.UnobservedTaskException)
                && backgroundResult.Events.Any(e => e.Code == DiagnosticCode.NormalExit), "unobserved background faults record a delayed nonfatal event without changing exception observation policy");
            string interrupted = Path.Combine(root, "interrupted"); Directory.CreateDirectory(interrupted);
            try { DiagnosticRuntime.Run(interrupted, () => throw new InvalidOperationException(PrivateCanary)); }
            catch (InvalidOperationException) { }
            var fatal = await ExportFixture(interrupted);
            Check(fatal.Events.Any(e => e.Code == DiagnosticCode.FatalException && e.ExceptionType == "System.InvalidOperationException" && e.Stack?.Count > 0)
                && fatal.Manifest.GetProperty("ActiveSessionMarkerPresent").GetBoolean(), "fatal boundary exports safe own-code stack frames and leaves an unclean-session marker");
            var restarted = new DiagnosticWriter(interrupted); restarted.StartSession(); await restarted.FlushAsync();
            var restartedExport = await ExportFixture(interrupted, restarted);
            Check(restartedExport.Events.Any(e => e.Code == DiagnosticCode.PreviousSessionUnclean), "next runtime reports previous unclean termination without asserting a crash");
            await restarted.EndSessionAsync();
            string expired = Path.Combine(root, "expired"); Directory.CreateDirectory(Path.Combine(expired, "diagnostics"));
            var old = new DiagnosticEnvelope(1, Guid.NewGuid(), 1, DateTimeOffset.UtcNow.AddDays(-8), "0.1.0", new(DiagnosticArea.Runtime, DiagnosticCode.Started), 0, 0);
            string expiredFile = Path.Combine(expired, "diagnostics", "events-0.jsonl");
            File.WriteAllText(expiredFile, JsonSerializer.Serialize(old, LocalDiagnostics.Json) + "\n");
            var retained = new DiagnosticWriter(expired); retained.StartSession(); await retained.FlushAsync();
            Check(!File.ReadAllText(expiredFile).Contains(old.Session.ToString()), "startup removes expired rows from a recently touched current log");
            var trace = new DictationTrace(false, false); trace.AddTask(Guid.NewGuid().ToString());
            var summary = trace.Complete(AttemptOutcome.Success, FailureKind.None, false, false) with { Model = "historical-model-v1" };
            retained.Record(new(DiagnosticArea.Runtime, DiagnosticCode.Summary) { Summary = summary }); await retained.FlushAsync();
            var modelSnapshot = await ExportFixture(expired, retained);
            Check(modelSnapshot.Events.Any(e => e.Summary?.Model == "historical-model-v1"), "export preserves the originally recorded model instead of recomputing it with current code");
            await retained.EndSessionAsync();
            string corrupt = Path.Combine(root, "corrupt"); Directory.CreateDirectory(Path.Combine(corrupt, "diagnostics"));
            var nullEvent = new DiagnosticEnvelope(1, Guid.NewGuid(), 1, DateTimeOffset.UtcNow, "0.1.0", null!, 0, 0);
            var nullSummary = nullEvent with { Event = new(DiagnosticArea.Runtime, DiagnosticCode.Summary) { Summary = summary with { Stages = null!, Recognition = null! } } };
            File.WriteAllText(Path.Combine(corrupt, "diagnostics", "events-0.jsonl"), JsonSerializer.Serialize(nullEvent, LocalDiagnostics.Json) + "\n" + JsonSerializer.Serialize(nullSummary, LocalDiagnostics.Json) + "\n{\"unknown\":\"" + PrivateCanary + "\"}\n");
            var rejected = await ExportFixture(corrupt);
            Check(rejected.Manifest.GetProperty("RejectedRecords").GetInt32() == 3 && rejected.Events.Length == 0, "malformed/null/unknown-schema rows are rejected without aborting the feedback package");
            var shortcut = ShortcutDiagnostics.Parse("candidate-cancelled candidate=72 reason=dispatch-expired stage=confirmed event-at=2026-11-11T16:01:02.0000000+00:00");
            Check(shortcut.Candidate == 72 && shortcut.ShortcutReason == ShortcutDiagnosticReason.DispatchExpired && shortcut.ShortcutStage == ShortcutActivationKind.Confirmed && shortcut.SourceAt is not null,
                "native shortcut lifecycle mapping preserves candidate identity, original time and exact rejection reason");
            Check(ShortcutDiagnostics.Parse(PrivateCanary).Shortcut == ShortcutDiagnosticKind.Unknown, "arbitrary native listener strings never become exportable text");
            Check(File.ReadAllText(Path.Combine(directory, "unrelated.jsonl")) == PrivateCanary, "diagnostic cleanup touches only its owned filenames");
        }
        finally { Directory.Delete(root, true); }
    }
}
