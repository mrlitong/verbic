using System.Diagnostics.CodeAnalysis;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;

namespace Verbic;

// Dictation orchestration as the windows see it (DictationBridge in the app, nothing in the
// previews); without one the app is always idle.
internal interface IDictationBridge
{
    bool IsIdle { get; }
    event Action? ActivityChanged;
    Task RetryHistoryAsync(Guid id);
    void ForgetHistoryResultIfRemoved();
    void ResetResult();
    Task CancelAsync();
    Task WaitForAudioReleaseAsync();
    Task WaitForClipboardReleaseAsync() => Task.CompletedTask;
    Task RestoreClipboardOnExitAsync() => WaitForClipboardReleaseAsync();
}

// The global shortcut listener: the head adapts its native one (macOS MacShortcutListener) and
// creates it with the UI thread's synchronization context, where every event is raised.
internal interface IShortcutListener : IDisposable
{
    event Action<ShortcutActivation>? Activation;
    // Escape while a recording is active (EnableCancel).
    event Action? Cancel;
    // Lifecycle and recovery reasons for hotkeys.log; never pressed keys or dictated text.
    event Action<string>? Diagnostic;
    bool IsCapturing { get; }
    // False while nothing listens (macOS: no event tap without Input Monitoring); the tray says so.
    bool Available { get; }
    bool Set(string shortcut);
    void Suspend();
    bool Resume();
    void BeginCapture(Action<string> preview, Action<ShortcutBinding?, string?> completed);
    void EndCapture();
    void EnableCancel(bool enabled);
}

internal enum PermissionState { Granted, Missing, NotDetermined }

// The system permissions the guide lists; only macOS has a probe (AppPlatform.Permissions).
internal enum AppPermission { Accessibility, InputMonitoring, Microphone }

// Permission queries never prompt; Open is reserved for an explicit button press.
internal interface IPermissionProbe
{
    PermissionState State(AppPermission permission);
    void Open(AppPermission permission);
}

// The members of the WPF client's App that its windows used (App.xaml.cs, removed in convergence
// stage 3), so the pages translated one to one. The desktop app builds one from the user's data folder; the
// offscreen previews build one from test data with in-memory services.
internal enum SettingsActivity { None, Shortcut, Microphone, Connection }

internal sealed partial class AppState
{
    public const string BailianApiKeyUrl = "https://bailian.console.aliyun.com/?tab=model#/api-key";

    IDictationBridge? dictation;
    bool transferringData;

    // clock: the system clock unless given; the offscreen previews fix it so their captures and
    // checks do not depend on when they run.
    public AppState(string folder, ThemeManager themes, Settings config, Func<DateTimeOffset>? clock = null)
    {
        Folder = folder; Themes = themes; Config = config;
        TestConnection = (key, streaming, polish, vocabulary, token) => ConnectToCloud(key, streaming, polish, vocabulary, token, value => LocalDiagnostics.Record(folder, value));
        ReadPerformance = clear => LocalDiagnostics.PerformanceAsync(folder, clear);
        Now = clock ?? (() => DateTimeOffset.Now);
        Vocabulary = new VocabularyStore(Path.Combine(folder, "dictionary.json"));
        History = new HistoryStore(Path.Combine(folder, "history"), clock) { Diagnostic = value => LocalDiagnostics.Record(Folder, value) };
    }

    // When history entries are stamped and what the pages call "today".
    public Func<bool, Task<PerformanceSnapshot>> ReadPerformance { get; set; }
    public Func<DateTimeOffset> Now { get; }
    public DateTime Today => Now().LocalDateTime.Date;

    public string Folder { get; }
    public ThemeManager Themes { get; }
    public Settings Config { get; private set; }
    public LoginStartup LoginStartup { get; set; } = new(LoginStartupPorts.Disabled);
    public VocabularyStore Vocabulary { get; }
    public HistoryStore History { get; }
    bool exiting;
    public bool Exiting { get => exiting; set { exiting = value; RaiseActivity(); } }
    // Windows is ending the session (logoff, shutdown) and the app never refuses it: dialogs that keep
    // themselves open while busy (BackupWindow) close anyway (AppExit).
    public bool EndingSession { get; set; }
    public event Action? ActivityChanged;
    // Raised after a backup restore reloaded every store.
    public event Action? DataRestored;
    // A status message for the main window (the WPF client called settings?.Message, its main window).
    public event Action<string>? Notice;
    public bool CorrectionFallback { get; private set; }
    public event Action? CorrectionNoticeChanged;
    public void SetCorrectionFallback(bool visible)
    {
        CorrectionFallback = visible;
        CorrectionNoticeChanged?.Invoke();
    }
    // Raised after the global shortcut changed (the menu-bar tooltip shows it).
    public event Action? ShortcutChanged;
    // The prepared connection's state (the WPF client's App.ConnectionState / ConnectionChanged). The app
    // mirrors RecognitionStandby here on the UI thread; previews set it directly.
    public event Action? ConnectionChanged;
    StandbyState connection = StandbyState.Unconfigured;
    public StandbyState ConnectionState
    {
        get => connection;
        set { if (connection == value) return; connection = value; ConnectionChanged?.Invoke(); }
    }
    // Only a committed key or streaming-mode change prepares the connection again.
    public Action? SettingsCommitted { get; set; }
    public event Action? SettingsChanged;
    public SettingsActivity SettingsActivity { get; private set; }
    public bool CanEditRecognition => CanChangeData && SettingsActivity is SettingsActivity.None or SettingsActivity.Microphone;

