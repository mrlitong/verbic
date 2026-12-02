using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
namespace Verbic;

internal enum MainPage { Transcription, Dictionary, Settings, Performance, Help }
public partial class MainWindow : Window
{
    readonly AppState app;
    readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    Func<string>? toastText;
    MainPage page;
    bool initialized, correctionToast;
    internal MainWindow(AppState app)
    {
        this.app = app; InitializeComponent();
        UpdateBrandIcon();
        ScalingChanged += (_, _) => UpdateBrandIcon();
        if (app.Platform == PlatformKind.Windows) UseWindowsFrame();
        else if (Application.Current?.ApplicationLifetime is not null)
        { TransparencyLevelHint = [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None]; Background = Brushes.Transparent; }
        if (app.WindowIcon is { } open) { using var stream = open(); Icon = new WindowIcon(stream); }
        PerformancePage.Initialize(app);
        PerformancePage.Export = async () =>
        {
            SettingsPage.SetDiagnosticStatus(SettingsView.DiagnosticExportState.None);
            var result = await SettingsPage.PickAndExportDiagnosticsAsync();
            return (result, SettingsPage.DiagnosticStatus == SettingsView.DiagnosticExportState.Failed);
        };
        DictionaryPage.Initialize(app); TranscriptionPage.Initialize(app); SettingsPage.Initialize(app);
        HelpPage.Initialize(app);
        app.UpdatesChanged += RefreshUpdate; app.ActivityChanged += RefreshUpdate; RefreshUpdate();
        HelpPage.SettingsRequested += ShowSettings;
        HelpPage.DictionaryRequested += ShowDictionary;
        HelpPage.DiagnosticsRequested += ShowPerformance;
        HelpPage.PermissionsRequested += ShowPermissionGuide;
        TranscriptionPage.SettingsRequested += ShowRecognitionSettings;
        TranscriptionPage.KeySettingsRequested += ShowKeySettings;
        TranscriptionPage.PermissionsRequested += ShowPermissionGuide;
        TranscriptionPage.FeedbackRequested += ShowToast;
        DictionaryPage.FeedbackRequested += message => ShowToast(message);
        PerformancePage.FeedbackRequested += ShowToast;
        app.Notice += Message; app.CorrectionNoticeChanged += CorrectionNotice; app.DataRestored += Restored;
        L10n.Instance.PropertyChanged += LanguageChanged;
        toastTimer.Tick += (_, _) => DismissToast();
        Deactivated += (_, _) => SettingsPage.Deactivate(); Activated += (_, _) => { SettingsPage.RefreshPermissions(); TranscriptionPage.RefreshState(); HelpPage.Refresh(); _ = app.LoginStartup.RefreshAsync(); };
        Closed += (_, _) =>
        {
            app.UpdatesChanged -= RefreshUpdate; app.ActivityChanged -= RefreshUpdate;
            toastTimer.Stop(); HelpPage.Dispose(); PerformancePage.Dispose(); SettingsPage.Dispose(); TranscriptionPage.Dispose(); DictionaryPage.Dispose();
            app.Notice -= Message; app.CorrectionNoticeChanged -= CorrectionNotice; app.DataRestored -= Restored;
            L10n.Instance.PropertyChanged -= LanguageChanged;
        };
        Closing += (_, e) => { if (e.CloseReason == WindowCloseReason.WindowClosing && !app.Exiting) { e.Cancel = true; if (!app.TransferringData) Hide(); } };
        initialized = true; ApplySidebar(); RefreshWindowState();
    }
    void RefreshUpdate()
    {
        UpdateNotice.IsVisible = app.UpdateStage == UpdateStage.Ready;
        ReadyVersion.Text = app.UpdateMessage;
        RestartUpdate.IsEnabled = app.CanInstallUpdate;
    }
    async void RestartUpdate_Click(object? sender, RoutedEventArgs e)
    {
        if (app.ApplyUpdate is { } apply) await apply();
    }
    internal AppState State => app;
    internal HistoryView HistoryPage => TranscriptionPage.History;
    internal MainPage SelectedPage => page;
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && IsVisible && !SettingsShade.IsVisible && page == MainPage.Dictionary && DictionaryPage.HandleEscape())
            e.Handled = true;
    }
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!initialized) return;
        if (change.Property == ActualTransparencyLevelProperty) ApplySidebar();
        if (change.Property == WindowStateProperty) RefreshWindowState();
        if (change.Property != IsVisibleProperty) return;
        if (!IsVisible) { SettingsPage.Leave(); TranscriptionPage.Leave(); HistoryPage.ClearSearch(); DictionaryPage.Leave(); PerformancePage.Leave(); DismissToast(); return; }
        if (page == MainPage.Transcription) TranscriptionPage.Refresh();
        else if (page == MainPage.Settings) SettingsPage.Enter();
        else if (page == MainPage.Performance) PerformancePage.Enter();
        else if (page == MainPage.Help) HelpPage.Refresh();
        if (Toast.IsVisible) toastTimer.Start();
        if (app.Platform == PlatformKind.Windows) Dispatcher.UIThread.Post(FocusShownPage, DispatcherPriority.Loaded);
    }
    void UpdateBrandIcon() => BrandIcon.Source = (IImage?)Resources[RenderScaling == 1 ? "Brand32" : "BrandLarge"];
    void ApplySidebar()
    {
        Sidebar.Classes.Set("windows", app.Platform == PlatformKind.Windows);
        Sidebar.Classes.Set("glass", app.Platform == PlatformKind.MacOS && ActualTransparencyLevel == WindowTransparencyLevel.AcrylicBlur);
    }
    void RefreshWindowState()
    {
        if (app.Platform != PlatformKind.Windows) return;
        bool maximized = WindowState == WindowState.Maximized;
        string label = L10n.Get(maximized ? "MainWindow.Restore" : "MainWindow.Maximize");
        ToolTip.SetTip(MaximizeButton, label);
        AutomationProperties.SetName(MaximizeButton, label);
        if (Application.Current?.TryFindResource(maximized ? "IconWinRestore" : "IconWinMaximize", out var geometry) == true && geometry is Geometry icon)
            MaximizeIcon.Data = icon;
    }
    void FocusShownPage()
    {
        if (!IsVisible) return;
        if (page == MainPage.Transcription) { TranscriptionPage.Heading.Focus(); if (HistoryPage.HistoryList.Items.FirstOrDefault() is { } first) HistoryPage.HistoryList.ScrollIntoView(first); }
        else if (page == MainPage.Settings) SettingsNav.Focus(); else if (page == MainPage.Performance) PerformanceNav.Focus(); else if (page == MainPage.Help) HelpNav.Focus(); else DictionaryNav.Focus();
    }
    internal void Reveal()
    { if (WindowState == WindowState.Minimized || app.Platform == PlatformKind.Windows && WindowState == WindowState.Maximized) WindowState = WindowState.Normal; }
    internal bool Placed { get; private set; }
    internal void PlaceOnDisplayAt(PixelPoint? pointer)
    {
        Placed = true;
        if (((pointer is { } point ? FloatingDisplay.Of(Screens.ScreenFromPoint(point)) : null) ?? FloatingDisplay.Of(Screens.Primary)) is not { } display) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = FloatingPlacement.Centered(display.WorkingArea, display.Scaling, new Size(Width, Height));
    }
    void UseWindowsFrame()
    {
        Classes.Add("windowsFrame");
        WindowDecorations = WindowDecorations.BorderOnly;
        Win32Properties.SetNonClientHitTestResult(CaptionDrag, Win32Properties.Win32HitTestValue.Caption);
        Win32Properties.SetWindowCornerPreference(this, Win32Properties.WindowCornerPreference.Round);
        SidebarLayout.Margin = new Thickness(12, 20, 12, 16);
        WindowControls.IsVisible = WindowsCaption.IsVisible = WindowsFrameLine.IsVisible = true;
        TranscriptionPage.Heading.Focusable = true; KeyboardNavigation.SetIsTabStop(TranscriptionPage.Heading, false);
        DialogFit.ToScreen(this, null);
    }
    void Minimize_Click(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Maximize_Click(object? sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void CloseToTray_Click(object? sender, RoutedEventArgs e) { if (!app.TransferringData) Hide(); }
    void Caption_PointerPressed(object? sender, PointerPressedEventArgs e) { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); }
    void Transcription_Click(object? sender, RoutedEventArgs e) => ShowTranscription();
    void Dictionary_Click(object? sender, RoutedEventArgs e) => ShowDictionary();
    void Performance_Click(object? sender, RoutedEventArgs e) => ShowPerformance();
    internal void ShowPerformance() => ShowPage(MainPage.Performance);
    void Settings_Click(object? sender, RoutedEventArgs e) => ShowSettings();
    internal void ShowTranscription() => ShowPage(MainPage.Transcription);
    internal void ShowDictionary() => ShowPage(MainPage.Dictionary);
    internal void ShowSettings() => ShowPage(MainPage.Settings);
    internal void ShowHelp() => ShowPage(MainPage.Help);
    void Help_Click(object? sender, RoutedEventArgs e) => ShowHelp();
    void ShowRecognitionSettings()
    {
        ShowSettings();
        Dispatcher.UIThread.Post(() => SettingsPage.Options.BringIntoView(), DispatcherPriority.Loaded);
    }
    internal void ShowKeySettings()
    {
        ShowSettings();
        Dispatcher.UIThread.Post(SettingsPage.EditKey, DispatcherPriority.Loaded);
    }
    async void ShowPermissionGuide()
    {
        if (app.Permissions is not { } probe) return;
        await ShowOwnedDialog(new PermissionWindow(probe));
    }
    void ShowPage(MainPage next)
    {
        if (next != page)
        {
            if (page == MainPage.Settings) SettingsPage.Leave();
            if (page == MainPage.Performance) PerformancePage.Leave();
            if (page == MainPage.Transcription) TranscriptionPage.Leave();
            if (page == MainPage.Dictionary) DictionaryPage.Leave();
        }
        bool entered = next != page; page = next;
        TranscriptionPage.IsVisible = next == MainPage.Transcription; DictionaryPage.IsVisible = next == MainPage.Dictionary; SettingsPage.IsVisible = next == MainPage.Settings;
        PerformancePage.IsVisible = next == MainPage.Performance;
        HelpPage.IsVisible = next == MainPage.Help;
        HelpNav.Classes.Set("selected", next == MainPage.Help);
        if (next == MainPage.Help) HelpPage.Refresh();
        PerformanceNav.Classes.Set("selected", next == MainPage.Performance);
        if (next == MainPage.Performance) PerformancePage.Enter();
        Toast.Margin = new Thickness(12, 0, 12, next == MainPage.Dictionary ? 64 : 16);
        HomeNav.Classes.Set("selected", next == MainPage.Transcription); DictionaryNav.Classes.Set("selected", next == MainPage.Dictionary); SettingsNav.Classes.Set("selected", next == MainPage.Settings);
        if (next == MainPage.Transcription) TranscriptionPage.Refresh();
        if (next == MainPage.Dictionary) DictionaryPage.Refresh();
        if (next == MainPage.Settings && entered && IsVisible) SettingsPage.Enter();
    }
    internal void ShowToast(Func<string> message, bool warning = false)
    {
        correctionToast = false; toastText = message; Feedback.Text = message();
        ToastSuccessBadge.IsVisible = !warning; ToastWarningBadge.IsVisible = warning;
        Toast.IsVisible = true; toastTimer.Stop(); if (IsVisible) toastTimer.Start();
    }
    public void Message(string text) => ShowToast(() => text, warning: true);
    public void HistoryMessage(string text) => ShowToast(() => text, warning: true);
    public void HistoryMessage(Func<string> text) => ShowToast(text, warning: true);
    void CorrectionNotice()
    {
        if (app.CorrectionFallback) { ShowToast(() => L10n.Get("App.CorrectionFallback"), warning: true); correctionToast = true; }
        else if (correctionToast) DismissToast();
    }
    void DismissToast() { toastTimer.Stop(); Toast.IsVisible = false; Feedback.Text = ""; toastText = null; correctionToast = false; }
    void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        RefreshUpdate(); DictionaryPage.ClearFeedback(); RefreshWindowState(); if (toastText is not null) Feedback.Text = toastText(); }
    void Restored() { DictionaryPage.Refresh(); TranscriptionPage.Refresh(); }
    internal DictionaryWordWindow? ActiveWordDialog { get; private set; }
    internal async Task<bool> EditDictionaryWord(string word)
    {
        SettingsPage.Deactivate(); SettingsShade.IsVisible = true;
        var dialog = ActiveWordDialog = new DictionaryWordWindow(app.Vocabulary, word);
        DialogFit.ToScreen(dialog, this);
        try { return await dialog.ShowDialog<bool>(this); } finally { ActiveWordDialog = null; SettingsShade.IsVisible = false; }
    }
    internal async Task ShowOwnedDialog(Window dialog)
    {
        SettingsPage.Deactivate(); SettingsShade.IsVisible = true; DialogFit.ToScreen(dialog, this);
        if (dialog is PermissionWindow permissions)
        {
            void SyncPermissions() { SettingsPage.RefreshPermissions(); TranscriptionPage.RefreshState(); HelpPage.Refresh(); }
            permissions.StatesChanged += SyncPermissions;
            SyncPermissions();
            try { await dialog.ShowDialog(this); }
            finally { permissions.StatesChanged -= SyncPermissions; SettingsShade.IsVisible = false; SyncPermissions(); }
            return;
        }
        try { await dialog.ShowDialog(this); } finally { SettingsShade.IsVisible = false; }
    }
}
