using System.ComponentModel;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
namespace Verbic;

public partial class SettingsView : UserControl, IDisposable
{
    internal const int MeterSegmentCount = 20;
    const float MeterFloorDb = -54f;

    sealed class ObservedLevelSource : IAudioLevelSource
    {
        readonly IAudioLevelSource inner;
        readonly Action<float> onSample;
        public event Action<float>? Level;
        public event Action<Exception>? Failed;
        public ObservedLevelSource(IAudioLevelSource inner, Action<float> observe)
        {
            this.inner = inner;
            onSample = value => { observe(value); Level?.Invoke(value); };
            inner.Level += onSample;
            inner.Failed += OnFailed;
        }
        void OnFailed(Exception error) => Failed?.Invoke(error);
        public void EmitPreviewSample(float value) => onSample(value);
        public void Start() => inner.Start();
        public void Dispose()
        {
            inner.Level -= onSample;
            inner.Failed -= OnFailed;
            inner.Dispose();
        }
    }

    AppState app = null!;
    MicrophoneTestSession microphoneTest = null!;
    ObservedLevelSource? activeSource;
    readonly Border[] meterSegments = new Border[MeterSegmentCount];
    readonly SolidColorBrush[] meterLitBrushes = new SolidColorBrush[MeterSegmentCount];
    readonly DispatcherTimer meter = new() { Interval = TimeSpan.FromMilliseconds(50) };
    readonly Dictionary<TextBlock, Func<string>> errors = new();
    CancellationTokenSource? connection;
    bool refreshing, capturing, active, disposed, startingMicrophone, cancellingKeyEdit, previewHoldMeter;
    bool hasSavedKey;
    int meterGeneration;
    float latestRms, displayDb = MeterFloorDb;
    DateTimeOffset lastRmsAt;
    internal enum DiagnosticExportState { None, Exporting, Complete, Incomplete, Failed }
    DiagnosticExportState diagnosticStatus;
    internal DiagnosticExportState DiagnosticStatus => diagnosticStatus;
    bool choosingDiagnosticFile;
    Func<string>? feedback;

    public SettingsView()
    {
        InitializeComponent();
        for (int i = 0; i < MeterSegmentCount; i++)
        {
            meterLitBrushes[i] = new SolidColorBrush();
            meterSegments[i] = new Border
            {
                Width = 9, Height = 14, CornerRadius = new CornerRadius(2.5),
                VerticalAlignment = VerticalAlignment.Center,
            };
            MicrophoneMeterLeds.Children.Add(meterSegments[i]);
        }
        RebuildMeterBrushes();
        AttachedToVisualTree += (_, _) => RebuildMeterBrushes();
        ActualThemeVariantChanged += (_, _) =>
        {
            RebuildMeterBrushes();
            if (microphoneTest is { IsRunning: true }) ApplyMeterDb(displayDb);
        };
    }

    void RebuildMeterBrushes()
    {
        Color Resolve(string key)
            => (this.TryFindResource(key, ActualThemeVariant, out var value)
                || Application.Current?.TryFindResource(key, ActualThemeVariant, out value) == true)
                && value is ISolidColorBrush brush ? brush.Color : default;
        var low = Resolve("MeterLow");
        var mid = Resolve("MeterMid");
        var high = Resolve("MeterHigh");
        var peak = Resolve("MeterPeak");
        for (int i = 0; i < MeterSegmentCount; i++)
        {
            meterLitBrushes[i].Color = i < 14
                ? Color.FromRgb(
                    (byte)Math.Round(low.R + (mid.R - low.R) * (i / 13.0)),
                    (byte)Math.Round(low.G + (mid.G - low.G) * (i / 13.0)),
                    (byte)Math.Round(low.B + (mid.B - low.B) * (i / 13.0)))
                : i < 18 ? high : peak;
        }
    }

    internal MicrophoneTestSession MicrophoneTest => microphoneTest;
    internal AppState State => app;
    internal bool IsEditingKey => KeyEditor.IsVisible;
    internal int LitMeterSegments { get; private set; }
    internal float CurrentMeterDb => displayDb;

