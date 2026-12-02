using Avalonia.Threading;

namespace Verbic;

// The platform effects DictationHost delegates. The app fills them from the head's AppPlatform
// (Desktop); the dictation self-tests substitute simulated devices, recognition and input.
internal sealed record DictationPorts
{
    public Func<Task> AuthorizeMicrophone { get; init; } = () => Task.CompletedTask;
    public required Func<string?, IAudioRecording> Microphone { get; init; }
    public Func<Exception, string?, string> MicrophoneStartMessage { get; init; } = MicrophoneStartError.Describe;
    public Func<bool> CanPreOpenMicrophone { get; init; } = () => true;
    public Func<Action, Task> StartMicrophone { get; init; } = start => Task.Run(start);
    public Func<RecordingSound, bool> PlayRecordingSound { get; init; } = _ => false;
    public Func<Task<IDisposable?>> StartAudioDucking { get; init; } = () => Task.FromResult<IDisposable?>(null);
    public required Func<string, IRecognitionSession> Recognition { get; init; }
    public required Func<string, byte[], DictationTrace, CancellationToken, Task<string>> Transcribe { get; init; }
    public required Func<string, string, IReadOnlyList<string>, CancellationToken, Task<CorrectionResult>> Correct { get; init; }
    public required Func<string, Func<bool>, int[], CancellationToken, Action<DiagnosticEvent>, Task<InputDelivery>> Insert { get; init; }
    // Windows: the focused field takes the transcript while it is spoken; null shows it in the card.
    public required Func<Task<IStreamingInput?>> CaptureStreamingTarget { get; init; }
    public required Action<bool> EnableCancel { get; init; }
    public required Action ConfigureKey { get; init; }
    public required Action<Func<string>> HistoryMessage { get; init; }
    // Windows: the prepared connection failed, so recording starts while it reconnects.
    public required Func<bool> Reconnecting { get; init; }
    public required Action<AttemptSummary> RecordDiagnostic { get; init; }
    public Action<ReadyFailureDiagnostic> RecordReadyFailure { get; init; } = _ => { };

    public static DictationPorts Desktop(AppState app, AppPlatform platform, IShortcutListener shortcuts,
        RecognitionStandby standby, Action configureKey, Action<Func<string>> historyMessage) => new()
    {
        Reconnecting = () => standby.State == StandbyState.Failed,
        RecordDiagnostic = Diagnostics(app),
        RecordReadyFailure = diagnostic => _ = LocalDiagnostics.WriteReadyFailureAsync(app.Folder, diagnostic),
        Microphone = platform.Microphone,
        AuthorizeMicrophone = platform.AuthorizeMicrophone,
        MicrophoneStartMessage = platform.MicrophoneStartMessage,
        PlayRecordingSound = platform.PlayRecordingSound,
        StartAudioDucking = () => app.Config.LowerOtherAudio
            ? AudioDucking.StartAsync(platform.OutputVolume) : Task.FromResult<IDisposable?>(null),
        CanPreOpenMicrophone = () => platform.Permissions is null || platform.Permissions.State(AppPermission.Microphone) == PermissionState.Granted,
        Recognition = key => DashScope(app, key, standby),
        Transcribe = (key, audio, trace, token) => new BatchRecognition(key, app.Vocabulary.Snapshot(),
            app.History.RecognitionContext(app.Config.ContextEnhancement)).TranscribeAsync(audio, trace, token),
        Correct = (key, text, vocabulary, token) => new TranscriptCorrection(key).CorrectAsync(text, vocabulary, token),
        Insert = platform.Insert,
        CaptureStreamingTarget = platform.CaptureStreamingTarget,
        EnableCancel = shortcuts.EnableCancel,
        ConfigureKey = configureKey,
        HistoryMessage = historyMessage,
    };