    public bool BeginSettingsActivity(SettingsActivity activity)
    {
        if (!CanChangeData || SettingsActivity != SettingsActivity.None) return false;
        SuspendShortcut(); SettingsActivity = activity; RaiseActivity(); return true;
    }

    public void EndSettingsActivity(SettingsActivity activity)
    {
        if (SettingsActivity != activity) return;
        SettingsActivity = SettingsActivity.None;
        if (!Exiting && !TransferringData) ResumeShortcut();
        RaiseActivity();
    }

    // The platform the windows present (title bar, paired texts): the head's in the app, previews and self-tests.
    public required PlatformKind Platform { get; init; }
    // The main window's icon (AppPlatform.WindowIcon); null on macOS.
    public Func<Stream>? WindowIcon { get; init; }
    // Platform services: the head's (AppPlatform) in the app, fakes in the previews and self-tests.
    public required IKeyStore Keys { get; init; }
    // Native errors reach the settings page in the user's language (the head maps them).
    public required Func<List<MicrophoneChoice>> Microphones { get; init; }
    public required Func<string?, IAudioLevelSource> LevelSource { get; init; }
    // Null: no permission summary on the settings page and no permission guide.
    public IPermissionProbe? Permissions { get; init; }
    // Opens an external URL in the user's system browser; previews and headless tests inject an in-memory recorder.
    public Action<string>? OpenExternalUrl { get; init; }
    // System animation preference so settings meters and transitions respect Reduce Motion.
    public Func<bool>? ReduceMotion { get; init; }
    public Func<Settings> LoadSettings { get; init; } = Settings.Load;
    // Saving is a user action: the platform's credential store may ask for access.
    public required Action<Settings, string?> SaveSettings { get; init; }
    public Func<TopLevel, string, Task> Copy { get; init; } = CopyToClipboard;
    // Current-mode ASR plus a fixed, non-user text probe. ASR errors and caller cancellation
    // propagate; when ASR succeeds, report whether correction is available. Previews use no network.
    public Func<string, bool, bool, IReadOnlyDictionary<string, int>, CancellationToken, Task<ConnectionCheckResult>> TestConnection { get; init; } = ConnectToCloud;
    public IShortcutListener? Hotkeys { get; set; }

    public IDictationBridge? Dictation
    {
        get => dictation;
        set
        {
            if (dictation is not null) dictation.ActivityChanged -= RaiseActivity;
            dictation = value;
            if (dictation is not null) dictation.ActivityChanged += RaiseActivity;
            RaiseActivity();
        }
    }

    public string ShortcutText => ShortcutBinding.Parse(Config.Shortcut).Label;
    public bool CanChangeData => (dictation?.IsIdle ?? true) && !transferringData;
    // Windows checks App.transferringData before starting or retrying a recording.
    public bool TransferringData => transferringData;
    public bool DataRecoveryPending => File.Exists(Path.Combine(Folder, ".restore", "pending.json"));
    public bool HasSavedKey => !string.IsNullOrEmpty(Keys.Load());
    // Reads for an explicit user action (testing the connection) may ask for access (the macOS
    // head lets the keychain prompt); every other read stays silent. Unset, it reads Keys as well.
    [AllowNull]
    public Func<string?> LoadKeyForUser { get => loadKeyForUser ?? (() => Keys.Load()); init => loadKeyForUser = value; }
    readonly Func<string?>? loadKeyForUser;

    // Startup continues without history (as the WPF client's OnStartup did with History.LoadForRecording); a restore
    // still requires a complete store (ReloadRestoredData).
    public void Load()
    {
        Vocabulary.Load();
        History.LoadForRecording();
    }

    void RaiseActivity() => ActivityChanged?.Invoke();

    public void BeginDataTransfer()
    {
        if (!CanChangeData || SettingsActivity != SettingsActivity.None) throw new InvalidOperationException(L10n.Get("App.FinishBeforeTransfer"));
        SuspendShortcut(); transferringData = true;
        RaiseActivity();
    }

    public void EndDataTransfer() { transferringData = DataRecoveryPending; if (!transferringData && !Exiting) ResumeShortcut(); RaiseActivity(); }

    public bool ReloadRestoredData()
    {
        string previousShortcut = Config.Shortcut;
        Config = LoadSettings(); UpdateMicrophoneChoices(true); Vocabulary.Load(); History.Load();
        Themes.Apply(Config.Theme);
        L10n.SetLanguage(Config.Language);
        dictation?.ResetResult();
        bool shortcutReady = UpdateShortcut(Config.Shortcut);
        if (!shortcutReady)
        {
            Config.Shortcut = previousShortcut;
            SaveSettings(Config, null);
        }
        DataRestored?.Invoke();
        return shortcutReady;
    }

