using System.ComponentModel;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
namespace Verbic;

public partial class TranscriptionView : UserControl, IDisposable
{
    static readonly Geometry ChevronDown = StreamGeometry.Parse("M 1,1.1 L 4.5,4.4 L 8,1.1");
    static readonly Geometry ChevronUp = StreamGeometry.Parse("M 1,4.4 L 4.5,1.1 L 8,4.4");

    AppState app = null!;
    bool dirty, queued, missingPermissions, missingKey;
    internal int DataRefreshes { get; private set; }
    public event Action? SettingsRequested;
    public event Action? KeySettingsRequested;
    public event Action? PermissionsRequested;
    public event Action<Func<string>, bool>? FeedbackRequested;

    public TranscriptionView()
    {
        InitializeComponent();
        ModePopup.Opened += (_, _) => SyncModePopupChrome();
        ModePopup.Closed += (_, _) => SyncModePopupChrome();
    }

    internal void Initialize(AppState state)
    {
        app = state;
        History.Initialize(app);
        Options.Initialize(app);
        Options.SettingsRequested += OpenRecognitionSettings;
        History.FeedbackRequested += Forward;
        app.History.Changed += RequestRefresh;
        app.SettingsChanged += RefreshState;
        app.ShortcutChanged += RefreshState;
        app.ActivityChanged += RefreshState;
        app.ConnectionChanged += RefreshState;
        L10n.Instance.PropertyChanged += LanguageChanged;
        Refresh();
    }

    void SyncModePopupChrome()
    {
        bool open = ModePopup.IsOpen;
        ModeButton.Classes.Set("open", open);
        ModeChevron.Data = open ? ChevronUp : ChevronDown;
    }

    void Forward(Func<string> message, bool warning) => FeedbackRequested?.Invoke(message, warning);
    void OpenRecognitionSettings() { Leave(); SettingsRequested?.Invoke(); }
    bool OnScreen => IsEffectivelyVisible && TopLevel.GetTopLevel(this) is { IsVisible: true };

    void RequestRefresh()
    {
        dirty = true; if (!OnScreen || queued) return; queued = true;
        Dispatcher.UIThread.Post(() => { queued = false; if (dirty && OnScreen) RefreshSummary(); }, DispatcherPriority.Background);
    }

    void LanguageChanged(object? sender, PropertyChangedEventArgs e) { History.RefreshLanguage(); RefreshSummary(); }
    internal void Refresh() { History.Refresh(); RefreshSummary(); }

    void RefreshSummary()
    {
        dirty = false; DataRefreshes++;
        long count = app.History.Entries.Where(e => e.Status == HistoryStatus.Completed && e.CreatedAt.LocalDateTime.Date == app.Today)
            .Sum(e => (long)e.Text.EnumerateRunes().Count(r => !Rune.IsWhiteSpace(r)));
        string time = count < 120 ? L10n.Format("MainWindow.Seconds", Math.Round(count / 2.0)) : L10n.Format("MainWindow.Minutes", count / 120.0);
        TodaySummary.IsVisible = count > 0 && app.History.IsAvailable && app.History.RetentionDays != 0;
        TodaySummary.Text = L10n.Format("Transcription.TodaySummary", count, time);
        HistoryWarning.IsVisible = app.History.Warning.Length > 0;
        HistoryWarningText.Text = app.History.IsAvailable ? app.History.Warning : L10n.Get("History.HistoryUnavailable") + "\n" + L10n.Get("History.RepairHistory");
        RefreshState();
    }

