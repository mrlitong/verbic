using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace Verbic;

// Startup and composition follow desktop/Verbic/App.xaml.cs (OnStartup, tray actions, timers,
// exit); the dictation flow itself is Core's DictationController behind DictationHost. The
// platform head supplies its ports (AppPlatform) when it builds the app.
public partial class App : Application
{
    readonly AppPlatform? platform;
    internal ThemeManager Themes { get; private set; } = null!;
    internal AppState? State { get; private set; }
    TrayMenu? tray;
    MainWindow? main;
    Overlay? overlay;
    ResultWindow? result;
    IShortcutListener? hotkeys;
    DictationBridge? dictation;
    AppExit? exit;
    SoftwareUpdates? updates;
    IDisposable? showRequests;
    MicrophoneRefreshSubscription? microphoneRefresh;
    bool shortcutReady = true, cleanedUp;
    readonly DispatcherTimer historyTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    readonly DispatcherTimer standbyTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    // The listener can become available later (macOS retries every 2 s until Input Monitoring is
    // granted); the tooltip follows.
    readonly DispatcherTimer trayTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly RecognitionStandby standby = new();

    // Headless previews and self-tests: no platform and no desktop lifetime.
    public App() { }
    internal App(AppPlatform platform) => this.platform = platform;

    public override void Initialize()
    {
        UiFonts.PrimeWeights();
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Themes = new ThemeManager(this, platform?.SystemIsDark);
        // Headless previews and self-tests have no lifetime: no settings, tray or desktop windows.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) _ = StartWhenReady(desktop);
        base.OnFrameworkInitializationCompleted();
    }

    Task StartWhenReady(IClassicDesktopStyleApplicationLifetime desktop) => DispatchLaunch(
        platform?.BackgroundLaunch, desktop.Args?.Contains("--tray") == true,
        background => Start(desktop, background), platform?.SecondaryLaunch, () => desktop.Shutdown());

