using System.Collections.Concurrent;
using System.IO;
using System.Threading.Channels;
using Verbic;

internal static partial class Program
{
    static int checks;
    static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        checks++;
        Console.WriteLine("PASS " + label);
    }

    static int Main()
    {
        // The controller runs on its owner's single-threaded context, as the desktop UI thread does.
        var context = new SingleThreadContext();
        SynchronizationContext.SetSynchronizationContext(context);
        var task = RunAsync();
        _ = task.ContinueWith(_ => context.Complete(), TaskScheduler.Default);
        context.Run();
        try
        {
            task.GetAwaiter().GetResult();
            Console.WriteLine($"{checks} dictation checks passed. Isolated files and simulated devices, recognition and input only.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    static TaskCompletionSource<T> Gate<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    static async Task Until(Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!done()) await Task.Delay(1, timeout.Token);
    }

    static async Task RunAsync()
    {
        await ClipboardBorrowChecks();
        await ActivationChecks();
        await HoldChecks();
        await DeliveryChecks();
        await ModifierDeliveryChecks();
        await DiagnosticChecks();
        await PerformanceChecks();
        await NoSpeechChecks();
        await ReadyFailureChecks();
        await EarlyCaptureChecks();
        await GovernanceChecks();
        await BatchChecks();
        await RetryCancellationChecks();
        await AuthorizationChecks();
        await CorrectionChecks();
        await MicrophoneWarningChecks();
        await RecordingSoundChecks();
        await AudioDuckingChecks();
        await AudioLifetimeChecks();
        await ResultDeadlineChecks();
        await PreparedConnectionChecks();
        using (var f = new Fixture())
        {
            f.Host.Key = null;
            await f.Controller.ToggleAsync();
            Check(f.Controller.IsIdle && f.Host.KeyPrompts == 1 && f.Host.Microphones.Count == 1 && f.Host.Microphones[0].Disposals == 1
                && f.History.Entries.Count == 0, "missing key releases the early microphone without a history entry");
        }
        using (var f = new Fixture())
        {
            var phases = new List<DictationPhase>();
            f.Controller.ActivityChanged += () => phases.Add(f.Controller.Phase);
            await f.Controller.ToggleAsync();
            var mic = f.Host.Microphones.Single();
            mic.Emit([1, 2, 3, 4]);
            Check(f.Controller.Phase == DictationPhase.Recording && f.Host.CancelEnabled
                && f.Host.Trace.SequenceEqual(new[] { "microphone-start" }) && f.Host.Sessions.Count == 0,
                "batch recording captures locally without creating a recognition session");
            var entry = f.History.Entries.Single();
            await f.Controller.StopAsync();
            await f.Controller.Completion;
            Check(f.Controller.IsIdle && !f.Host.CancelEnabled && !f.Host.OverlayVisible, "success releases recording UI and returns idle");
            Check(f.History.Find(entry.Id) is { Status: HistoryStatus.Completed, Text: "recognized" }
                && !f.AudioExists(entry.Id), "success completes the same history entry and removes retry audio");
            Check(f.Host.Insertions.Single() == ("recognized", true), "final delivery carries the live session predicate");
            Check(mic.Disposals == 1 && f.Host.Sessions.Single().Disposals == 1, "success disposes each resource once");
            Check(phases.SequenceEqual(new[] { DictationPhase.Connecting, DictationPhase.Recording, DictationPhase.Finishing, DictationPhase.Idle }),
                "activity notifications retain the existing start, cleanup and delivery order");
            f.Controller.ShowLastResult();
            Check(f.Host.Results.Last().Text == "recognized", "last result remains available after successful delivery");
            f.History.Delete(entry.Id);
            Check(!f.Controller.CanShowLastResult, "deleting the result history also forgets the cached result");
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            var connect = Gate<bool>();
            var session = f.Host.QueueSession(); session.ConnectGate = connect;
            Task starting = f.Controller.ToggleAsync();
            f.Host.Microphones.Single().Emit([1, 2]);
            await f.Controller.StopAsync();
            Check(f.Controller.Phase == DictationPhase.Finishing && !starting.IsCompleted,
                "stop during connection retains audio and waits in finishing");
            connect.SetResult(true);
            await starting; await f.Controller.Completion;
            Check(session.Audio.SequenceEqual(new byte[] { 1, 2 }) && f.Host.Insertions.Single().Text == "recognized",
                "connection completion uploads the already stopped recording exactly once");
        }
        foreach (bool lateFailure in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            var connect = Gate<bool>();
            var old = f.Host.QueueSession(); old.ConnectGate = connect;
            Task starting = f.Controller.ToggleAsync();
            var oldMic = f.Host.Microphones.Single();
            await f.Controller.CancelAsync();
            Check(f.Controller.IsIdle && f.History.Entries.Count == 0 && old.Disposals == 1 && oldMic.Disposals == 1,
                "cancel while connecting removes history and releases resources");
            await f.Controller.ToggleAsync();
            old.Update("stale transcript"); oldMic.Emit([9, 9]); oldMic.Fail("late microphone failure");
            if (lateFailure) connect.SetException(new IOException("late connection failure")); else connect.SetResult(true);
            await starting;
            Check(f.Controller.Phase == DictationPhase.Recording && old.Runs == 0 && f.Host.Results.Count == 0,
                "late connection success/failure and callbacks cannot change the replacement recording");
            f.Host.Microphones.Last().Emit([2, 4]);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.History.Entries.Single().Text == "recognized" && f.Host.Sessions.Last().Audio.SequenceEqual(new byte[] { 2, 4 }),
                "replacement recording contains only its own audio and text");
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            var failure = Gate<string>();
            var session = f.Host.QueueSession(); session.RunOverride = (_, _) => failure.Task;
            await f.Controller.ToggleAsync();
            var mic = f.Host.Microphones.Single(); mic.Emit([1, 2]);
            session.Update("partial");
            mic.StopGate = Gate<byte[]>();
            mic.Fail("device failed " + f.Host.Key);
            await Until(() => f.Controller.Phase == DictationPhase.Cancelling);
            failure.SetException(new IOException("recognition failed too"));
            await f.Controller.Completion;
            Check(f.Host.Results.Count == 0 && !f.Controller.IsIdle, "concurrent recognition failure cannot finish microphone failure cleanup early");
            Task cancellingFailure = f.Controller.CancelAsync();
            Check(!cancellingFailure.IsCompleted, "cancellation waits for an in-progress failure to finish releasing its resources");
            mic.StopGate.SetResult([1, 2]);
            await cancellingFailure;
            var entry = f.History.Entries.Single();
            Check(entry.Status == HistoryStatus.Failed && entry.Text == "partial" && f.History.CanRetry(entry),
                "failure preserves partial text and audio for retry");
            Check(f.Host.Results.Single().Retry && !f.Host.Results.Single().Message.Contains(f.Host.Key!),
                "failure offers retry and redacts the configured key");
            Check(mic.Disposals == 1 && session.Disposals == 1, "competing failures release resources once");
            var immediate = f.Host.QueueSession(); immediate.RunOverride = (_, _) => Task.FromException<string>(new IOException("immediate failure"));
            await f.Controller.RetryLastAsync(); await f.Controller.Completion;
            Check(f.Controller.IsIdle && f.History.Find(entry.Id)!.Status == HistoryStatus.Failed
                && f.History.Find(entry.Id)!.Text == "partial",
                "an immediately failed retry preserves partial text and cannot re-enter finishing after cleanup");
            await f.Controller.RetryLastAsync(); await f.Controller.Completion;
            Check(f.Host.Microphones.Count == 1 && f.History.Entries.Single().Id == entry.Id
                && f.History.Find(entry.Id)!.CreatedAt == entry.CreatedAt && !f.AudioExists(entry.Id),
                "retry reuses saved audio and history age without reopening the microphone");
        }
        using (var f = new Fixture())
        {
            await f.Controller.ToggleAsync();
            var oldMic = f.Host.Microphones.Single(); oldMic.StopGate = Gate<byte[]>();
            Task stopping = f.Controller.StopAsync();
            await f.Controller.CancelAsync();
            await f.Controller.ToggleAsync();
            Check(f.Host.Microphones.Count == 1 && f.Controller.IsIdle, "cancelled native stop still owns the device and blocks a replacement");
            oldMic.StopGate.SetResult([9, 9]); await stopping; await f.Controller.WaitForAudioReleaseAsync();
            await f.Controller.ToggleAsync();
            Check(f.Controller.Phase == DictationPhase.Recording && f.History.Entries.Count == 1,
                "late stop completion cannot restore cancelled audio into a new recording");
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(oldMic.Disposals == 1 && f.History.Entries.Single().Status == HistoryStatus.Completed,
                "cancel during stop preserves the replacement recording and disposes the old microphone once");
        }
        using (var f = new Fixture())
        {
            f.Host.InsertGate = Gate<InputDelivery>();
            await f.Controller.ToggleAsync(); await f.Controller.StopAsync();
            await Until(() => f.Host.Insertions.Count == 1);
            Task oldCompletion = f.Controller.Completion;
            await f.Controller.CancelAsync();
            await f.Controller.ToggleAsync();
            f.Host.InsertGate.SetResult(new(true, true, "late delivery"));
            await oldCompletion;
            Check(f.Controller.Phase == DictationPhase.Recording && f.Host.Results.Count == 0,
                "cancel during delivery cannot let an old completion idle or overwrite the new recording");
            await f.Controller.CancelAsync(); await f.Controller.Completion;
            Check(f.Host.Sessions.All(s => s.Disposals == 1), "overlapping delivery and cancellation share one cleanup");
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            var stream = new FakeStream { Accept = false, MayHaveWritten = true }; f.Host.Stream = stream;
            await f.Controller.ToggleAsync();
            f.Host.Sessions.Single().Update("draft");
            await Until(() => f.Host.Streamed.Count == 1);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(stream.Updates.Count == 1 && f.Host.Streamed.Last() == "recognized" && f.Host.Insertions.Count == 0,
                "streaming target rejection permanently switches this recording to the card without final paste");
            Check(f.Host.Results.Last().Text == "recognized" && !f.Host.Results.Last().Error,
                "streaming fallback ends with the complete successful result");
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            var stream = new FakeStream(); f.Host.Stream = stream;
            await f.Controller.ToggleAsync();
            f.Host.Microphones.Single().Emit([1, 2]);
            f.Host.Sessions.Single().Update("draft");
            await Until(() => stream.Updates.Count == 1);
            f.Host.Microphones.Single().Fail("unplugged");
            await Until(() => f.Controller.IsIdle);
            int updates = stream.Updates.Count;
            await f.Controller.RetryLastAsync(); await f.Controller.Completion;
            Check(f.Host.Captures == 1 && stream.Updates.Count == updates && f.Host.Insertions.Count == 0
                && f.Host.Results.Last().Text == "recognized", "streaming retry uses the card without capturing or writing a target again");
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            var stream = new FakeStream { RequiresSentenceRecognition = true }; f.Host.Stream = stream;
            f.Host.QueueSession().Text = "first."; f.Host.QueueSession().Text = "second.";
            await f.Controller.ToggleAsync();
            var mic = f.Host.Microphones.Single();
            byte[] speech = Enumerable.Repeat(new byte[] { 232, 3 }, 1600).SelectMany(x => x).ToArray();
            mic.Emit(speech); mic.Emit(speech);
            for (int i = 0; i < 8; i++) mic.Emit(new byte[3200]);
            mic.Emit(speech);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Host.Sessions.Count == 2 && f.History.Entries.Single().Text == "first.second."
                && stream.Updates.Any(u => u.ConfirmedText == "first.") && f.Host.Insertions.Count == 0,
                "sentence input capability retains segmented recognition and incremental confirmed text");
        }
        using (var f = new Fixture())
        {
            Guid id = f.History.Begin(); f.History.SaveAudio(id, [4, 2]); f.History.Fail(id, "partial", "interrupted");
            var reloaded = new HistoryStore(f.Root); reloaded.Load();
            var restarted = new DictationController(reloaded, f.Host);
            Check(f.Host.Results.Count == 0 && reloaded.CanRetry(reloaded.Find(id)!),
                "reloading failed history keeps manual retry available without presenting a result");
            await restarted.RetryHistoryAsync(id); await restarted.Completion;
            Check(f.Host.Microphones.Count == 0 && f.Host.Sessions.Single().Audio.SequenceEqual(new byte[] { 4, 2 })
                && reloaded.Find(id)!.Status == HistoryStatus.Completed && f.Host.Insertions.Count == 0, "history row retries persisted audio through the same lifecycle");
        }
        using (var f = new Fixture())
        {
            f.History.SetRetention(0);
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([2, 2]);
            f.Host.Microphones.Single().Fail("unplugged");
            await Until(() => f.Controller.IsIdle);
            Check(f.History.Entries.Count == 0 && !Directory.EnumerateFiles(f.Root, "*.pcm", SearchOption.AllDirectories).Any(),
                "disabled history retains failed audio only in memory");
            await f.Controller.RetryLastAsync(); await f.Controller.Completion;
            Check(f.Host.Insertions.Count == 0 && f.Host.Results.Last().Text == "recognized" && f.History.Entries.Count == 0, "memory-only failure can retry without publishing history");
        }
        if (OperatingSystem.IsWindows())
        using (var f = new Fixture())
        {
            await f.Controller.ToggleAsync();
            Guid id = f.History.Entries.Single().Id;
            using var locked = new FileStream(Path.Combine(f.Root, "history.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Host.Insertions.Count == 1 && f.Host.Results.Count == 0 && f.Host.Notices.Single().Contains(L10n.Get("App.HistoryOperationFailed").Trim())
                && !f.AudioExists(id), "history write failure preserves successful delivery, removes audio and reports the warning");
        }
        else Console.WriteLine("SKIP history write failure during delivery (1 check): requires Windows file sharing locks");
    }

    // Queue-based stand-in for the WPF dispatcher: posts run in order on the thread that calls Run.
    sealed class SingleThreadContext : SynchronizationContext
    {
        readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = [];
        volatile bool completed;
        public override void Post(SendOrPostCallback d, object? state)
        {
            // Like a shut-down dispatcher, ignore work posted after completion.
            try { if (!completed) queue.Add((d, state)); }
            catch (InvalidOperationException) { }
        }
        internal void Complete() { completed = true; queue.CompleteAdding(); }
        internal void Run()
        {
            // Stop at completion without draining, matching a Send-priority dispatcher shutdown.
            while (!completed && queue.TryTake(out var item, Timeout.Infinite)) item.Callback(item.State);
        }
    }

    sealed class Fixture : IDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "Verbic-dictation-" + Guid.NewGuid().ToString("N"));
        internal readonly FakeHost Host = new();
        internal readonly HistoryStore History;
        internal readonly DictationController Controller;
        internal Fixture(TimeProvider? clock = null)
        {
            History = new(Root); History.Load(); Controller = new(History, Host, clock);
            History.Changed += Controller.ForgetHistoryResultIfRemoved;
        }
        internal bool AudioExists(Guid id) => File.Exists(Path.Combine(Root, id.ToString("N") + ".pcm"));
        public void Dispose() => Directory.Delete(Root, true);
    }

    sealed class FakeHost : IDictationHost
    {
        readonly SynchronizationContext context = SynchronizationContext.Current!;
        public bool StreamingOutput { get; set; }
        public bool Polish { get; set; } = true;
        public bool RecordingSounds { get; set; }
        internal Func<RecordingSound, bool> SoundPlayer = _ => false;
        public bool PlayRecordingSound(RecordingSound sound) => SoundPlayer(sound);
        internal bool LowerOtherAudio;
        internal readonly FakeOutputVolume Output = new(.8f);
        internal Func<Task<IDisposable?>>? AudioStartupOverride;
        internal readonly List<string> Notices = [];
        internal Func<string>? NoticeText;
        internal int OutputOpens;
        public Task<IDisposable?> StartAudioDuckingAsync() => !LowerOtherAudio ? Task.FromResult<IDisposable?>(null)
            : AudioStartupOverride?.Invoke() ?? AudioDucking.StartAsync(() => { OutputOpens++; return Output; });
        internal readonly List<string> Vocabulary = [];
        public IReadOnlyList<string> CorrectionVocabulary => Vocabulary;
        internal readonly List<(string Text, string[] Vocabulary)> Corrections = [];
        internal Func<string, IReadOnlyList<string>, CancellationToken, Task<CorrectionResult>>? CorrectOverride;
        internal readonly List<bool> CorrectionNotices = [];
        public void SetCorrectionFallback(bool visible) => CorrectionNotices.Add(visible);
        public Task<CorrectionResult> CorrectAsync(string key, string text, IReadOnlyList<string> vocabulary, CancellationToken token)
        {
            Corrections.Add((text, vocabulary.ToArray()));
            return CorrectOverride?.Invoke(text, vocabulary, token) ?? Task.FromResult(new CorrectionResult(text, CorrectionOutcome.Success));
        }
        public Guid? CredentialRevision { get; set; }
        internal Action? OnKeyRead;
        internal string? Key = "test-key";
        internal Exception? ShowError;
        internal readonly List<ReadyFailureDiagnostic> ReadyFailures = [];
        public void RecordReadyFailure(int phase, Exception error)
            => ReadyFailures.Add(ReadyFailureDiagnostic.From(phase, error));
        internal int KeyPrompts, Captures, KeyReads;
        public bool CanPreOpenMicrophone { get; set; } = true;
        internal Func<Task>? AuthorizeOverride;
        public Task AuthorizeMicrophoneAsync() => AuthorizeOverride?.Invoke() ?? Task.CompletedTask;
        internal TaskCompletionSource<bool>? OpenGate;
        internal readonly TaskCompletionSource<bool> OpenEntered = Gate<bool>();
        internal Exception? OpenError, KeyError;
        internal bool OpenRequested;
        internal bool CancelEnabled, OverlayVisible;
        internal readonly List<bool> MicrophoneWarnings = [];
        internal bool MicrophoneWarning;
        internal readonly List<string> Trace = [], Streamed = [];
        internal readonly List<AttemptSummary> Summaries = [];
        internal Action<DiagnosticEvent>? DiagnosticSink;
        internal Action<AttemptSummary>? SummarySink;
        internal Func<byte[], DictationTrace, CancellationToken, Task<string>>? BatchOverride;
        internal Func<string, Func<bool>, Task<InputDelivery>>? InputOverride;
        internal Func<string, Func<bool>, CancellationToken, Task<InputDelivery>>? CancellableInputOverride;
        public bool CanActivate { get; set; } = true;
        internal int ProcessingHints;
        public void ShowProcessingHint() => ProcessingHints++;
        public void ClearProcessingHint() { }
        public void RecordEvent(DiagnosticEvent value) => DiagnosticSink?.Invoke(value);
        public void RecordDiagnostic(AttemptSummary summary) { Summaries.Add(summary); SummarySink?.Invoke(summary); }
        internal readonly List<FakeMicrophone> Microphones = [];
        internal readonly List<FakeSession> Sessions = [];
        readonly Queue<FakeSession> pending = new();
        internal readonly List<(string Text, bool Active)> Insertions = [];
        internal readonly List<(string Text, string Message, bool Error, bool Retry)> Results = [];
        internal FakeStream? Stream;
        internal Func<IRecognitionSession>? RecognitionOverride;
        internal readonly List<OverlayState> Overlays = [];
        internal TaskCompletionSource<InputDelivery>? InsertGate;
        internal FakeSession QueueSession() { var session = new FakeSession(Trace); pending.Enqueue(session); return session; }
        public string? LoadKey() { KeyReads++; OnKeyRead?.Invoke(); if (KeyError is not null) throw KeyError; return Key; }
        public Task StartMicrophoneAsync(Action start)
        {
            OpenRequested = true;
            if (OpenGate is not null) return Task.Run(start);
            start(); return Task.CompletedTask;
        }
        public IAudioRecording CreateMicrophone() { var mic = new FakeMicrophone(Trace) { OpenGate = OpenGate, OpenError = OpenError, OpenEntered = OpenEntered }; Microphones.Add(mic); return mic; }
        public IRecognitionSession CreateRecognition(string key)
        {
            if (RecognitionOverride is not null) return RecognitionOverride();
            var session = pending.Count > 0 ? pending.Dequeue() : new FakeSession(Trace);
            Sessions.Add(session); return session;
        }
        public async Task<string> TranscribeAsync(string key, byte[] audio, DictationTrace trace, CancellationToken token)
        {
            if (BatchOverride is not null) return await BatchOverride(audio, trace, token);
            await using var session = CreateRecognition(key);
            await session.ConnectAsync(token);
            var frames = Channel.CreateUnbounded<byte[]>();
            frames.Writer.TryWrite(audio); frames.Writer.TryComplete();
            return await session.RunAsync(frames.Reader, token);
        }
        public Task<IStreamingInput?> CaptureStreamingTargetAsync() { Captures++; return Task.FromResult<IStreamingInput?>(Stream); }
        public Task<InputDelivery> InsertAsync(string text, Func<bool> active, CancellationToken token, Action<DiagnosticEvent> report)
        {
            Insertions.Add((text, active()));
            return CancellableInputOverride?.Invoke(text, active, token) ?? InputOverride?.Invoke(text, active) ?? InsertGate?.Task ?? Task.FromResult(new InputDelivery(true, false, ""));
        }
        public void Invoke(Action action) => action();
        public void Post(Action action) => context.Post(_ => action(), null);
        public void EnableCancel(bool enabled) => CancelEnabled = enabled;
        public void ShowOverlay(OverlayState state) { if (ShowError is not null) throw ShowError; OverlayVisible = true; Overlays.Add(state); }
        public void HideOverlay() => OverlayVisible = false;
        public void Meter(float level) { }
        public void SetMicrophoneWarning(bool visible) { MicrophoneWarning = visible; MicrophoneWarnings.Add(visible); }
        public void ResetResult() { }
        public void HideResult() { }
        public void PresentResult(string text, string message, bool error = false, bool retry = false, Func<string>? messageSource = null, bool continuesPreview = false) => Results.Add((text, message, error, retry));
        public void PresentStreaming(string text) => Streamed.Add(text);
        public void ConfigureKey() => KeyPrompts++;
        public void HistoryMessage(Func<string> message) { NoticeText = message; Notices.Add(message()); }
    }

    sealed class FakeMicrophone(List<string> trace) : IAudioRecording
    {
        readonly List<byte> audio = [];
        internal int Disposals, Stops;
        internal TaskCompletionSource<byte[]>? StopGate;
        public event Action<byte[]>? Frame;
        public event Action<float>? Level;
        public event Action<Exception>? Failed;
        internal TaskCompletionSource<bool>? OpenGate, OpenEntered;
        internal Exception? OpenError, DisposeError;
        internal TaskCompletionSource<bool>? DisposeGate;
        internal readonly TaskCompletionSource<bool> DisposeEntered = Gate<bool>();
        bool sealedAudio;
        public event Action<long>? FirstAudio;
        bool emitted;
        public void Start()
        {
            OpenEntered?.TrySetResult(true);
            OpenGate?.Task.GetAwaiter().GetResult();
            if (OpenError is not null) throw OpenError;
            trace.Add("microphone-start");
        }
        internal void Emit(byte[] bytes) { if (!emitted) { emitted = true; FirstAudio?.Invoke(System.Diagnostics.Stopwatch.GetTimestamp()); } if (!sealedAudio) audio.AddRange(bytes); Frame?.Invoke(bytes); Level?.Invoke(.5f); }
        internal void EmitLevel(float level) => Level?.Invoke(level);
        internal void Fail(string message) => Failed?.Invoke(new IOException(message));
        public Task<byte[]> StopAsync() { Stops++; return StopGate?.Task ?? Task.FromResult(Snapshot()); }
        public byte[] Snapshot() => audio.ToArray();
        public byte[] Seal() { sealedAudio = true; return Snapshot(); }
        public void Dispose()
        {
            Disposals++; DisposeEntered.TrySetResult(true);
            DisposeGate?.Task.GetAwaiter().GetResult();
            if (DisposeError is not null) throw DisposeError;
        }
    }

    sealed class FakeSession(List<string> trace) : IRecognitionSession
    {
        internal TaskCompletionSource<bool>? ConnectGate;
        internal Func<ChannelReader<byte[]>, CancellationToken, Task<string>>? RunOverride;
        internal string Text = "recognized";
        internal int Disposals, Runs;
        internal Exception? DisposeError;
        internal readonly List<byte> Audio = [];
        public event Action<Transcript>? Updated;
        public Task ConnectAsync(CancellationToken token) { trace.Add("connect"); return ConnectGate?.Task ?? Task.CompletedTask; }
        public async Task<string> RunAsync(ChannelReader<byte[]> audio, CancellationToken token)
        {
            Runs++;
            if (RunOverride is not null) return await RunOverride(audio, token);
            await foreach (var frame in audio.ReadAllAsync(token)) Audio.AddRange(frame);
            return Text;
        }
        internal void Update(string text) => Updated?.Invoke(new(text, false));
        public ValueTask DisposeAsync() { Disposals++; if (DisposeError is not null) throw DisposeError; return ValueTask.CompletedTask; }
    }

    sealed class FakeStream : IStreamingInput
    {
        public bool MayHaveWritten { get; set; }
        public bool RequiresSentenceRecognition { get; init; }
        internal bool Accept = true;
        internal Func<Transcript, Func<bool>, CancellationToken, Task<bool>>? UpdateOverride;
        internal readonly List<Transcript> Updates = [];
        public Task<bool> UpdateAsync(Transcript update, Func<bool> active, CancellationToken token)
        { Updates.Add(update); if (UpdateOverride is not null) return UpdateOverride(update, active, token); if (Accept && active() && update.Text.Length > 0) MayHaveWritten = true; return Task.FromResult(Accept && active()); }
    }
}