    internal void Initialize(AppState state)
    {
        app = state; hasSavedKey = app.HasSavedKey;
        RebuildMeterBrushes();
        app.UpdatesChanged += RefreshUpdate;
        app.LoginStartup.Changed += RefreshLoginStartup;
        microphoneTest = new MicrophoneTestSession(CreateObservedSource,
            a => { if (Dispatcher.UIThread.CheckAccess()) a(); else Dispatcher.UIThread.Post(a); },
            app.Now);
        microphoneTest.Changed += RefreshMeter;
        microphoneTest.Diagnostic = value => LocalDiagnostics.Record(app.Folder, value);
        meter.Tick += (_, _) => microphoneTest.Tick();
        Microphones.ContainerPrepared += (_, e) =>
        {
            if (e.Container is ComboBoxItem { DataContext: MicrophoneChoice choice } item)
            { item.IsEnabled = choice.Available; item.Classes.Set("unavailable", !choice.Available); }
        };
        Options.Initialize(app); HistorySettings.Initialize(app);
        app.MicrophonesChanged += PresentMicrophones; app.TrayMicrophoneSelected += StopMicrophone;
        app.SettingsChanged += RefreshSettings; app.ShortcutChanged += RefreshSettings;
        app.ActivityChanged += RefreshActivity; app.DataRestored += Restored;
        L10n.Instance.PropertyChanged += LanguageChanged;
        KeyEditor.IsVisible = !hasSavedKey;
        RefreshSettings(); RefreshMicrophones(); RefreshPermissions(); RefreshMeter(); RefreshActivity();
    }

    IAudioLevelSource CreateObservedSource(string? id)
    {
        int current = ++meterGeneration;
        latestRms = 0; displayDb = MeterFloorDb; previewHoldMeter = false; lastRmsAt = app.Now();
        return activeSource = new ObservedLevelSource(app.LevelSource(id), value =>
        {
            void Record()
            {
                if (current != meterGeneration || !microphoneTest.IsRunning) return;
                latestRms = value;
                lastRmsAt = app.Now();
            }
            if (Dispatcher.UIThread.CheckAccess()) Record();
            else Dispatcher.UIThread.Post(Record);
        });
    }

    internal void SetPreviewMeterDb(float db)
    {
        previewHoldMeter = true;
        displayDb = Math.Clamp(db, MeterFloorDb, 0f);
        if (db > -40f) activeSource?.EmitPreviewSample(MathF.Pow(10f, displayDb / 20f));
        microphoneTest.Tick();
    }

    internal void FeedMeterRmsForTest(float rms)
    {
        previewHoldMeter = false;
        activeSource?.EmitPreviewSample(rms);
        microphoneTest.Tick();
    }