    // Also exercised headlessly: nothing that can show a window runs before the launch event.
    internal static async Task DispatchLaunch(Task<bool>? launch, bool trayOnly, Action<bool> start, Action? secondary, Action exit)
    {
        bool background = launch is not null && await launch;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            bool quiet = background || trayOnly;
            if (secondary is not null)
            {
                if (!quiet) secondary();
                exit();
            }
            else start(quiet);
        });
    }

    async void Start(IClassicDesktopStyleApplicationLifetime desktop, bool trayOnly)
    {
        // A desktop lifetime comes only from a head, which always passes its ports.
        var platform = this.platform ?? throw new InvalidOperationException("A desktop lifetime needs the platform head's ports: build the app with new App(AppPlatform).");
        // The launch intent is known before any window, permission guide or failure card can show.
        desktop.Exit += (_, _) => Cleanup();
        try
        {
            BackupStore.RecoverInterruptedRestore(Settings.Folder);
            var config = Settings.Load();
            L10n.SetLanguage(config.Language);
            Themes.Apply(config.Theme);
            Directory.CreateDirectory(Settings.Folder);
            var state = State = new AppState(Settings.Folder, Themes, config)
            {
                LoginStartup = new LoginStartup(platform.LoginStartup),
                Platform = platform.Kind, WindowIcon = platform.WindowIcon, Keys = platform.Keys, LoadKeyForUser = platform.LoadKeyForUser, Microphones = platform.Microphones,
                LevelSource = platform.LevelSource, SaveSettings = platform.SaveSettings, Permissions = platform.Permissions, OpenExternalUrl = platform.OpenExternalUrl,
                ReduceMotion = platform.Floating.ReduceMotion,
            };
            if (ReleaseUpdate.Stable && platform.Updates is { } port)
            {
                if (SoftwareUpdates.InstallerRunning()) { desktop.Shutdown(); return; }
                updates = new SoftwareUpdates(state, port, () => desktop.Shutdown());
                bool applied = await updates.ApplyAtLaunch(trayOnly);
                if (applied || cleanedUp) return;
            }
            state.Load();
            microphoneRefresh = new(state, platform.WatchMicrophones);
            overlay = new Overlay(platform.Floating); result = new ResultWindow(platform.Floating);
            // Created hidden, as on Windows, so history messages have a page before it opens.
            var window = main = new MainWindow(state);
            // Windows App: ConnectionChanged for the home page, and a connection line in the local
            // diagnostics once a preparation settles. Changes are raised on the caller's thread.
            standby.Diagnostic = value => LocalDiagnostics.Record(state.Folder, value);
            standby.Changed += () =>
            {
                if (!state.Config.StreamingOutput) return;
                var connection = standby.State;
                if (connection is StandbyState.Failed or StandbyState.Available)
                    _ = LocalDiagnostics.WriteConnectionAsync(state.Folder, connection);
                if (Dispatcher.UIThread.CheckAccess()) state.ConnectionState = connection;
                else Dispatcher.UIThread.Post(() => { if (state.Config.StreamingOutput) state.ConnectionState = standby.State; });
            };
            var shortcuts = hotkeys = platform.Shortcuts(SynchronizationContext.Current);
            shortcuts.Diagnostic += WriteShortcutDiagnostic;
            var ports = DictationPorts.Desktop(state, platform, shortcuts, standby, ConfigureKey, window.HistoryMessage);
            var controller = dictation = new DictationBridge(state, overlay, result, ports);
            // Both listeners already deliver in order on the supplied UI context.
            shortcuts.Activation += async activation => await controller.ActivateAsync(activation);
            shortcuts.SessionInactive += async () => await controller.Controller.StopForSessionInactiveAsync();
            shortcuts.Cancel += async () => await controller.CancelAsync();
            shortcutReady = shortcuts.Set(config.Shortcut);
            state.Hotkeys = shortcuts;
            state.Dictation = controller;
            state.ShortcutChanged += () => { shortcutReady = true; tray?.RefreshToolTip(); };
            // The menu follows the state's changes for "last result" (the Win32 tray menu is not refreshed as it opens).
            var menu = tray = new TrayMenu(this, platform.TrayIcon, () => controller.Controller.CanShowLastResult, TrayToolTip, state);
            menu.ActionRequested += action => RunTrayAction(desktop, action);
            // Windows: a left click on the icon opens the main window as it is (WPF OpenSettings).
            menu.OpenRequested += ShowMain;
            // macOS waits for a recording or a transfer before a quit, logout or shutdown; Windows, as the
            // WPF client, never refuses the end of the session (AppExit).
            exit = new AppExit(desktop, state, controller, historyTimer.Stop, refuseSessionEnd: platform.Kind == PlatformKind.MacOS);
            // A second launch (the head's Program) and a reopen from Finder or Launchpad show the main window.
            showRequests = platform.ShowRequests(SynchronizationContext.Current, ShowMain);
            if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
                activatable.Activated += (_, e) =>
                {
                    if (e.Kind == ActivationKind.Reopen && platform.ReopenIsBackground?.Invoke() != true) ShowMain();
                    if (e.Kind == ActivationKind.Background) _ = state.LoginStartup.RefreshAsync();
                };
            // A committed settings change prepares the connection again (Windows CommitSettings).
            async Task PrepareConnection()
            {
                string? key = state.Keys.Load();
                if (state.Config.StreamingOutput)
                {
                    await standby.EnsureAsync(key);
                    if (state.Config.StreamingOutput) state.ConnectionState = standby.State;
                }
                else
                {
                    await standby.EnsureAsync(null);
                    state.ConnectionState = string.IsNullOrWhiteSpace(key) ? StandbyState.Unconfigured : StandbyState.Configured;
                }
            }
            state.SettingsCommitted = () => _ = PrepareConnection();
            state.DataRestored += () => _ = PrepareConnection();
            historyTimer.Tick += (_, _) =>
            {
                if (!state.CanChangeData || !state.History.IsAvailable) return;
                try { state.History.Prune(); }
                catch (Exception error) { window.HistoryMessage(L10n.Get("App.HistoryCleanupFailed") + error.Message); }
            };
            historyTimer.Start();
            standbyTimer.Tick += async (_, _) => await PrepareConnection();
            standbyTimer.Start();
            trayTimer.Tick += (_, _) =>
            {
                menu.RefreshToolTip();
                if (window.IsVisible && state.Permissions is not null)
                {
                    window.TranscriptionPage.RefreshState();
                    if (window.SelectedPage == MainPage.Settings) window.SettingsPage.RefreshPermissions();
                }
            };
            trayTimer.Start();
            updates?.Configure();
            HostedUpdateDiagnostics.Attach(desktop.Args, state, window, () => _ = ExitAsync(desktop));
            _ = PrepareConnection();
            if (!trayOnly)
            {
                OpenMain().ShowTranscription();
                if (state.Permissions is { } permissions && PermissionWindow.AnyMissing(permissions)) _ = main!.ShowOwnedDialog(new PermissionWindow(permissions));
                if (!shortcutReady) window.Message(L10n.Get("App.ShortcutOccupiedSave"));
            }
        }
        catch (Exception error)
        {
            LogStartupFailure(error, Settings.Folder);
            Cleanup();
            ShowStartupFailure(error, trayOnly, () => new ResultWindow(platform.Floating), desktop.Shutdown);
        }
    }

    // The safe event is exportable; legacy raw exception logs are never read or exported.
    internal static void LogStartupFailure(Exception error, string folder)
        => LocalDiagnostics.Record(folder, DiagnosticEvent.FailureEvent(DiagnosticArea.Runtime, error));

    // The old Windows client logged with --tray and otherwise showed a message box; both heads now
    // show the result card (decision 7), the only notice window, and quit once it is dismissed.
    // With --tray nothing is shown and the app quits.
    internal static ResultWindow? ShowStartupFailure(Exception error, bool trayOnly, Func<ResultWindow> card, Action<int> shutdown)
    {
        if (trayOnly) { Dispatcher.UIThread.Post(() => shutdown(1)); return null; }
        var window = card();
        window.PersistentError = true;
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Visual.IsVisibleProperty && e.NewValue is false) shutdown(1);
        };
        window.Present("", L10n.Get("App.StartupFailed") + Environment.NewLine + error.Message, error: true);
        return window;
    }

    string TrayToolTip()
    {
        if (hotkeys is null || State is null) return L10n.Get("MainWindow.Title");
        // Nothing listens (macOS: Input Monitoring is missing or the event tap was refused).
        if (!hotkeys.Available) return L10n.Get("Mac.ShortcutUnavailableTray");
        return shortcutReady ? L10n.Get("App.TrayTitle") + State.ShortcutText : L10n.Get("App.ShortcutOccupiedTray");
    }

    // The main window with the message, as the WPF client did (app.OpenSettings() and the main window's message).
    void ConfigureKey() => OpenMain().ShowKeySettings();

    async void RunTrayAction(IClassicDesktopStyleApplicationLifetime desktop, TrayAction action)
    {
        switch (action)
        {
            case TrayAction.Home: OpenMain().ShowTranscription(); break;
            case TrayAction.Dictionary: OpenMain().ShowDictionary(); break;
            case TrayAction.Settings: OpenMain().ShowSettings(); break;
            case TrayAction.Help: OpenMain().ShowHelp(); break;
            case TrayAction.LastResult: dictation?.Controller.ShowLastResult(); break;
            case TrayAction.Exit: await ExitAsync(desktop); break;
        }
    }

    async Task ExitAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (exit is not null) await exit.ExitAsync();
        else desktop.Shutdown();
    }

    // As the WPF client's OnExit did: stop timers, drop the prepared connection, release the tray and hotkeys.
    void Cleanup()
    {
        if (cleanedUp) return;
        cleanedUp = true;
        updates?.Dispose();
        historyTimer.Stop(); standbyTimer.Stop(); trayTimer.Stop();
        standby.Dispose();
        Themes.Dispose();
        showRequests?.Dispose();
        exit?.Dispose();
        microphoneRefresh?.Dispose();
        tray?.Dispose();
        hotkeys?.Dispose();
    }

    void ShowMain() { if (State is { Exiting: false }) OpenMain(); }

    MainWindow OpenMain()
    {
        main ??= new MainWindow(State!);
        // Windows: the first show is centred on the display under the pointer, as WPF CenterScreen.
        if (platform?.Kind == PlatformKind.Windows && !main.Placed) main.PlaceOnDisplayAt(platform.Floating.Pointer());
        main.Show();
        main.Reveal();
        main.Activate();
        return main;
    }

    static void WriteShortcutDiagnostic(string message)
    {
        // The native listeners expose lifecycle strings. Export only a closed classification;
        // arbitrary listener data never enters the structured log.
        LocalDiagnostics.Record(Settings.Folder, ShortcutDiagnostics.Parse(message));
    }

}