    internal void RefreshState()
    {
        string shortcut = app.ShortcutText;
        Shortcut.Text = EmptyShortcut.Text = shortcut;

        missingPermissions = app.Permissions is { } probe && PermissionWindow.AnyMissing(probe);
        missingKey = app.ConnectionState == StandbyState.Unconfigured;
        bool warning = missingPermissions || missingKey || app.ConnectionState == StandbyState.Failed;
        bool connecting = !missingPermissions && !missingKey && app.ConnectionState == StandbyState.Connecting;
        bool actionable = missingPermissions || missingKey;

        StatusButton.Classes.Set("warning", warning);
        StatusButton.Classes.Set("neutral", connecting);
        StatusButton.Classes.Set("actionable", actionable);
        ReadyDot.Classes.Set("warning", warning);
        ReadyDot.Classes.Set("neutral", connecting);
        StatusButton.Focusable = actionable;
        KeyboardNavigation.SetIsTabStop(StatusButton, actionable);

        string statusText = missingPermissions ? L10n.Get("Transcription.StatusPermissions")
            : missingKey ? L10n.Get("Transcription.StatusMissingKey")
            : app.ConnectionState switch
            {
                StandbyState.Connecting => L10n.Get("Connection.Connecting"),
                StandbyState.Failed => L10n.Get("Transcription.StatusReconnect"),
                _ => L10n.Get("MainWindow.ReadyLabel"),
            };
        string statusTip = missingPermissions ? L10n.Format("Transcription.StatusPermissionsHint", shortcut)
            : missingKey ? L10n.Format("Transcription.StatusMissingKeyHint", shortcut)
            : app.ConnectionState == StandbyState.Failed ? L10n.Get("Connection.Failed")
            : app.ConnectionState == StandbyState.Connecting ? L10n.Get("Connection.Connecting")
            : statusText + " · " + shortcut;
        ConnectionLabel.Text = statusText;
        ToolTip.SetTip(StatusButton, statusTip);
        AutomationProperties.SetName(StatusButton, actionable ? statusTip : statusText + " · " + shortcut);

        string mode = L10n.Get(app.Config.StreamingOutput
            ? app.Config.Polish ? "Recognition.StreamingPolished" : "Recognition.StreamingVerbatim"
            : app.Config.Polish ? "Recognition.BatchPolished" : "Recognition.BatchVerbatim");
        ModeLabel.Text = app.Config.ContextEnhancement ? L10n.Format("Recognition.ModeWithContext", mode) : mode;
        ModeBusyHint.IsVisible = !app.CanChangeData;

        bool windows = app.Platform == PlatformKind.Windows;
        KeyGuideDescription.Text = L10n.Get(windows ? "Transcription.KeyGuideDescriptionWindows" : "Transcription.KeyGuideDescriptionMac");
        KeyStep2Hint.Text = L10n.Get(windows ? "Transcription.KeyStep2HintWindows" : "Transcription.KeyStep2HintMac");

        int[] keys = ShortcutBinding.Parse(app.Config.Shortcut).Keys;
        bool macPageUp = !windows && keys.Contains(0x21);
        bool macPageDown = !windows && !macPageUp && keys.Contains(0x22);
        MacBookKeyHintBadge.IsVisible = macPageUp || macPageDown;
        MacBookKeyHint.Text = macPageUp ? L10n.Get("Transcription.MacBookPageUpHint")
            : macPageDown ? L10n.Get("Transcription.MacBookPageDownHint")
            : "";

        bool available = app.History.IsAvailable;
        bool empty = app.History.Entries.Count == 0 || !available;
        History.IsVisible = !empty;
        EmptyScroll.IsVisible = empty;

        MissingKeyBanner.IsVisible = !empty && available && missingKey;
        TopBanners.IsVisible = HistoryWarning.IsVisible || MissingKeyBanner.IsVisible;

        UnavailableEmptyLabel.IsVisible = !available;
        OnboardingKeyCard.IsVisible = empty && available && missingKey;
        ReadyEmptyPanel.IsVisible = empty && available && !missingKey;

        EmptyTitle.Text = L10n.Format("Transcription.EmptyTitle", shortcut);
        EmptyDescription.Text = app.History.RetentionDays == 0
            ? L10n.Get("Transcription.ReadyFooter") + "\n" + L10n.Get("History.HistoryOffDescription")
            : L10n.Get("Transcription.ReadyFooter");
    }

    internal void Leave() { ModePopup.IsOpen = false; History.Dismiss(); }
    void Modes_Click(object? sender, RoutedEventArgs e) => ModePopup.IsOpen = !ModePopup.IsOpen;

    void Status_Click(object? sender, RoutedEventArgs e)
    {
        if (missingPermissions) { Leave(); PermissionsRequested?.Invoke(); }
        else if (missingKey) { Leave(); KeySettingsRequested?.Invoke(); }
    }

    void ConfigureKey_Click(object? sender, RoutedEventArgs e) { Leave(); KeySettingsRequested?.Invoke(); }
    void BailianGuide_Click(object? sender, RoutedEventArgs e) => app.OpenBailianApiKeyConsole();

    public void Dispose()
    {
        Leave(); History.Dispose(); Options.Dispose();
        Options.SettingsRequested -= OpenRecognitionSettings;
        History.FeedbackRequested -= Forward;
        app.History.Changed -= RequestRefresh;
        app.SettingsChanged -= RefreshState;
        app.ShortcutChanged -= RefreshState;
        app.ActivityChanged -= RefreshState;
        app.ConnectionChanged -= RefreshState;
        L10n.Instance.PropertyChanged -= LanguageChanged;
    }
}