    internal void Enter() { active = true; RefreshSettings(); RefreshMicrophones(); RefreshPermissions(); _ = app.LoginStartup.RefreshAsync(); }
    internal void Leave()
    {
        active = false; StopMicrophone(); CancelCapture(); HistorySettings.Dismiss();
        connection?.Cancel();
        if (KeyEditor.IsVisible)
        {
            feedback = null; Feedback.Text = ""; KeyFeedbackPanel.IsVisible = false; KeyWarningDot.IsVisible = false;
            Feedback.Classes.Remove("keyError"); ApiKey.Classes.Remove("keyError");
        }
        ApiKey.RevealPassword = false;
        ApiKey.Text = "";
        KeyEditor.IsVisible = !hasSavedKey;
        RefreshKey();
    }
    internal void Deactivate() { StopMicrophone(); CancelCapture(); ApiKey.RevealPassword = false; }
    void Restored()
    {
        hasSavedKey = app.HasSavedKey;
        ApiKey.RevealPassword = false; ApiKey.Text = ""; ApiKey.Classes.Remove("keyError");
        KeyEditor.IsVisible = !hasSavedKey;
        RefreshSettings(); RefreshMicrophones();
    }
    void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (microphoneTest.IsRunning) microphoneTest.Tick();
        else microphoneTest.Stop();
        RefreshSettings(); app.RelocalizeMicrophones(); PresentMicrophones(); RefreshPermissions(); RefreshMeter(); RefreshActivity();
        foreach (var (label, message) in errors) label.Text = message();
        Feedback.Text = feedback?.Invoke() ?? "";
    }
    void RefreshSettings()
    {
        refreshing = true;
        LanguagePicker.ItemsSource = L10n.Languages.ToArray();
        LanguagePicker.SelectedItem = L10n.Languages.Single(l => l.Culture == L10n.ResolveLanguage(app.Config.Language));
        ThemeSystem.IsChecked = app.Config.Theme == AppearanceMode.System;
        ThemeLight.IsChecked = app.Config.Theme == AppearanceMode.Light;
        ThemeDark.IsChecked = app.Config.Theme == AppearanceMode.Dark;
        LowerOtherAudio.IsChecked = app.Config.LowerOtherAudio;
        RecordingSounds.IsChecked = app.Config.RecordingSounds;
        ToolTip.SetTip(Appearance, L10n.Get(app.Platform == PlatformKind.Windows ? "Settings.AppearanceHint" : "Mac.AppearanceHint"));
        CaptureHint.IsVisible = capturing; CaptureButton.Classes.Set("capturing", capturing);
        CaptureButton.Content = capturing ? L10n.Get("ShortcutWindow.PressShortcut") : app.ShortcutText;
        int[] keys = ShortcutBinding.Parse(app.Config.Shortcut).Keys;
        bool macPageUp = app.Platform == PlatformKind.MacOS && keys.Contains(0x21);
        bool macPageDown = app.Platform == PlatformKind.MacOS && !macPageUp && keys.Contains(0x22);
        ShortcutToggleHint.Text = L10n.Get(macPageUp ? "ShortcutWindow.ToggleHintMacPageUp"
            : macPageDown ? "ShortcutWindow.ToggleHintMacPageDown"
            : "ShortcutWindow.ToggleHint");
        KeyStorageHint.IsVisible = app.Platform == PlatformKind.Windows;
        MacKeyStorageHint.IsVisible = !KeyStorageHint.IsVisible;
        refreshing = false;
        RefreshLoginStartup();
        RefreshUpdate();
        RefreshKey();
    }
    void RefreshUpdate()
    {
        CurrentBuild.Text = app.VersionLabel;
        CheckUpdate.IsVisible = UpdatePreference.IsVisible = app.StableBuild;
        CheckUpdate.IsEnabled = !app.Installing;
        UpdateToggle.IsChecked = app.Config.AutomaticUpdates;
        UpdateStatus.Text = app.UpdateMessage;
        UpdateStatus.IsVisible = !string.IsNullOrEmpty(UpdateStatus.Text);
    }
    async void CheckUpdate_Click(object? sender, RoutedEventArgs e)
    {
        if (app.CheckUpdates is { } check) await check();
    }
    void UpdateToggle_Click(object? sender, RoutedEventArgs e) =>
        Save(app.Config with { AutomaticUpdates = UpdateToggle.IsChecked == true }, UpdateError);

    void RefreshLoginStartup()
    {
        var login = app.LoginStartup;
        LoginStartupToggle.IsChecked = login.Changing ? login.RequestedEnabled : login.State == LoginStartupState.On;
        LoginStartupToggle.IsEnabled = !login.Changing;
        LoginStartupHint.IsVisible = app.Platform == PlatformKind.Windows;
        MacLoginStartupHint.IsVisible = !LoginStartupHint.IsVisible;
        LoginStartupApproval.IsVisible = LoginStartupSettings.IsVisible = app.Platform == PlatformKind.MacOS && login.State == LoginStartupState.RequiresApproval;
        LoginStartupError.IsVisible = login.Failed;
    }

    async void LoginStartup_Click(object? sender, RoutedEventArgs e)
    {
        await app.LoginStartup.ChangeAsync(LoginStartupToggle.IsChecked == true);
    }

    void LoginStartupSettings_Click(object? sender, RoutedEventArgs e) => app.LoginStartup.OpenSettings();

    void RefreshActivity()
    {
        bool idle = app.CanChangeData;
        BusyBanner.IsVisible = !idle && !choosingDiagnosticFile;
        SettingsStatus.Text = L10n.Get(diagnosticStatus == DiagnosticExportState.Exporting ? "Diagnostics.Exporting"
            : app.DataRecoveryPending ? "ShortcutWindow.RecoveryPending" : "ShortcutWindow.RecordingActive");
        if (!idle) StopMicrophone();
        bool free = idle && connection is null && !capturing;
        CaptureButton.IsEnabled = idle && connection is null && !microphoneTest.IsRunning;
        ResetShortcut.IsEnabled = free && !microphoneTest.IsRunning;
        Microphones.IsEnabled = free && app.MicrophonesReady; RefreshMicrophonesButton.IsEnabled = free;
        LowerOtherAudio.IsEnabled = free;
        RecordingSounds.IsEnabled = free;
        TestMicrophoneButton.IsEnabled = free && (microphoneTest.IsRunning || Microphones.SelectedItem is MicrophoneChoice { Available: true });
        ApiKey.IsEnabled = ReplaceKey.IsEnabled = free && !microphoneTest.IsRunning;
        CancelKeyButton.IsEnabled = idle && !capturing && !microphoneTest.IsRunning;
        ExportBackupButton.IsEnabled = RestoreBackupButton.IsEnabled = free && app.History.IsAvailable;
        ExportDiagnosticsButton.IsEnabled = free && app.SettingsActivity == SettingsActivity.None;
        RefreshKey();
    }
    void RefreshKey()
    {
        RefreshDiagnosticStatus();
        bool input = !string.IsNullOrWhiteSpace(ApiKey.Text);
        KeyActions.IsVisible = KeyEditor.IsVisible;
        CancelKeyButton.IsVisible = KeyEditor.IsVisible && hasSavedKey;
        KeyConfiguredActions.IsVisible = hasSavedKey && !KeyEditor.IsVisible;
        KeyStatus.Text = hasSavedKey ? L10n.Get("Connection.Configured") : "";
        KeyStorageHint.IsVisible = app.Platform == PlatformKind.Windows;
        MacKeyStorageHint.IsVisible = app.Platform == PlatformKind.MacOS;
        TestConnectionButton.Content = L10n.Get(connection is null ? "Settings.TestAndSave" : "ShortcutWindow.Testing");
        TestConnectionButton.IsEnabled = app.CanChangeData && connection is null && !capturing && !microphoneTest.IsRunning && input;
    }
    void Error(TextBlock label, Func<string>? text)
    {
        if (text is null) errors.Remove(label); else errors[label] = text; label.Text = text?.Invoke() ?? ""; label.IsVisible = text is not null;
        if (ReferenceEquals(label, MicrophoneError)) { MicrophoneFeedbackPanel.IsVisible = text is not null; MicrophoneError.Classes.Remove("deviceWarning"); MicrophoneWarningDot.IsVisible = false; }
    }
    bool Save(Settings candidate, TextBlock error)
    {
        try { app.SavePreference(candidate); Error(error, null); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Error(error, () => L10n.Get("MainWindow.SaveFailed") + ex.Message); RefreshSettings(); return false; }
    }
    void Language_Changed(object? sender, SelectionChangedEventArgs e)
    { if (!refreshing && LanguagePicker.SelectedItem is LanguagePack pack && pack.Culture != app.Config.Language) Save(app.Config with { Language = pack.Culture }, LanguageError); }

    void LowerOtherAudio_Click(object? sender, RoutedEventArgs e)
    {
        if (refreshing || !app.CanChangeData || !LowerOtherAudio.IsEnabled) return;
        Save(app.Config with { LowerOtherAudio = LowerOtherAudio.IsChecked == true }, LowerOtherAudioError);
    }
    void RecordingSounds_Click(object? sender, RoutedEventArgs e)
    {
        if (refreshing || !app.CanChangeData || !RecordingSounds.IsEnabled) return;
        Save(app.Config with { RecordingSounds = RecordingSounds.IsChecked == true }, RecordingSoundsError);
    }
    void Appearance_Click(object? sender, RoutedEventArgs e)
    { if (!refreshing && sender is RadioButton { Tag: string mode }) Save(app.Config with { Theme = Enum.Parse<AppearanceMode>(mode) }, AppearanceError); }
    internal void Capture_Click(object? sender, RoutedEventArgs e)
    {
        if (capturing || !app.CanChangeData || connection is not null) return;
        StopMicrophone();
        if (!app.BeginSettingsActivity(SettingsActivity.Shortcut)) return;
        capturing = true; RefreshSettings(); RefreshActivity(); Error(ShortcutError, null);
        app.BeginShortcutCapture(label => { if (capturing) CaptureButton.Content = label; }, (choice, error) =>
        {
            if (!capturing) return;
            capturing = false;
            try
            {
                if (choice is not null) SaveShortcut(choice.Encoded);
                else if (error is not null) Error(ShortcutError, () => error);
            }
            finally { app.EndShortcutCapture(); app.EndSettingsActivity(SettingsActivity.Shortcut); RefreshSettings(); RefreshActivity(); }
        });
    }
    void SaveShortcut(string value)
    {
        try
        {
            if (!app.SaveShortcut(value)) Error(ShortcutError, () => L10n.Get("ShortcutWindow.ShortcutOccupied"));
            else Error(ShortcutError, null);
        }
        catch (Exception ex) { Error(ShortcutError, () => L10n.Get("ShortcutWindow.SaveFailed") + ex.Message); }
    }
    void CancelCapture()
    {
        if (!capturing) return;
        capturing = false; app.EndShortcutCapture(); app.EndSettingsActivity(SettingsActivity.Shortcut); RefreshSettings(); RefreshActivity();
    }
    void Reset_Click(object? sender, RoutedEventArgs e)
    { if (!app.CanChangeData || connection is not null) return; CancelCapture(); SaveShortcut(ShortcutBinding.PlatformDefault.Encoded); RefreshSettings(); }
    void RefreshMicrophones()
    {
        app.RefreshMicrophones();
        PresentMicrophones();
    }
    void PresentMicrophones()
    {
        refreshing = true;
        try
        {
            var devices = app.MicrophoneChoices;
            if (!ReferenceEquals(Microphones.ItemsSource, devices)) Microphones.ItemsSource = devices;
            Microphones.SelectedItem = devices.FirstOrDefault(d => d.Id == app.Config.MicrophoneId);
            ToolTip.SetTip(Microphones, (Microphones.SelectedItem as MicrophoneChoice)?.Name);
            Error(MicrophoneError, null);
            if (app.MicrophoneListError is { } error) Error(MicrophoneError, () => L10n.Get("ShortcutWindow.DevicesFailed") + error.Message);
            else if (app.MicrophonesReady && !app.HasMicrophones) Error(MicrophoneError, () => L10n.Get("ShortcutWindow.NoMicrophones"));
            else if (Microphones.SelectedItem is MicrophoneChoice { Available: false }) Error(MicrophoneError, () => L10n.Get("ShortcutWindow.SelectedUnavailable"));
            bool warning = app.MicrophonesReady && app.MicrophoneListError is null && (!app.HasMicrophones || Microphones.SelectedItem is MicrophoneChoice { Available: false });
            MicrophoneError.Classes.Set("deviceWarning", warning); MicrophoneWarningDot.IsVisible = warning;
        }
        finally { refreshing = false; RefreshActivity(); }
    }
    void RefreshMicrophones_Click(object? sender, RoutedEventArgs e) => RefreshMicrophones();
    void Microphones_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (refreshing || Microphones.SelectedItem is not MicrophoneChoice { Available: true } choice) return;
        if (!app.CanEditRecognition) { RefreshMicrophones(); return; }
        bool restart = microphoneTest.IsRunning; StopMicrophone();
        bool saved = Save(app.Config with { MicrophoneId = choice.Id }, MicrophoneError);
        if (!saved) { refreshing = true; Microphones.SelectedItem = ((IEnumerable<MicrophoneChoice>)Microphones.ItemsSource!).FirstOrDefault(d => d.Id == app.Config.MicrophoneId); refreshing = false; }
        ToolTip.SetTip(Microphones, (Microphones.SelectedItem as MicrophoneChoice)?.Name);
        if (restart && saved) StartMicrophone();
        RefreshActivity();
    }
    void StartMicrophone()
    {
        if (Microphones.SelectedItem is not MicrophoneChoice { Available: true } choice || !app.BeginSettingsActivity(SettingsActivity.Microphone)) return;
        startingMicrophone = true;
        try { microphoneTest.Start(choice.Id); }
        finally { startingMicrophone = false; }
        if (!microphoneTest.IsRunning) app.EndSettingsActivity(SettingsActivity.Microphone);
        RefreshActivity();
    }
    void StopMicrophone()
    {
        if (microphoneTest is null || !microphoneTest.IsRunning) return;
        ++meterGeneration; activeSource = null; previewHoldMeter = false; latestRms = 0; displayDb = MeterFloorDb;
        microphoneTest.Stop(); app.EndSettingsActivity(SettingsActivity.Microphone); RefreshActivity();
    }
    internal void TestMicrophone_Click(object? sender, RoutedEventArgs e)
    { if (microphoneTest.IsRunning) StopMicrophone(); else if (app.CanChangeData && connection is null && !capturing) StartMicrophone(); }
    void RefreshMeter()
    {
        bool running = microphoneTest.IsRunning;
        TestMicrophoneButton.Content = L10n.Get(running ? "ShortcutWindow.StopTest" : "ShortcutWindow.TestMicrophone");
        TestMicrophoneButton.Classes.Set("testing", running);
        MicrophoneMeter.IsVisible = running;
        bool failed = !running && microphoneTest.Status != L10n.Get("MicrophoneTestSession.TestHint");
        MicrophoneStatus.Classes.Set("failed", failed);
        MicrophoneStatus.Text = running || failed ? microphoneTest.Status : L10n.Get("Settings.MicrophoneTestSubtitle");
        if (running)
        {
            if (!previewHoldMeter)
            {
                float current = app.Now() - lastRmsAt > TimeSpan.FromMilliseconds(300) ? 0 : latestRms;
                float targetDb = current > 0 ? Math.Clamp(20f * MathF.Log10(current), MeterFloorDb, 0f) : MeterFloorDb;
                if (app.ReduceMotion?.Invoke() == true) displayDb = targetDb;
                else
                {
                    displayDb += (targetDb - displayDb) * (targetDb > displayDb ? 0.55f : 0.22f);
                    if (displayDb < MeterFloorDb + 0.4f && targetDb <= MeterFloorDb) displayDb = MeterFloorDb;
                }
            }
            ApplyMeterDb(displayDb);
            meter.Start();
        }
        else
        {
            meter.Stop();
            ApplyMeterDb(MeterFloorDb);
            if (!startingMicrophone) app.EndSettingsActivity(SettingsActivity.Microphone);
        }
    }

    void ApplyMeterDb(float db)
    {
        int lit = microphoneTest.IsRunning ? Math.Clamp((int)Math.Round((db - MeterFloorDb) / 2.5f), 0, MeterSegmentCount) : 0;
        LitMeterSegments = lit;
        for (int i = 0; i < MeterSegmentCount; i++)
        {
            if (i < lit) meterSegments[i].Background = meterLitBrushes[i];
            else meterSegments[i].ClearValue(Border.BackgroundProperty);
        }
        int rounded = (int)Math.Round(db);
        MicrophoneDbLabel.Text = rounded <= -45 ? L10n.Format("Settings.MeterWaiting", rounded)
            : rounded <= -26 ? L10n.Format("Settings.MeterQuiet", rounded)
            : rounded <= -6 ? L10n.Format("Settings.MeterClear", rounded)
            : L10n.Format("Settings.MeterPeak", rounded);
    }

    void GetApiKey_Click(object? sender, RoutedEventArgs e) => app.OpenBailianApiKeyConsole();

    internal void EditKey()
    {
        ApiKey.RevealPassword = false;
        ApiKey.Classes.Remove("keyError");
        if (!KeyEditor.IsVisible)
        {
            feedback = null; Feedback.Text = ""; KeyFeedbackPanel.IsVisible = false;
            KeyWarningDot.IsVisible = false; Feedback.Classes.Remove("keyError");
        }
        KeyEditor.IsVisible = true;
        RefreshKey();
        KeyEditor.BringIntoView();
        ApiKey.Focus();
    }
    void ReplaceKey_Click(object? sender, RoutedEventArgs e) => EditKey();
    internal void CancelKeyEdit()
    {
        if (!hasSavedKey) return;
        cancellingKeyEdit = connection is not null;
        connection?.Cancel();
        ApiKey.RevealPassword = false;
        ApiKey.Text = "";
        ApiKey.Classes.Remove("keyError");
        feedback = null; Feedback.Text = ""; KeyFeedbackPanel.IsVisible = false;
        KeyWarningDot.IsVisible = false; Feedback.Classes.Remove("keyError");
        KeyEditor.IsVisible = false;
        RefreshActivity();
    }
    void CancelKey_Click(object? sender, RoutedEventArgs e) => CancelKeyEdit();
    void ApiKey_Changed(object? sender, TextChangedEventArgs e)
    {
        if (app is null) return;
        if (connection is null && KeyEditor.IsVisible) { feedback = null; Feedback.Text = ""; KeyFeedbackPanel.IsVisible = false; Feedback.Classes.Remove("keyError"); ApiKey.Classes.Remove("keyError"); }
        RefreshKey();
    }
    internal async void TestConnection_Click(object? sender, RoutedEventArgs e)
    {
        if (connection is not null || !app.CanChangeData || capturing || string.IsNullOrWhiteSpace(ApiKey.Text)) return;
        StopMicrophone();
        string? key = null;
        bool tested = false, hadKey = hasSavedKey;
        if (!app.BeginSettingsActivity(SettingsActivity.Connection)) return;
        var request = connection = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        feedback = () => L10n.Get("ShortcutWindow.ConnectingModel"); Feedback.Text = feedback(); KeyFeedbackPanel.IsVisible = true; KeyWarningDot.IsVisible = false;
        Feedback.Classes.Remove("keyError"); ApiKey.Classes.Remove("keyError");
        RefreshActivity();
        try
        {
            key = ApiKey.Text!.Trim();
            var result = await app.TestConnection(key, app.Config.StreamingOutput, app.Config.Polish, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (!active || disposed) return;
            tested = true;
            var current = app.Config;
            app.CommitSettings(current, () => app.SaveSettings(current, key), keyChanged: true);
            hasSavedKey = true;
            ApiKey.RevealPassword = false; ApiKey.Text = ""; ApiKey.Classes.Remove("keyError");
            KeyEditor.IsVisible = false;
            feedback = () => L10n.Get(result.CorrectionAvailable ? "Settings.KeyVerified" : "ShortcutWindow.CorrectionUnavailable");
            KeyWarningDot.IsVisible = !result.CorrectionAvailable;
        }
        catch (OperationCanceledException error)
        {
            LocalDiagnostics.Record(app.Folder, DiagnosticEvent.FailureEvent(DiagnosticArea.Connection, error));
            if (active && !disposed && !cancellingKeyEdit) feedback = () => L10n.Get("ShortcutWindow.NetworkTimeout");
        }
        catch (Exception ex)
        {
            LocalDiagnostics.Record(app.Folder, DiagnosticEvent.FailureEvent(tested ? DiagnosticArea.Settings : DiagnosticArea.Connection, ex));
            string detail = string.IsNullOrEmpty(key) ? ex.Message : ex.Message.Replace(key, L10n.Get("App.KeyHidden"));
            bool authorization = ex is RecognitionAuthorizationException;
            feedback = tested ? () => L10n.Get("ShortcutWindow.SaveFailed") + detail
                : () => L10n.Format(hadKey ? "Settings.KeyFailed" : "Settings.FirstKeyFailed",
                    authorization ? L10n.Get("Settings.KeyInvalidOrForbidden") : detail);
            Feedback.Classes.Add("keyError"); ApiKey.Classes.Add("keyError");
        }
        finally
        {
            cancellingKeyEdit = false;
            connection = null; request.Dispose(); app.EndSettingsActivity(SettingsActivity.Connection);
            if (!disposed) { Feedback.Text = active ? feedback?.Invoke() ?? "" : ""; KeyFeedbackPanel.IsVisible = !string.IsNullOrEmpty(Feedback.Text); RefreshActivity(); }
        }
    }
    internal void RefreshPermissions()
    {
        PermissionHeading.IsVisible = PermissionDetails.IsVisible = app.Permissions is not null;
        if (app.Permissions is not { } probe) return;
        int missing = PermissionWindow.Required.Count(p => probe.State(p) != PermissionState.Granted);
        PermissionBadge.Classes.Set("granted", missing == 0);
        PermissionsGranted.IsVisible = missing == 0; PermissionsMissing.IsVisible = missing != 0;
        PermissionSummary.Text = missing == 0 ? L10n.Get("Permissions.SummaryGranted") : L10n.Format("Permissions.SummaryMissing", missing);
    }
    Window Owner => (Window)TopLevel.GetTopLevel(this)!;
    async void Permissions_Click(object? sender, RoutedEventArgs e)
    { if (app.Permissions is not { } probe) return; StopMicrophone(); await ((MainWindow)Owner).ShowOwnedDialog(new PermissionWindow(probe)); RefreshPermissions(); }
    internal void SetDiagnosticStatus(DiagnosticExportState status)
    {
        diagnosticStatus = status; RefreshDiagnosticStatus(); RefreshActivity();
        if (status is DiagnosticExportState.Complete or DiagnosticExportState.Incomplete or DiagnosticExportState.Failed)
            Dispatcher.UIThread.Post(() =>
            {
                if (active && !disposed && DiagnosticsStatus.IsVisible) DiagnosticsStatus.BringIntoView();
            }, DispatcherPriority.Loaded);
    }
    void RefreshDiagnosticStatus()
    {
        DiagnosticsStatus.IsVisible = diagnosticStatus is not (DiagnosticExportState.None or DiagnosticExportState.Exporting);
        DiagnosticsStatus.Text = diagnosticStatus == DiagnosticExportState.None ? "" : L10n.Get(diagnosticStatus switch
        {
            DiagnosticExportState.Exporting => "Diagnostics.Exporting",
            DiagnosticExportState.Complete => "Diagnostics.Saved",
            DiagnosticExportState.Incomplete => "Diagnostics.Incomplete",
            _ => "Diagnostics.Failed",
        });
        DiagnosticsStatus.Classes.Set("error", diagnosticStatus == DiagnosticExportState.Failed);
    }
    DiagnosticContext DiagnosticContext()
    {
        DiagnosticPermission Permission(AppPermission permission) => app.Permissions is null ? DiagnosticPermission.NotCollected
            : app.Permissions.State(permission) switch
            { PermissionState.Granted => DiagnosticPermission.Granted, PermissionState.Missing => DiagnosticPermission.Missing, _ => DiagnosticPermission.NotDetermined };
        return new(app.Config.StreamingOutput, app.Config.Polish, app.Config.ContextEnhancement,
            Permission(AppPermission.Microphone), Permission(AppPermission.Accessibility), Permission(AppPermission.InputMonitoring));
    }
    async void ExportDiagnostics_Click(object? sender, RoutedEventArgs e) => await PickAndExportDiagnosticsAsync();
    internal Task<DiagnosticExportResult?> PickAndExportDiagnosticsAsync()
        => ExportDiagnosticsAsync(async () =>
        {
            var file = await Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L10n.Get("Diagnostics.Export"), SuggestedFileName = "Verbic-diagnostics-" + DateTime.Now.ToString("yyyyMMdd") + ".zip",
                DefaultExtension = "zip", FileTypeChoices = [new FilePickerFileType(L10n.Get("Diagnostics.FileType")) { Patterns = ["*.zip"] }],
            });
            return file?.TryGetLocalPath();
        });
    internal async Task<DiagnosticExportResult?> ExportDiagnosticsAsync(Func<Task<string?>> choose)
    {
        if (!app.CanChangeData || app.SettingsActivity != SettingsActivity.None) return null;
        choosingDiagnosticFile = true;
        app.BeginDataTransfer();
        try
        {
            if (await choose() is not { } path) return null;
            choosingDiagnosticFile = false;
            SetDiagnosticStatus(DiagnosticExportState.Exporting);
            var result = await LocalDiagnostics.ExportAsync(app.Folder, path, DiagnosticContext());
            SetDiagnosticStatus(result.Complete ? DiagnosticExportState.Complete : DiagnosticExportState.Incomplete);
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { LocalDiagnostics.Record(app.Folder, DiagnosticEvent.FailureEvent(DiagnosticArea.Settings, error)); SetDiagnosticStatus(DiagnosticExportState.Failed); return null; }
        finally { choosingDiagnosticFile = false; app.EndDataTransfer(); }
    }
    async void ExportBackup_Click(object? sender, RoutedEventArgs e) => await OpenBackup(null);
    async void RestoreBackup_Click(object? sender, RoutedEventArgs e)
    {
        StopMicrophone();
        try
        {
            var files = await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = L10n.Get("ShortcutWindow.SelectBackup"), AllowMultiple = false, FileTypeFilter = [FileFilter.From(L10n.Get("ShortcutWindow.BackupFilter"))] });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) await OpenBackup(path);
        }
        catch (Exception ex) { Error(DataError, () => L10n.Get("BackupWindow.OperationFailed") + ex.Message); }
    }
    async Task OpenBackup(string? source)
    {
        StopMicrophone();
        try { app.BeginDataTransfer(); }
        catch (InvalidOperationException ex) { Error(DataError, () => ex.Message); return; }
        try
        {
            var dialog = new BackupWindow(app, source); DialogFit.ToScreen(dialog, Owner);
            await ((MainWindow)Owner).ShowOwnedDialog(dialog);
            if (dialog.Restored) Restored();
        }
        finally { app.EndDataTransfer(); }
    }
    public void Dispose()
    {
        if (disposed) return;
        Leave(); disposed = true;
        app.UpdatesChanged -= RefreshUpdate;
        app.LoginStartup.Changed -= RefreshLoginStartup;
        app.MicrophonesChanged -= PresentMicrophones; app.TrayMicrophoneSelected -= StopMicrophone;
        app.SettingsChanged -= RefreshSettings; app.ShortcutChanged -= RefreshSettings;
        app.ActivityChanged -= RefreshActivity; app.DataRestored -= Restored;
        L10n.Instance.PropertyChanged -= LanguageChanged; Options.Dispose(); HistorySettings.Dispose();
        meter.Stop(); microphoneTest.Changed -= RefreshMeter; microphoneTest.Dispose();
    }
}
