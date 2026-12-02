using System.IO;
using System.Diagnostics;
using System.Threading.Channels;

namespace Verbic;

internal enum DictationPhase { Idle, Preparing, Connecting, Recording, Finishing, Cancelling }

internal interface IAudioRecording : IAudioLevelSource
{
    event Action<byte[]>? Frame;
    event Action<long>? FirstAudio;
    Task<byte[]> StopAsync();
    byte[] Snapshot();
    // Freeze managed PCM without waiting for native calls or invoking frame callbacks.
    byte[] Seal();
}

// External effects of dictation. The Windows adapter owns UI, credentials and native input;
// the controller owns transitions, recording resources, history and retry policy.
internal interface IDictationHost
{
    bool StreamingOutput { get; }
    bool Polish { get; }
    bool ContextEnhancement => false;
    Guid? CredentialRevision => null;
    IReadOnlyList<string> CorrectionVocabulary { get; }
    bool Reconnecting => false;
    string? LoadKey();
    IAudioRecording CreateMicrophone();
    string DescribeMicrophoneStartError(Exception error) => MicrophoneStartError.Describe(error, null);
    bool CanPreOpenMicrophone => true;
    Task AuthorizeMicrophoneAsync() => Task.CompletedTask;
    // Production runs device construction/start off the dispatcher. Simulated hosts may execute inline.
    Task StartMicrophoneAsync(Action start) => Task.Run(start);
    bool RecordingSounds { get; }
    bool PlayRecordingSound(RecordingSound sound);
    Task<IDisposable?> StartAudioDuckingAsync();
    IRecognitionSession CreateRecognition(string key);
    Task<string> TranscribeAsync(string key, byte[] audio, DictationTrace trace, CancellationToken token);
    Task<CorrectionResult> CorrectAsync(string key, string text, IReadOnlyList<string> vocabulary, CancellationToken token);
    void SetCorrectionFallback(bool visible);
    Task<IStreamingInput?> CaptureStreamingTargetAsync();
    Task<InputDelivery> InsertAsync(string text, Func<bool> active, CancellationToken token, Action<DiagnosticEvent> report);
    bool CanActivate => true;
    void ShowProcessingHint();
    void ClearProcessingHint();
    void Invoke(Action action);
    void Post(Action action);
    void EnableCancel(bool enabled);
    void ShowOverlay(OverlayState state);
    void HideOverlay();
    void Meter(float level);
    void SetMicrophoneWarning(bool visible);
    void ResetResult();
    void HideResult();
    void PresentResult(string text, string message, bool error = false, bool retry = false, Func<string>? messageSource = null, bool continuesPreview = false);
    void PresentStreaming(string text);
    void ConfigureKey();
    void HistoryMessage(Func<string> message);
    void RecordEvent(DiagnosticEvent value) { }
    void RecordDiagnostic(AttemptSummary summary) { }
    void RecordReadyFailure(int phase, Exception error) { }
}

// Called on the owning dispatcher. Each asynchronous callback captures its recording,
// so an old connection, microphone or transcript cannot act on a replacement recording.
internal sealed class DictationController(HistoryStore history, IDictationHost host, TimeProvider? timeProvider = null)
{
    readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    readonly RecordingSoundQueue sounds = new(host.PlayRecordingSound);
    sealed class Recording(bool streaming, bool retry, string key, TimeProvider clock)
    {
        internal readonly DictationTrace Trace = new(streaming, retry);
        internal readonly CancellationTokenSource Cancellation = new(Timeout.InfiniteTimeSpan, clock);
        internal readonly CancellationTokenSource DeliveryCancellation = new();
        internal readonly bool Streaming = streaming;
        internal readonly bool Retry = retry;
        internal string Key = key;
        // 30 seconds covers the connection deadline as well as short upload stalls.
        internal readonly Channel<byte[]> Frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(300)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        internal readonly object AudioGate = new();
        internal List<byte[]>? BeforeConfirmation = [];
        internal IReadOnlyList<byte[]> Prefix = [];
        internal Task Startup = Task.CompletedTask;
        internal DictationAudio? Audio;
        internal Task<byte[]>? Stop;
        internal string AudioWarningKey => Audio?.WarningKey ?? "";
        internal string AudioWarning => AudioWarningKey.Length == 0 ? "" : "\n\n" + L10n.Get(AudioWarningKey);
        internal bool StartupIssued, ConfirmedTrigger, Held;
        internal Task? Stopping;
        internal Exception? StartError;
        internal long CandidateId, PressedAt;
        internal IRecognitionSession? Recognition;
        internal Task<IStreamingInput?>? Target;
        internal Task Pump = Task.CompletedTask;
        internal Task<CorrectionResult>? Correction;
        internal bool Polish;
        internal string[] Vocabulary = [];
        internal Task? Cleanup, Termination;
        internal TaskCompletionSource? StartRequested;
        internal bool StopAfterStart, DeliveryPending;
        internal Guid? HistoryId;
        internal HistoryEntry? RetryEntry;
        internal byte[]? RetryAudio;
        internal string RetryText = "";
        internal volatile bool Invalidated;
        internal bool Fallback, Reconnecting;
        internal long? MicrophoneStarted;
        internal bool HeardSound, MicrophoneWarning;
        internal string Text = "", Confirmed = "", Streamed = "", ConfirmedStreamed = "";
        internal Func<string>? HistoryNotice;
        internal string HistoryWarning => HistoryNotice?.Invoke() ?? "";
    }

    Recording? active;
    Recording? cancellingForStart;
    ShortcutActivation? pendingStart;
    bool pendingHoldReleased;
    readonly HashSet<long> stopCandidates = [];
    long cancellationStarted;
    readonly HashSet<long> rejectedCandidates = [];

    DictationAudio? lastAudioResources;
    public Task WaitForAudioReleaseAsync() => lastAudioResources?.ReleasedTask ?? Task.CompletedTask;
    byte[]? lastAudio;
    Guid? resultHistoryId;
    string lastText = "";
    public DictationPhase Phase { get; private set; }
    public bool IsIdle => Phase == DictationPhase.Idle;
    public bool HasVolatileRetry => lastAudio is { Length: > 0 } && (resultHistoryId is not { } id || history.Find(id) is not { } entry || !history.CanRetry(entry));
    public bool CanShowLastResult => IsIdle && (!string.IsNullOrWhiteSpace(lastText) || lastAudio is { Length: > 0 });
    public Task Completion { get; private set; } = Task.CompletedTask;
    public event Action? ActivityChanged;
    bool IsCurrent(Recording recording) => ReferenceEquals(active, recording) && !recording.Invalidated;