    // dictation.jsonl in the app's data folder: Settings.Folder in the app (%LOCALAPPDATA%\Verbic on
    // Windows, ~/Library/Application Support/Verbic on macOS), isolated in tests. The file is bounded
    // and holds only timings, generated IDs, counts and closed categories. The app does not wait for
    // the background write; the self-test fixtures wait for WriteDiagnostic before removing their folder.
    public static Action<AttemptSummary> Diagnostics(AppState app) => summary => _ = WriteDiagnostic(app, summary);
    internal static Task WriteDiagnostic(AppState app, AttemptSummary summary) => LocalDiagnostics.WriteAsync(app.Folder, summary);

    // As the WPF WindowsDictationHost.CreateRecognition did: take the prepared connection when it
    // matches the key, then start preparing the next one.
    public static IRecognitionSession DashScope(AppState app, string key, RecognitionStandby? standby)
    {
        var recognition = new DashScopeSession(key, app.Config.Polish, app.Vocabulary.Snapshot(),
            app.History.RecognitionContext(app.Config.ContextEnhancement));
        if (standby is not null)
        {
            standby.TryTake(key, recognition);
            _ = standby.EnsureAsync(key);
        }
        return recognition;
    }
}

// Both heads' dictation host; translated member for member from the WPF client's
// WindowsDictationHost.cs (removed in convergence stage 3).
internal sealed class DictationHost(AppState app, Overlay overlay, ResultWindow result, DictationPorts ports) : IDictationHost
{
    // Kept so the card shows the transcript while it is spoken (CaptureStreamingTargetAsync).
    public bool CanActivate => !app.Exiting && !app.TransferringData && app.SettingsActivity == SettingsActivity.None;
    public bool StreamingOutput => app.Config.StreamingOutput;
    public bool Polish => app.Config.Polish;
    public bool ContextEnhancement => app.Config.ContextEnhancement;
    public Guid? CredentialRevision => Verbic.CredentialRevision.Read(app.Folder);
    public IReadOnlyList<string> CorrectionVocabulary => app.Vocabulary.Words;
    public void SetCorrectionFallback(bool visible) => app.SetCorrectionFallback(visible);
    public bool Reconnecting => ports.Reconnecting();
    public string? LoadKey() => app.Keys.Load();
    public bool CanPreOpenMicrophone => ports.CanPreOpenMicrophone();
    public Task AuthorizeMicrophoneAsync() => ports.AuthorizeMicrophone();
    public Task StartMicrophoneAsync(Action start) => ports.StartMicrophone(start);
    public bool RecordingSounds => app.Config.RecordingSounds;
    public bool PlayRecordingSound(RecordingSound sound) => ports.PlayRecordingSound(sound);
    public Task<IDisposable?> StartAudioDuckingAsync() => ports.StartAudioDucking();
    public IAudioRecording CreateMicrophone() => ports.Microphone(app.Config.MicrophoneId);
    public string DescribeMicrophoneStartError(Exception error) => ports.MicrophoneStartMessage(error, app.Config.MicrophoneId);
    public IRecognitionSession CreateRecognition(string key) => ports.Recognition(key);
    public Task<string> TranscribeAsync(string key, byte[] audio, DictationTrace trace, CancellationToken token)
        => ports.Transcribe(key, audio, trace, token);
    public Task<CorrectionResult> CorrectAsync(string key, string text, IReadOnlyList<string> vocabulary, CancellationToken token)
        => ports.Correct(key, text, vocabulary, token);
    // A null target previews the transcript; completion attempts one paste.
    public Task<IStreamingInput?> CaptureStreamingTargetAsync() => ports.CaptureStreamingTarget();
    public Task<InputDelivery> InsertAsync(string text, Func<bool> active, CancellationToken token, Action<DiagnosticEvent> report)
        => ports.Insert(text, active, ShortcutBinding.Parse(app.Config.Shortcut).Keys, token, report);
    public void Invoke(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action(); else Dispatcher.UIThread.Invoke(action);
    }
    public void Post(Action action) => Dispatcher.UIThread.Post(action);
    public void EnableCancel(bool enabled) => ports.EnableCancel(enabled);
    public void ShowOverlay(OverlayState state) => overlay.Present(state);
    public void HideOverlay() => overlay.Retire();
    public void ShowProcessingHint() => overlay.ShowProcessingHint();
    public void ClearProcessingHint() => overlay.ClearProcessingHint();
    public void Meter(float level) => overlay.Meter(level);
    public void SetMicrophoneWarning(bool visible) => overlay.SetMicrophoneWarning(visible);
    public void ResetResult() => result.ResetForRecording();
    public void HideResult() => result.Retire();
    public void PresentResult(string text, string message, bool error = false, bool retry = false, Func<string>? messageSource = null, bool continuesPreview = false)
    { if (!app.Exiting) result.Present(text, message, error, retry, messageSource, continuesPreview); }
    public void PresentStreaming(string text) => result.PresentStreaming(text);
    public void ConfigureKey() => ports.ConfigureKey();
    public void HistoryMessage(Func<string> message) { if (!app.Exiting) ports.HistoryMessage(message); }
    public void RecordReadyFailure(int phase, Exception error)
        => ports.RecordReadyFailure(ReadyFailureDiagnostic.From(phase, error));
    public void RecordEvent(DiagnosticEvent value) => LocalDiagnostics.Record(app.Folder, value);
    public void RecordDiagnostic(AttemptSummary summary) => ports.RecordDiagnostic(summary);
}