// Tray Exit and system quit requests are refused during backup or restore transfers.
// Tray Exit and shutdown requests that defer to cleanup share its five-second budget.
// Cancelling a retry restores its original failed entry and audio for another attempt;
// cancelling a first recording deletes its entry and audio.
// The main window hides only when the user closes it (MainWindow), so an accepted request
// closes every window and TryShutdown succeeds.
// Without refuseSessionEnd (Windows, as the WPF client) a system request is never refused: the
// app starts cancelling a recording, marks the session as ending so a busy backup dialog closes,
// and lets Windows end the session. Retry restoration runs before asynchronous cleanup;
// first-recording cancellation removes its entry and audio. An export leaves at most a temporary
// file beside its target, and an interrupted restore is rolled back by RecoverInterruptedRestore.
internal sealed class AppExit : IDisposable
{
    readonly IClassicDesktopStyleApplicationLifetime desktop;
    readonly AppState state;
    readonly IDictationBridge? dictation;
    readonly Func<Task> cancel;
    readonly Action stopping, shutdown;
    readonly bool refuseSessionEnd;
    readonly TimeProvider clock;
    bool exiting;

    // shutdown replaces desktop.Shutdown() in the self-test, whose dispatcher must keep running.
    public AppExit(IClassicDesktopStyleApplicationLifetime desktop, AppState state, IDictationBridge? dictation, Action stopping, Action? shutdown = null,
        bool refuseSessionEnd = true, TimeProvider? timeProvider = null)
    {
        clock = timeProvider ?? TimeProvider.System;
        this.desktop = desktop; this.state = state; this.dictation = dictation; this.stopping = stopping; this.refuseSessionEnd = refuseSessionEnd;
        cancel = dictation is null ? () => Task.CompletedTask : dictation.CancelAsync;
        this.shutdown = shutdown ?? (() => desktop.Shutdown());
        desktop.ShutdownRequested += OnShutdownRequested;
    }