    // The UI ticks while waiting for the first sound. No audio callbacks is also silence.
    // Return false once no more checks are needed; a later level callback clears the warning.
    public bool CheckMicrophone()
    {
        if (active is not { } recording || !IsCurrent(recording) || Phase != DictationPhase.Recording
            || recording.MicrophoneStarted is not { } started || recording.HeardSound || recording.MicrophoneWarning) return false;
        if (clock.GetElapsedTime(started) < TimeSpan.FromSeconds(3)) return true;
        recording.MicrophoneWarning = true;
        host.SetMicrophoneWarning(true);
        return false;
    }

    void ClearMicrophoneWarning(Recording recording)
    {
        if (!recording.MicrophoneWarning) return;
        recording.MicrophoneWarning = false;
        host.SetMicrophoneWarning(false);
    }

    public void ResetResult()
    {
        lastAudio = null;
        resultHistoryId = null;
        lastText = "";
        host.HideResult();
    }

    public void ShowLastResult()
    {
        if (!CanShowLastResult) return;
        bool retry = lastAudio is { Length: > 0 };
        string? reason = retry && resultHistoryId is { } id ? history.Find(id)?.Error : null;
        host.PresentResult(lastText, reason ?? L10n.Get("App.CurrentResult"), error: retry, retry: retry);
    }

    void ActivationEvent(ShortcutActivation activation, ActivationDisposition disposition, ActivationReason reason)
        => host.RecordEvent(new(DiagnosticArea.Shortcut, DiagnosticCode.ActivationDisposition)
        { Candidate = activation.Id, ShortcutStage = activation.Kind,
            Phase = (int)Phase, Activation = disposition, ActivationReason = reason });

    public void DiscardPendingActivation(ActivationReason reason)
    {
        if (pendingStart is not { } pending) return;
        pendingStart = null;
        if (pending.Kind == ShortcutActivationKind.Pressed) rejectedCandidates.Add(pending.Id);
        ActivationEvent(pending, ActivationDisposition.Rejected, reason);
    }

    public async Task ActivateAsync(ShortcutActivation activation)
    {
        if (activation.Kind == ShortcutActivationKind.Released)
        {
            rejectedCandidates.Remove(activation.Id);
            bool stopCandidate = stopCandidates.Remove(activation.Id);
            if (pendingStart is { } queuedRelease && queuedRelease.Id == activation.Id && activation.Held)
            {
                pendingStart = null;
                pendingHoldReleased = true;
                ActivationEvent(activation, ActivationDisposition.Rejected, ActivationReason.AudioReleasePending);
            }
            if (active is { Invalidated: false } released && released.CandidateId == activation.Id)
            {
                released.Held = false;
                if (activation.Held && released.ConfirmedTrigger) await StopAsync();
            }
            else if (stopCandidate && activation.Held && Phase is DictationPhase.Connecting or DictationPhase.Recording)
                await StopAsync();
            return;
        }
        if (activation.Kind == ShortcutActivationKind.Held)
        {
            if (pendingStart is { } queuedHold && queuedHold.Id == activation.Id)
                pendingStart = queuedHold with { Held = true };
            if (active is { Invalidated: false, Stopping: null } held && held.CandidateId == activation.Id) held.Held = true;
            return;
        }
        if (activation.Kind == ShortcutActivationKind.Cancelled)
        {
            stopCandidates.Remove(activation.Id);
            rejectedCandidates.Remove(activation.Id);
            if (pendingStart is { } queued && queued.Id == activation.Id)
            {
                pendingStart = null;
                ActivationEvent(queued, ActivationDisposition.Rejected, ActivationReason.CandidateCancelled);
            }
            if (active is { Invalidated: false } candidate && candidate.CandidateId == activation.Id
                && (!candidate.ConfirmedTrigger || (candidate.Stopping is null && (candidate.Held || activation.Held))))
                await CancelAsync();
            rejectedCandidates.Remove(activation.Id);
            return;
        }
        if (!host.CanActivate)
        {
            DiscardPendingActivation(ActivationReason.BridgePaused);
            if (activation.Kind == ShortcutActivationKind.Pressed) rejectedCandidates.Add(activation.Id);
            else rejectedCandidates.Remove(activation.Id);
            ActivationEvent(activation, ActivationDisposition.Rejected, ActivationReason.BridgePaused);
            return;
        }
        if (activation.Kind == ShortcutActivationKind.Confirmed && rejectedCandidates.Contains(activation.Id))
        {
            if (Phase == DictationPhase.Finishing) host.ShowProcessingHint();
            ActivationEvent(activation, ActivationDisposition.Rejected, ActivationReason.CandidateMismatch);
            return;
        }
        // A modifier gesture begun during toggle recording is a stop probe. Holding
        // it must not stop until clean release, because another key may still join it.
        if (activation.Kind == ShortcutActivationKind.Confirmed && activation.Held && stopCandidates.Contains(activation.Id)) return;
        if (Phase == DictationPhase.Cancelling)
        {
            if (cancellingForStart is not null && ReferenceEquals(active, cancellingForStart)
                && clock.GetElapsedTime(cancellationStarted) < TimeSpan.FromSeconds(2))
            {
                if (pendingStart is { } previous && previous.Id != activation.Id)
                {
                    ActivationEvent(previous, ActivationDisposition.Replaced, ActivationReason.Superseded);
                    if (previous.Kind == ShortcutActivationKind.Pressed) rejectedCandidates.Add(previous.Id);
                }
                pendingStart = activation;
                pendingHoldReleased = false;
                cancellingForStart.StartRequested!.TrySetResult();
                ActivationEvent(activation, ActivationDisposition.Deferred, ActivationReason.AudioReleasePending);
            }
            else
            {
                if (activation.Kind == ShortcutActivationKind.Pressed) rejectedCandidates.Add(activation.Id);
                ActivationEvent(activation, ActivationDisposition.Rejected,
                    cancellingForStart is null ? ActivationReason.FailureCleanup : ActivationReason.CleanupDeadline);
                if (cancellingForStart is not null && activation.Kind == ShortcutActivationKind.Confirmed) ShowAudioReleasePending();
            }
            return;
        }
        if (Phase == DictationPhase.Finishing)
        {
            if (activation.Kind == ShortcutActivationKind.Pressed) rejectedCandidates.Add(activation.Id);
            else host.ShowProcessingHint();
            ActivationEvent(activation, ActivationDisposition.Rejected, ActivationReason.Processing);
            return;
        }
        if (activation.Kind == ShortcutActivationKind.Confirmed && activation.Id != 0
            && active is { ConfirmedTrigger: true } confirmed && confirmed.CandidateId == activation.Id)
        {
            ActivationEvent(activation, ActivationDisposition.Rejected, ActivationReason.CandidateMismatch);
            return;
        }
        if (activation.Kind == ShortcutActivationKind.Pressed)
        {
            if (IsIdle && !AudioBlocked(show: false)) BeginCandidate(activation.Id, activation.PressedAt, confirmed: false);
            else if (IsIdle) ActivationEvent(activation, ActivationDisposition.Rejected, ActivationReason.AudioReleasePending);
            else if (active is { ConfirmedTrigger: true } && Phase is DictationPhase.Connecting or DictationPhase.Recording) stopCandidates.Add(activation.Id);
            return;
        }
        if (active is { ConfirmedTrigger: false, Invalidated: false } pending && pending.CandidateId == activation.Id)
        {
            pending.Held = activation.Held;
            await ConfirmAsync(pending, activation.At);
        }
        else if (IsIdle)
        {
            if (AudioBlocked(show: true))
            {
                ActivationEvent(activation, ActivationDisposition.Rejected, ActivationReason.AudioReleasePending);
                return;
            }
            var recording = BeginCandidate(activation.Id, activation.PressedAt, confirmed: true);
            recording.Held = activation.Held;
            await ConfirmAsync(recording, activation.At);
        }
        else if (Phase is DictationPhase.Recording or DictationPhase.Connecting)
        { stopCandidates.Remove(activation.Id); await StopAsync(); }
        else ActivationEvent(activation, ActivationDisposition.Rejected, ActivationReason.CandidateMismatch);
    }