// The controller and the window events around it, shared by the app and the self-tests (the WPF
// client's App.OnStartup wired the same handlers).
internal sealed class DictationBridge : IDictationBridge
{
    readonly AppState app;
    readonly DispatcherTimer microphoneTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    public DictationController Controller { get; }

    public DictationBridge(AppState app, Overlay overlay, ResultWindow result, DictationPorts ports)
    {
        this.app = app;
        result.FollowWith(overlay);
        Controller = new DictationController(app.History, new DictationHost(app, overlay, result, ports));
        // Opening is asynchronous. Recording restarts the checks if a connecting tick ran
        // before the device was ready; no candidate starts a visible warning.
        Controller.ActivityChanged += () =>
        {
            if (Controller.Phase is DictationPhase.Connecting or DictationPhase.Recording) microphoneTimer.Start();
            else microphoneTimer.Stop();
        };
        microphoneTimer.Tick += (_, _) => { if (!Controller.CheckMicrophone()) microphoneTimer.Stop(); };
        overlay.Closed += (_, _) => microphoneTimer.Stop();
        overlay.FinishRequested += async () => await Controller.StopAsync();
        overlay.CancelRequested += async () => await Controller.CancelAsync();
        result.RetryRequested += async () => { if (!app.TransferringData && app.SettingsActivity == SettingsActivity.None) await Controller.RetryLastAsync(); };
        app.History.Changed += Controller.ForgetHistoryResultIfRemoved;
        app.ActivityChanged += () =>
        {
            if (app.Exiting || app.TransferringData || app.SettingsActivity != SettingsActivity.None)
                Controller.DiscardPendingActivation(ActivationReason.BridgePaused);
        };
    }

    // The global shortcut: Toggle starts or finishes, Cancel (Escape while active) cancels.
    public Task ActivateAsync(ShortcutActivation activation) => Controller.ActivateAsync(activation);
    public Task ToggleAsync() => Controller.ToggleAsync();
    public Task CancelAsync() => Controller.CancelAsync();
    public Task WaitForAudioReleaseAsync() => Controller.WaitForAudioReleaseAsync();
    public Task WaitForClipboardReleaseAsync() => ClipboardDeliveryGate.Shared.Pending;
    public Task RestoreClipboardOnExitAsync() => ClipboardDeliveryGate.Shared.BeginExitAsync();

    public bool HasVolatileRetry => Controller.HasVolatileRetry;
    public bool IsIdle => Controller.IsIdle;
    public event Action? ActivityChanged
    {
        add => Controller.ActivityChanged += value;
        remove => Controller.ActivityChanged -= value;
    }
    public Task RetryHistoryAsync(Guid id) => app.TransferringData || app.SettingsActivity != SettingsActivity.None ? Task.CompletedTask : Controller.RetryHistoryAsync(id);
    public void ForgetHistoryResultIfRemoved() => Controller.ForgetHistoryResultIfRemoved();
    public void ResetResult() => Controller.ResetResult();
}