    bool Refused => state.TransferringData && !state.DataRecoveryPending;

    public async Task ExitAsync()
    {
        if (exiting || Refused) return;
        Begin();
        try { await CancelAndReleaseAsync().WaitAsync(TimeSpan.FromSeconds(5), clock); }
        catch (TimeoutException error) { LocalDiagnostics.Record(state.Folder, DiagnosticEvent.FailureEvent(DiagnosticArea.Runtime, error)); }
        finally { shutdown(); }
    }

    async Task CancelAndReleaseAsync()
    {
        try
        {
            Task clipboard = dictation?.RestoreClipboardOnExitAsync() ?? Task.CompletedTask;
            try { await cancel(); }
            finally { if (dictation is not null) await Task.WhenAll(dictation.WaitForAudioReleaseAsync(), clipboard); }
        }
        catch (Exception error)
        {
            // This task can outlive the five-second UI wait. Observe a late failure
            // here as well, without showing a result card during exit.
            LocalDiagnostics.Record(state.Folder, DiagnosticEvent.FailureEvent(DiagnosticArea.Runtime, error));
        }
    }

    void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (!refuseSessionEnd)
        {
            if (exiting) return;
            state.EndingSession = true;
            Begin();
            if (dictation is { IsIdle: false }) _ = cancel();
            return;
        }
        // Cancelling a recording is asynchronous: the request is declined and the exit it
        // starts shares the tray exit deadline, including when release never returns.
        if (exiting || Refused) { e.Cancel = true; return; }
        if (dictation is not null && (!dictation.IsIdle || !dictation.WaitForAudioReleaseAsync().IsCompleted || !dictation.WaitForClipboardReleaseAsync().IsCompleted))
        { e.Cancel = true; _ = ExitAsync(); return; }
        Begin();
    }

    void Begin() { exiting = true; state.Exiting = true; stopping(); }

    public void Dispose() => desktop.ShutdownRequested -= OnShutdownRequested;
}