    public Task ToggleAsync() => ActivateAsync(new(0, ShortcutActivationKind.Confirmed, 0, 0));

    Recording BeginCandidate(long id, long pressedAt, bool confirmed)
    {
        var recording = new Recording(host.StreamingOutput, false, "", clock) { CandidateId = id, PressedAt = pressedAt };
        recording.Trace.Sink = host.RecordEvent;
        recording.Trace.Emit(new(DiagnosticArea.Shortcut, DiagnosticCode.Started) { Streaming = recording.Streaming, Retry = false, Candidate = id });
        recording.Trace.Mark(AttemptStage.Candidate);
        active = recording;
        Phase = DictationPhase.Preparing;
        if (confirmed || host.CanPreOpenMicrophone) StartMicrophone(recording);
        return recording;
    }

    bool AudioBlocked(bool show)
    {
        if (lastAudioResources is null || lastAudioResources.Released) return false;
        if (show) ShowAudioReleasePending();
        return true;
    }

    void ShowAudioReleasePending(Recording? recording = null) => host.PresentResult("", L10n.Get("App.AudioReleasePending") + recording?.AudioWarning,
        error: true, messageSource: () => L10n.Get("App.AudioReleasePending") + recording?.AudioWarning);

    void StartMicrophone(Recording recording)
    {
        recording.Trace.Mark(AttemptStage.MicrophoneOpening);
        recording.StartupIssued = true;
        var resources = new DictationAudio(host, sounds, microphone =>
        {
            microphone.FirstAudio += at => recording.Trace.FirstAudio(recording.PressedAt, at);
            microphone.Frame += data =>
            {
                recording.Trace.AudioFrame(data.Length);
                lock (recording.AudioGate)
                {
                    if (recording.Invalidated || !recording.Streaming) return;
                    if (recording.BeforeConfirmation is { } pending) pending.Add(data);
                    else if (!recording.Frames.Writer.TryWrite(data)) host.Post(async () =>
                    {
                        if (IsCurrent(recording)) await FailAsync(recording, L10n.Get("App.UploadBacklog"));
                    });
                }
            };
            microphone.Level += level => host.Post(() =>
            {
                if (!IsCurrent(recording)) return;
                if (level >= 0.01f) recording.HeardSound = true;
                if (!recording.ConfirmedTrigger || Phase != DictationPhase.Recording) return;
                host.Meter(level);
                if (recording.HeardSound) ClearMicrophoneWarning(recording);
            });
            microphone.Failed += error => host.Post(async () =>
            {
                if (!IsCurrent(recording)) return;
                recording.Trace.Error(DiagnosticArea.Microphone, error);
                recording.StartError = error;
                if (recording.ConfirmedTrigger) await FailAsync(recording, L10n.Get("App.MicrophoneError") + error.Message);
                else await ReleaseAudioAsync(recording);
            });
        }, () =>
        {
            recording.Trace.Mark(AttemptStage.MicrophoneStarted);
            recording.MicrophoneStarted = clock.GetTimestamp();
        }, () => { if (!recording.Trace.Finished) recording.Trace.Mark(AttemptStage.AudioStopped); },
            error => recording.Trace.Error(DiagnosticArea.Microphone, error), clock);
        recording.Audio = lastAudioResources = resources;
        resources.Start();
        recording.Startup = ObserveStartupAsync(recording);
        _ = MicrophoneReadyAsync(recording);
    }

    async Task ObserveStartupAsync(Recording recording)
    {
        try { await recording.Audio!.Startup; }
        catch (OperationCanceledException) when (recording.Invalidated) { }
        catch (Exception error)
        {
            recording.Trace.Error(DiagnosticArea.Microphone, error);
            recording.StartError = error;
        }
    }