    public void SuspendShortcut() => Hotkeys?.Suspend();
    public void EndShortcutCapture() => Hotkeys?.EndCapture();
    public void BeginShortcutCapture(Action<string> preview, Action<ShortcutBinding?, string?> completed) => Hotkeys?.BeginCapture(preview, completed);
    public void ResumeShortcut()
    {
        if (Hotkeys is not null && !Hotkeys.Resume()) Notice?.Invoke(L10n.Get("App.ShortcutOccupiedSettings"));
    }

    public void CommitSettings(Settings candidate, Action save, bool keyChanged = false)
    {
        var previous = Config;
        try { if (keyChanged) CredentialRevision.Save(Folder, save); else save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { LocalDiagnostics.Record(Folder, DiagnosticEvent.FailureEvent(DiagnosticArea.Settings, error)); throw; }
        Config = candidate;
        UpdateMicrophoneChoices(true);
        if (previous.Theme != candidate.Theme) Themes.Apply(candidate.Theme);
        if (previous.Language != candidate.Language) L10n.SetLanguage(candidate.Language);
        SettingsChanged?.Invoke();
        if (keyChanged || previous.StreamingOutput != candidate.StreamingOutput) SettingsCommitted?.Invoke();
    }

    public void SavePreference(Settings candidate)
    {
        bool recognition = candidate.StreamingOutput != Config.StreamingOutput || candidate.Polish != Config.Polish
            || candidate.ContextEnhancement != Config.ContextEnhancement || candidate.MicrophoneId != Config.MicrophoneId
            || candidate.LowerOtherAudio != Config.LowerOtherAudio || candidate.RecordingSounds != Config.RecordingSounds;
        if (recognition && !CanEditRecognition) throw new InvalidOperationException(L10n.Get("App.FinishRecording"));
        CommitSettings(candidate, () => SaveSettings(candidate, null));
    }

    public bool SaveShortcut(string shortcut)
    {
        if (!CanChangeData) return false;
        var previous = Config;
        if (Hotkeys is not null && !Hotkeys.Set(shortcut)) { Hotkeys.Set(previous.Shortcut); return false; }
        var candidate = previous with { Shortcut = shortcut };
        try { CommitSettings(candidate, () => SaveSettings(candidate, null)); }
        catch
        {
            if (Hotkeys is not null && !Hotkeys.Set(previous.Shortcut)) Notice?.Invoke(L10n.Get("App.ShortcutOccupiedSettings"));
            throw;
        }
        ShortcutChanged?.Invoke();
        return true;
    }

    public bool UpdateShortcut(string shortcut)
    {
        if (Hotkeys is not null && !Hotkeys.Set(shortcut)) { Hotkeys.Set(Config.Shortcut); return false; }
        Config = Config with { Shortcut = shortcut };
        ShortcutChanged?.Invoke();
        return true;
    }

    public Task RetryHistoryAsync(Guid id) => !transferringData && dictation is not null ? dictation.RetryHistoryAsync(id) : Task.CompletedTask;
    public void ForgetHistoryResultIfRemoved() => dictation?.ForgetHistoryResultIfRemoved();

    public bool OpenHttpsUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        OpenExternalUrl?.Invoke(uri.AbsoluteUri);
        return true;
    }

    public void OpenBailianApiKeyConsole() => OpenHttpsUrl(BailianApiKeyUrl);

    internal static Task<ConnectionCheckResult> ConnectToCloud(string key, bool streaming, bool polish, IReadOnlyDictionary<string, int> vocabulary, CancellationToken cancellation)
        => ConnectToCloud(key, streaming, polish, vocabulary, cancellation, null);
    static Task<ConnectionCheckResult> ConnectToCloud(string key, bool streaming, bool polish, IReadOnlyDictionary<string, int> vocabulary, CancellationToken cancellation,
        Action<DiagnosticEvent>? diagnostic)
    {
        var trace = new DictationTrace(streaming, false) { Sink = diagnostic };
        trace.Emit(new(DiagnosticArea.Connection, DiagnosticCode.Started) { Streaming = streaming });
        async Task Recognize(CancellationToken token)
        {
            if (!streaming)
                await new BatchRecognition(key, vocabulary, []).TranscribeAsync(new byte[32000], trace, token);
            else
            {
                await using var session = new DashScopeSession(key, polish, vocabulary);
                session.AttachTrace(trace);
                await session.ConnectAsync(token);
            }
        }
        return ConnectionCheck.RunAsync(Recognize, async token =>
        {
            var result = await new TranscriptCorrection(key).CorrectAsync("Connection test.", [], token);
            if (result.Diagnostic is { } value) trace.Emit(value);
            return result;
        }, cancellation);
    }

    static async Task CopyToClipboard(TopLevel top, string text)
    {
        if (top.Clipboard is not { } clipboard) throw new InvalidOperationException(L10n.Get("MainWindow.ClipboardBusy"));
        await clipboard.SetTextAsync(text);
    }
}