    async Task MicrophoneReadyAsync(Recording recording)
    {
        try
        {
            await recording.Startup;
            if (!IsCurrent(recording)) return;
            if (recording.StartError is { } error)
            {
                if (recording.ConfirmedTrigger) await FailAsync(recording, error.Message, DictationTrace.Classify(error));
                else await ReleaseAudioAsync(recording);
            }
            else if (recording.ConfirmedTrigger && Phase == DictationPhase.Connecting && !recording.StopAfterStart) ShowRecording(recording);
        }
        catch (Exception error)
        {
            // This task runs independently of confirmation. A presentation failure must not
            // leave an invisible recording running or become an unobserved task exception.
            host.RecordReadyFailure((int)Phase, error);
            if (!recording.ConfirmedTrigger) { recording.StartError = error; return; }
            Task failure = Task.CompletedTask;
            host.Invoke(() => failure = IsCurrent(recording)
                ? FailAsync(recording, error.Message, DictationTrace.Classify(error)) : CleanupAsync(recording));
            await failure;
        }
    }

    void ShowRecording(Recording recording)
    {
        Phase = DictationPhase.Recording;
        host.ShowOverlay(recording.Streaming && (recording.Reconnecting || host.Reconnecting) ? OverlayState.Reconnecting : OverlayState.Recording);
        if (host.RecordingSounds) recording.Audio!.PlayStartSound();
        ActivityChanged?.Invoke();
    }

    async Task ConfirmAsync(Recording recording, long confirmedAt)
    {
        if (!IsCurrent(recording) || recording.ConfirmedTrigger) return;
        // Request opening before credentials, history, input capture or recognition work.
        if (!recording.StartupIssued) StartMicrophone(recording);
        recording.ConfirmedTrigger = true;
        lastAudio = null;
        resultHistoryId = null;
        recording.Trace.Confirm(recording.PressedAt, confirmedAt);
        lock (recording.AudioGate)
        {
            recording.Prefix = recording.BeforeConfirmation!;
            recording.BeforeConfirmation = null;
        }
        await StartAsync(prepared: recording);
    }

    Task<byte[]> StopMicrophoneAsync(Recording recording)
        => recording.Stop ??= recording.Audio!.StopAsync();

    async Task ReleaseAudioAsync(Recording recording)
    {
        if (recording.Audio is not { } audio) return;
        _ = ForgetReleasedAudioAsync(audio);
        // Microphone and output each have two seconds; wait concurrently, not serially.
        await Task.WhenAll(audio.ReleaseMicrophoneAsync(), audio.RestoreAsync());
        if (audio.WarningKey == "AudioDucking.RestoreFailed" && !recording.ConfirmedTrigger)
            host.HistoryMessage(() => L10n.Get(audio.WarningKey));
    }

    async Task ForgetReleasedAudioAsync(DictationAudio audio)
    {
        await audio.ReleaseAsync();
        if (ReferenceEquals(lastAudioResources, audio)) lastAudioResources = null;
    }

    async Task StartAsync(bool retry = false, Guid? retryId = null, Recording? prepared = null)
    {
        if ((prepared is null && !IsIdle) || (retry && lastAudio is null)) return;
        var recording = prepared ?? new Recording(host.StreamingOutput, retry, "", clock) { HistoryId = retryId, ConfirmedTrigger = true,
            RetryAudio = retry ? lastAudio : null,
            RetryText = retry ? lastText : "" };
        if (prepared is null)
        {
            recording.Trace.Sink = host.RecordEvent;
            recording.Trace.Emit(new(DiagnosticArea.Runtime, DiagnosticCode.Started) { Streaming = recording.Streaming, Retry = retry });
        }
        Guid? revision = host.CredentialRevision;
        recording.Trace.Begin(new(recording.Streaming, host.Polish, host.ContextEnhancement, revision,
            recording.Streaming ? RecognitionStrategy.Unknown : RecognitionStrategy.Batch)
        { Model = recording.Streaming ? DashScopeSession.Model : BatchRecognition.Model });
        if (retry && lastAudio is not null) recording.Trace.RetryAudio(lastAudio.Length);
        string? key;
        try { key = host.LoadKey(); }
        catch (Exception error)
        {
            recording.Trace.Error(DiagnosticArea.Settings, error);
            if (prepared is null) { FinishDiagnostic(recording, AttemptOutcome.Failure, FailureKind.Other); throw; }
            await FailAsync(recording, error.Message, DictationTrace.Classify(error));
            return;
        }
        recording.Trace.Configuration = recording.Trace.Configuration! with { CredentialRevision = revision == host.CredentialRevision ? revision : null };
        if (string.IsNullOrWhiteSpace(key))
        {
            recording.Trace.Emit(new(DiagnosticArea.Settings, DiagnosticCode.MissingCredential));
            if (prepared is not null)
            {
                recording.Invalidated = true; await CleanupAsync(recording);
                if (recording.AudioWarningKey.Length > 0) host.HistoryMessage(() => L10n.Get(recording.AudioWarningKey));
            }
            FinishDiagnostic(recording, AttemptOutcome.Failure, FailureKind.Other);
            host.ConfigureKey(); return;
        }
        recording.Key = key;
        recording.Polish = host.Polish;
        if (!recording.Streaming && recording.Polish) recording.Vocabulary = host.CorrectionVocabulary.ToArray();
        active = recording;
        Phase = DictationPhase.Connecting;
        ActivityChanged?.Invoke();
        CancellationToken token = recording.Cancellation.Token;
        host.EnableCancel(true);
        host.ResetResult();
        host.SetCorrectionFallback(false);
        lastText = "";
        try
        {
            recording.Trace.Mark(AttemptStage.RecognitionStarted);
            recording.Target = recording.Streaming
                ? retry ? Task.FromResult<IStreamingInput?>(null) : host.CaptureStreamingTargetAsync() : null;
            if (!retry)
            {
                lastAudio = null;
                resultHistoryId = null;
                if (history.IsAvailable) TryHistory(recording, () => recording.HistoryId = history.Begin());
                else recording.HistoryNotice = () => history.Warning;
                token.ThrowIfCancellationRequested();
                if (recording.Startup.IsCompleted)
                {
                    if (recording.StartError is { } error) throw error;
                    ShowRecording(recording);
                }
            }
            else
            {
                if (retryId is { } id && history.Find(id) is not null) recording.RetryEntry = history.BeginRetry(id);
                host.ShowOverlay(OverlayState.Connecting);
            }
            // A first authorization prompt has its own 30-second budget. Do not
            // consume the connection's 20 seconds before the user can grant access.
            if (recording.Audio is { } resources) await resources.PermissionReady;
            if (!IsCurrent(recording)) return;
            if (!recording.Streaming)
            {
                if (retry)
                {
                    Phase = DictationPhase.Finishing;
                    host.ShowOverlay(OverlayState.Retrying);
                    Completion = ObserveAsync(recording, token, lastAudio!);
                }
                if (!retry) await recording.Startup;
                return;
            }
            bool sentences = recording.Streaming && (await recording.Target!)?.RequiresSentenceRecognition == true;
            recording.Trace.Configuration = recording.Trace.Configuration! with { Strategy = sentences ? RecognitionStrategy.Sentences : RecognitionStrategy.Continuous };
            token.ThrowIfCancellationRequested();
            IRecognitionSession CreateRecognition()
            {
                var session = host.CreateRecognition(key);
                session.AttachTrace(recording.Trace);
                session.Reconnecting += reconnecting => host.Invoke(() =>
                {
                    if (!IsCurrent(recording)) return;
                    recording.Reconnecting = reconnecting;
                    if (!recording.Retry && Phase == DictationPhase.Recording)
                        host.ShowOverlay(reconnecting ? OverlayState.Reconnecting : OverlayState.Recording);
                });
                return session;
            }
            recording.Recognition = sentences
                ? new SentenceRecognitionSession(CreateRecognition) : CreateRecognition();
            recording.Recognition.Updated += update => host.Invoke(() =>
            {
                if (!IsCurrent(recording) || Phase is DictationPhase.Idle or DictationPhase.Cancelling) return;
                if (!string.IsNullOrWhiteSpace(update.Text)) recording.Trace.Mark(AttemptStage.FirstResult);
                lastText = recording.Text = update.Text;
                recording.Confirmed = update.ConfirmedText;
                if (recording.Streaming && recording.Pump.IsCompleted)
                    recording.Pump = PumpStreamingAsync(recording, token);
            });
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(20));
            await recording.Recognition.ConnectAsync(connectTimeout.Token);
            recording.Trace.Mark(AttemptStage.Connected);
            token.ThrowIfCancellationRequested();
            if (IsCurrent(recording) && Phase == DictationPhase.Recording) host.ShowOverlay(OverlayState.Recording);
            Completion = ObserveAsync(recording, token);
            if (!IsCurrent(recording)) return;
            if (retry)
            {
                Phase = DictationPhase.Finishing;
                host.ShowOverlay(OverlayState.Retrying);
                recording.Cancellation.CancelAfter(RetryResultBudget(lastAudio!.Length));
                byte[] audio = lastAudio!;
                for (int pos = 0; pos < audio.Length; pos += 3200)
                    await recording.Frames.Writer.WriteAsync(audio.AsSpan(pos, Math.Min(3200, audio.Length - pos)).ToArray(), token);
                recording.Frames.Writer.TryComplete();
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent(recording)) await FailAsync(recording, L10n.Get(retry && Phase == DictationPhase.Finishing ? "App.ResultTimeout" : "App.ConnectionTimeout"), FailureKind.Timeout);
        }
        catch (Exception error)
        {
            if (recording.Audio?.PermissionReady.IsFaulted == true) recording.StartError ??= error;
            recording.Trace.Error(DiagnosticArea.Recognition, error);
            if (IsCurrent(recording)) await FailAsync(recording, error.Message.Replace(key, L10n.Get("App.KeyHidden")), DictationTrace.Classify(error));
        }
    }

    public Task StopForSessionInactiveAsync()
    {
        DiscardPendingActivation(ActivationReason.BridgePaused);
        return StopAsync();
    }

    public Task StopAsync()
    {
        if (active is not { ConfirmedTrigger: true, Retry: false } recording
            || Phase is not (DictationPhase.Connecting or DictationPhase.Recording)) return Task.CompletedTask;
        recording.Held = false;
        return recording.Stopping ??= StopRecordingAsync();
    }

    async Task StopRecordingAsync()
    {
        if (active is { ConfirmedTrigger: true, Retry: false } stopping && Phase is DictationPhase.Connecting or DictationPhase.Recording)
            stopping.Trace.Mark(AttemptStage.StopRequested);
        if (Phase == DictationPhase.Connecting && active is { ConfirmedTrigger: true, Retry: false } opening)
        {
            opening.StopAfterStart = true;
            await opening.Startup;
            if (!IsCurrent(opening) || opening.StartError is not null) return;
            if (Phase == DictationPhase.Connecting) Phase = DictationPhase.Recording;
        }
        if (Phase != DictationPhase.Recording || active is not { } recording) return;
        Phase = DictationPhase.Finishing;
        ClearMicrophoneWarning(recording);
        recording.Trace.Mark(AttemptStage.Stopped);
        host.ShowOverlay(OverlayState.Finishing);
        try
        {
            if (recording.Streaming) recording.Cancellation.CancelAfter(TimeSpan.FromSeconds(30));
            byte[] captured = await StopMicrophoneAsync(recording);
            recording.Trace.Mark(AttemptStage.AudioStopped);
            if (!IsCurrent(recording)) return;
            lastAudio = captured;
            await recording.Audio!.ReleaseMicrophoneAsync();
            if (!recording.Audio.MicrophoneReleased)
            {
                await FailAsync(recording, L10n.Get("App.AudioReleasePending"), FailureKind.Timeout);
                return;
            }
            if (!IsCurrent(recording)) return;
            RememberAudio(recording);
            recording.Frames.Writer.TryComplete();
            if (!recording.Streaming) Completion = ObserveAsync(recording, recording.Cancellation.Token, captured);
        }
        catch (Exception error)
        {
            recording.Trace.Error(DiagnosticArea.Microphone, error);
            if (IsCurrent(recording)) await FailAsync(recording, error is TimeoutException ? L10n.Get("App.AudioReleasePending") : error.Message, DictationTrace.Classify(error));
        }
    }

    // PCM is 16 kHz, mono, signed 16-bit. Allow real-time replay plus the normal
    // final-result budget, retaining the existing 45 seconds for clips up to 15 s.
    internal static TimeSpan RetryResultBudget(int audioBytes)
        => TimeSpan.FromSeconds(Math.Max(45, audioBytes / 32000d + 30));

    async Task ObserveAsync(Recording recording, CancellationToken token, byte[]? audio = null)
    {
        try
        {
            string text = audio is null ? await recording.Recognition!.RunAsync(new PrefixAudioReader(recording.Prefix, recording.Frames.Reader), token)
                : await host.TranscribeAsync(recording.Key, audio, recording.Trace, token);
            recording.Trace.Mark(AttemptStage.Recognized);
            if (!IsCurrent(recording)) return;
            token.ThrowIfCancellationRequested();
            bool correctionFallback = false;
            if (!recording.Streaming && recording.Polish && !string.IsNullOrWhiteSpace(text))
            {
                recording.Trace.Mark(AttemptStage.CorrectionStarted);
                recording.Correction = host.CorrectAsync(recording.Key, text, recording.Vocabulary, token);
                CorrectionResult corrected;
                try { corrected = await recording.Correction; }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                { recording.Trace.Correction = CorrectionOutcome.Cancelled; throw; }
                recording.Trace.Mark(AttemptStage.CorrectionFinished);
                if (corrected.Diagnostic is { } diagnostic) recording.Trace.Emit(diagnostic);
                recording.Trace.Correction = corrected.Outcome;
                recording.Trace.CorrectionRequestId = corrected.Diagnostic?.RequestId;
                recording.Trace.CorrectionInputTokens = corrected.InputTokens;
                recording.Trace.CorrectionOutputTokens = corrected.OutputTokens;
                if (!IsCurrent(recording) || token.IsCancellationRequested) return;
                text = corrected.Text;
                correctionFallback = corrected.Outcome != CorrectionOutcome.Success;
            }
            lastText = recording.Text = recording.Confirmed = text;
            if (recording.Streaming)
            {
                await recording.Pump;
                await PumpStreamingAsync(recording, token);
            }
            if (!IsCurrent(recording)) return;
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text)) { await FailAsync(recording, L10n.Get("App.NoSpeech"), retainRecording: false); return; }
            if (recording.HistoryId is { } id) TryHistory(recording, () => history.Complete(id, text));
            recording.Trace.Mark(AttemptStage.HistoryHandled);
            lastAudio = null;
            resultHistoryId = recording.HistoryId;
            recording.HistoryId = null;
            recording.DeliveryPending = true;
            await CleanupAsync(recording, DictationPhase.Finishing);
            if (!IsCurrent(recording)) return;
            if (recording.Audio is { Released: false })
            {
                EndInteraction(recording);
                FinishDiagnostic(recording, AttemptOutcome.Success, FailureKind.None, fallback: true);
                host.PresentResult(text, L10n.Get("App.AudioReleasePending") + recording.AudioWarning, error: true,
                    messageSource: () => L10n.Get("App.AudioReleasePending") + recording.AudioWarning, continuesPreview: true);
                return;
            }
            recording.Trace.Mark(AttemptStage.DeliveryStarted);
            bool streamingWriteAttempted = recording.Streaming && (await recording.Target!)?.MayHaveWritten == true;
            InputDelivery delivery;
            bool inputFailed = false;
            try
            {
                delivery = recording.Retry ? new(false, true, L10n.Get("App.RetryResult"), InputReason.RetryCard)
                    : recording.Streaming && !recording.Fallback ? new(true, false, "", InputReason.Streaming)
                    : streamingWriteAttempted
                        ? new(false, true, "", InputReason.StreamingFallback)
                        : await host.InsertAsync(text, () => IsCurrent(recording), recording.DeliveryCancellation.Token, recording.Trace.Emit);
            }
            catch (OperationCanceledException) when (!IsCurrent(recording)) { return; }
            catch (Exception error) { recording.Trace.Error(DiagnosticArea.Delivery, error); inputFailed = true; recording.Trace.Mark(AttemptStage.Failed); delivery = new(false, true, L10n.Get("App.InputIncomplete"), InputReason.InputException); }
            if (!IsCurrent(recording)) return;
            if (delivery.ClipboardWaitExpired)
                recording.Trace.Emit(new(DiagnosticArea.Delivery, DiagnosticCode.Failed) { Error = DiagnosticError.Timeout, Input = InputReason.ClipboardBusy });
            // Result/UI ownership ends at dispatch, before the clipboard's independent tail.
            EndInteraction(recording);
            if (delivery.Sent && delivery.Code == InputReason.PasteDispatched) recording.Trace.Mark(AttemptStage.PasteDispatched);
            if (correctionFallback) host.SetCorrectionFallback(true);
            if (delivery.ShowResult)
                host.PresentResult(text, delivery.Reason + recording.HistoryWarning + recording.AudioWarning,
                    messageSource: delivery.ClipboardWaitExpired ? () => L10n.Get("DesktopInput.ClipboardBusyCopy") + recording.HistoryWarning + recording.AudioWarning : null, continuesPreview: true);
            else if (recording.HistoryWarning.Length > 0 || recording.AudioWarningKey.Length > 0)
                host.HistoryMessage(() => (recording.HistoryWarning + recording.AudioWarning).Trim());
            if (delivery.Restoration is { } restoration) delivery = delivery with { ClipboardRestore = await restoration };
            recording.Trace.DeliveryReason = delivery.Code.ToString();
            recording.Trace.Emit(new(DiagnosticArea.Delivery, DiagnosticCode.Completed) { Input = delivery.Code,
                Accessibility = delivery.Accessibility, ClipboardRestore = delivery.ClipboardRestore,
                AccessibilityNativeStatus = delivery.NativeStatus, ControlType = delivery.ControlType, FocusFlags = delivery.FocusFlags, KeyboardFocus = delivery.KeyboardFocus,
                PasteDispatched = delivery.Sent && delivery.Code == InputReason.PasteDispatched,
                StreamingWriteAttempted = recording.Streaming ? streamingWriteAttempted : null,
                HistoryWarning = recording.HistoryWarning.Length > 0, AudioWarning = recording.AudioWarningKey.Length > 0,
                ResultPanel = delivery.ShowResult, Application = DiagnosticSafety.Identifier(delivery.Application) });
            recording.Trace.Mark(AttemptStage.DeliveryFinished);
            FinishDiagnostic(recording, AttemptOutcome.Success, inputFailed ? FailureKind.Delivery : FailureKind.None, delivery.ShowResult);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent(recording)) await FailAsync(recording, L10n.Get("App.ResultTimeout"), FailureKind.Timeout);
        }
        catch (Exception error)
        {
            recording.Trace.Error(DiagnosticArea.Recognition, error);
            if (IsCurrent(recording)) await FailAsync(recording, error.Message, DictationTrace.Classify(error));
        }
    }

    async Task PumpStreamingAsync(Recording recording, CancellationToken token)
    {
        var target = await recording.Target!;
        while (IsCurrent(recording) && !token.IsCancellationRequested
            && (recording.Text != recording.Streamed || recording.Confirmed != recording.ConfirmedStreamed))
        {
            string next = recording.Text, confirmed = recording.Confirmed;
            if (!recording.Fallback && (target is null || !await target.UpdateAsync(new(next, false, confirmed),
                () => IsCurrent(recording) && !token.IsCancellationRequested, token))) recording.Fallback = true;
            if (!IsCurrent(recording) || token.IsCancellationRequested) return;
            if (recording.Fallback) host.PresentStreaming(next);
            recording.Streamed = next;
            recording.ConfirmedStreamed = confirmed;
        }
    }

    void FinishDiagnostic(Recording recording, AttemptOutcome outcome, FailureKind failure, bool fallback = false)
    {
        if (!recording.ConfirmedTrigger || recording.Trace.Finished) return;
        recording.Trace.Finished = true;
        host.RecordDiagnostic(recording.Trace.Complete(outcome, failure, recording.HistoryWarning.Length > 0, fallback));
    }

    Task FailAsync(Recording recording, string reason, FailureKind failure = FailureKind.Other, bool retainRecording = true)
    {
        if (!IsCurrent(recording)) return Task.CompletedTask;
        return recording.Termination ??= FailRecordingAsync(recording, reason, failure, retainRecording);
    }

    async Task FailRecordingAsync(Recording recording, string reason, FailureKind failure, bool retainRecording)
    {
        recording.Trace.Mark(AttemptStage.Failed);
        Phase = DictationPhase.Cancelling;
        host.ClearProcessingHint();
        ClearMicrophoneWarning(recording);
        recording.Invalidated = true;
        recording.Audio?.Retire();
        if (recording.Audio is { } audio)
        {
            if (audio.Microphone is not null) lastAudio = audio.Seal();
        }
        if (recording.StartError is { } startError && recording.MicrophoneStarted is null)
        {
            reason = startError is TimeoutException ? L10n.Get("App.AudioReleasePending") : host.DescribeMicrophoneStartError(startError);
            retainRecording = lastAudio is { Length: > 0 };
        }
        if (retainRecording) RememberAudio(recording);
        else lastAudio = null;
        string key = recording.Key;
        if (!string.IsNullOrEmpty(key)) reason = reason.Replace(key, L10n.Get("App.KeyHidden"));
        if (recording.HistoryId is { } id)
            TryHistory(recording, () => { if (retainRecording) history.Fail(id, recording.Text, reason); else history.Delete(id); });
        recording.Trace.Mark(AttemptStage.HistoryHandled);
        resultHistoryId = retainRecording ? recording.HistoryId : null;
        await CleanupAsync(recording);
        FinishDiagnostic(recording, AttemptOutcome.Failure, failure);
        host.PresentResult(recording.Text, reason + recording.HistoryWarning + recording.AudioWarning, error: true, retry: lastAudio?.Length > 0,
            messageSource: reason == L10n.Get("App.AudioReleasePending")
                ? () => L10n.Get("App.AudioReleasePending") + recording.HistoryWarning + recording.AudioWarning : null, continuesPreview: true);
    }

    public Task CancelAsync()
    {
        DiscardPendingActivation(ActivationReason.Escape);
        if (Phase == DictationPhase.Idle || active is not { } recording) return Task.CompletedTask;
        if (!recording.ConfirmedTrigger && recording.CandidateId != 0) rejectedCandidates.Add(recording.CandidateId);
        return recording.Termination ??= CancelRecordingAsync(recording);
    }

    async Task CancelRecordingAsync(Recording recording)
    {
        recording.Trace.Mark(AttemptStage.CancelRequested);
        recording.Trace.Emit(new(DiagnosticArea.Runtime, DiagnosticCode.Cancelled));
        Phase = DictationPhase.Cancelling;
        host.ClearProcessingHint();
        cancellingForStart = recording;
        pendingHoldReleased = false;
        recording.StartRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationStarted = clock.GetTimestamp();
        ClearMicrophoneWarning(recording);
        recording.Invalidated = true;
        recording.DeliveryCancellation.Cancel();
        // HistoryId is already detached after successful recognition: cancelling a pending
        // paste keeps that completed history entry and never presents its result card.
        if (recording.Retry && !recording.DeliveryPending)
        {
            lastAudio = recording.RetryAudio;
            resultHistoryId = recording.HistoryId;
            lastText = recording.RetryEntry?.Text ?? recording.RetryText;
            if (recording.RetryEntry is { } original) TryHistory(recording, () => history.CancelRetry(original));
        }
        else if (recording.ConfirmedTrigger)
        {
            lastAudio = null;
            resultHistoryId = null;
            if (recording.HistoryId is { } id) TryHistory(recording, () => history.Delete(id));
            recording.HistoryId = null;
        }
        await CleanupAsync(recording, audioHandoff: true);
        FinishDiagnostic(recording, AttemptOutcome.Cancelled, FailureKind.Cancelled);
        bool blocked = recording.Audio is { Released: false };
        bool reportCancellation = recording.ConfirmedTrigger && !recording.Retry && !recording.DeliveryPending;
        if (reportCancellation && blocked) ShowAudioReleasePending(recording);
        else if (reportCancellation && (recording.HistoryWarning.Length > 0 || recording.AudioWarningKey.Length > 0))
            host.PresentResult("", (recording.HistoryWarning + recording.AudioWarning).Trim(), error: true);
        cancellingForStart = null;
        if (pendingHoldReleased)
        {
            pendingHoldReleased = false;
            if (!(reportCancellation && blocked)) ShowAudioReleasePending();
        }
        if (pendingStart is not { } queued) return;
        pendingStart = null;
        if (!host.CanActivate)
        {
            if (queued.Kind == ShortcutActivationKind.Pressed) rejectedCandidates.Add(queued.Id);
            ActivationEvent(queued, ActivationDisposition.Rejected, ActivationReason.BridgePaused);
        }
        else if (blocked || clock.GetElapsedTime(cancellationStarted) >= TimeSpan.FromSeconds(2))
        {
            if (queued.Kind == ShortcutActivationKind.Pressed) rejectedCandidates.Add(queued.Id);
            ActivationEvent(queued, ActivationDisposition.Expired, ActivationReason.CleanupDeadline);
            if (queued.Kind == ShortcutActivationKind.Confirmed && !(reportCancellation && blocked)) ShowAudioReleasePending();
        }
        else
        {
            ActivationEvent(queued, ActivationDisposition.Consumed, ActivationReason.AudioReleasePending);
            var next = BeginCandidate(queued.Id, queued.PressedAt, queued.Kind == ShortcutActivationKind.Confirmed);
            next.Held = queued.Held;
            if (queued.Kind == ShortcutActivationKind.Confirmed) await ConfirmAsync(next, queued.At);
        }
    }

    void EndInteraction(Recording recording)
    {
        if (!ReferenceEquals(active, recording)) return;
        if (recording.ConfirmedTrigger) { host.EnableCancel(false); host.HideOverlay(); }
        rejectedCandidates.UnionWith(stopCandidates);
        stopCandidates.Clear();
        active = null;
        Phase = DictationPhase.Idle;
        recording.DeliveryCancellation.Dispose();
        ActivityChanged?.Invoke();
    }

    async Task CleanupAsync(Recording recording, DictationPhase next = DictationPhase.Idle, bool audioHandoff = false)
    {
        recording.Trace.Mark(AttemptStage.CleanupStarted);
        Task cleanup = recording.Cleanup ??= ReleaseAsync(recording);
        Task wait = audioHandoff ? Task.WhenAny(cleanup, Task.WhenAll(recording.StartRequested!.Task, recording.Audio?.ReleasedTask ?? Task.CompletedTask)) : cleanup;
        try { await wait.WaitAsync(TimeSpan.FromSeconds(2), clock); }
        catch (TimeoutException error) { recording.Trace.Error(DiagnosticArea.Microphone, error); }
        if (audioHandoff) recording.StartRequested!.TrySetResult();
        if (audioHandoff) _ = ObserveRetiredCleanupAsync(recording, cleanup);
        if (recording.Audio is null || recording.Audio.Released) recording.Trace.Mark(AttemptStage.ResourcesReleased);
        if (!ReferenceEquals(active, recording)) return;
        if (recording.Invalidated || next == DictationPhase.Idle) EndInteraction(recording);
        else { Phase = next; ActivityChanged?.Invoke(); }
    }

    static async Task ObserveRetiredCleanupAsync(Recording recording, Task cleanup)
    {
        try { await cleanup; }
        catch (Exception error) { recording.Trace.Error(DiagnosticArea.Runtime, error); }
    }

    async Task ReleaseAsync(Recording recording)
    {
        Task audio = ReleaseAudioAsync(recording);
        try { recording.Cancellation.Cancel(); }
        catch (Exception error) { recording.Trace.Error(DiagnosticArea.Runtime, error); }
        Task recognition = ReleaseRecognitionAsync(recording);
        Task input = FinishInputAsync(recording);
        lock (recording.AudioGate) { recording.BeforeConfirmation?.Clear(); recording.Prefix = []; }
        recording.Frames.Writer.TryComplete();
        if (ReferenceEquals(active, recording) && recording.ConfirmedTrigger && recording.Streaming) host.HideResult();
        try { await Task.WhenAll(audio, recognition, input); }
        finally { recording.Cancellation.Dispose(); }
    }

    async Task ReleaseRecognitionAsync(Recording recording)
    {
        if (recording.Recognition is not { } recognition) return;
        recording.Recognition = null;
        try { await recognition.DisposeAsync(); }
        catch (Exception error) { recording.Trace.Error(DiagnosticArea.Recognition, error); }
    }

    static async Task FinishInputAsync(Recording recording)
    {
        // ObserveAsync owns correction errors. A broken target must not prevent any
        // independent resource from closing or leave Escape globally captured.
        if (recording.Correction is { } correction) await Task.WhenAny(correction);
        try { await recording.Pump; }
        catch (OperationCanceledException) { }
        catch (Exception error) { recording.Trace.Error(DiagnosticArea.Delivery, error); }
    }

    void TryHistory(Recording recording, Action save)
    {
        long started = Stopwatch.GetTimestamp();
        try { save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { recording.Trace.Error(DiagnosticArea.History, error); recording.HistoryNotice = () => L10n.Get("App.HistoryOperationFailed") + error.Message; }
        finally { recording.Trace.HistoryWaitMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
    }

    void RememberAudio(Recording recording)
    {
        if (recording.HistoryId is { } id && lastAudio is { Length: > 0 })
            TryHistory(recording, () => history.SaveAudio(id, lastAudio));
    }

    public async Task RetryLastAsync()
    {
        if (!IsIdle) return;
        try
        {
            Guid? retryId = null;
            if (resultHistoryId is { } id && history.RetentionDays != 0)
            {
                history.Prune();
                if (history.Find(id) is null) throw new InvalidOperationException(L10n.Get("App.RecordingGone"));
                if (lastAudio is not { Length: > 0 }) { await RetryHistoryAsync(id); return; }
                retryId = id;
            }
            if (lastAudio is { Length: > 0 }) await StartAsync(true, retryId);
            else host.PresentResult(lastText, L10n.Get("App.RecordingUnavailable"), error: true);
        }
        catch (Exception error) { host.PresentResult(lastText, error.Message, error: true, retry: lastAudio?.Length > 0); }
    }

    public async Task RetryHistoryAsync(Guid id)
    {
        if (!IsIdle) { host.HistoryMessage(() => L10n.Get("App.FinishRecording")); return; }
        try
        {
            history.Prune();
            var entry = history.Find(id);
            if (entry is null || !history.CanRetry(entry)) throw new InvalidOperationException(L10n.Get("App.RetryUnavailable"));
            byte[] audio = history.ReadAudio(id);
            if (audio.Length == 0) throw new InvalidDataException(L10n.Get("App.EmptyRecording"));
            resultHistoryId = id;
            lastAudio = audio;
            await StartAsync(true, id);
        }
        catch (Exception error)
        {
            host.HistoryMessage(() => error.Message);
            host.PresentResult(history.Find(id)?.Text ?? "", error.Message, error: true);
        }
    }

    public void ForgetHistoryResultIfRemoved()
    {
        if (IsIdle && resultHistoryId is { } id && history.Find(id) is null) ResetResult();
    }
}
