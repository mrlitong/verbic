using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Verbic;

internal sealed record PermissionRow(AppPermission Permission, bool Granted, bool HasDivider, Geometry Icon, string Title, string Description, string State, string Action, string ActionName)
{
    public Thickness RowBorder => new(0, 0, 0, HasDivider ? 1 : 0);
}

// macOS only: shown when the head supplies a permission probe. Queries never prompt; each
// button is an explicit request that may show the system prompt and opens the matching
// Privacy & Security pane. The list re-polls every second while open, so grants made in
// System Settings appear without a restart.
public partial class PermissionWindow : Window
{
    internal static readonly AppPermission[] Required = [AppPermission.Accessibility, AppPermission.InputMonitoring, AppPermission.Microphone];
    readonly IPermissionProbe probe;
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(1) };
    PermissionState[] last = [];

    internal PermissionWindow(IPermissionProbe probe)
    {
        this.probe = probe;
        InitializeComponent();
        Refresh(force: true);
        poll.Tick += (_, _) => Refresh(force: false);
        Opened += (_, _) => poll.Start();
        Activated += (_, _) => Refresh(force: false);
        L10n.Instance.PropertyChanged += LanguageChanged;
        Closed += (_, _) => { poll.Stop(); L10n.Instance.PropertyChanged -= LanguageChanged; };
    }

    internal IPermissionProbe Probe => probe;
    internal bool AllGranted => last.All(s => s == PermissionState.Granted);
    internal event Action? StatesChanged;

    // True when the app should show this guide at startup.
    internal static bool AnyMissing(IPermissionProbe probe) => Required.Any(p => probe.State(p) != PermissionState.Granted);

    void LanguageChanged(object? sender, PropertyChangedEventArgs e) => Refresh(force: true);

    internal void Refresh(bool force)
    {
        var states = Required.Select(probe.State).ToArray();
        if (!force && states.SequenceEqual(last)) return;
        last = states;
        Items.ItemsSource = Required.Select((p, i) => Row(p, states[i], i < Required.Length - 1)).ToArray();
        int granted = states.Count(s => s == PermissionState.Granted);
        int missing = Required.Length - granted;
        bool allGranted = missing == 0;
        ProgressText.Text = L10n.Format("Permissions.Progress", granted, Required.Length);
        ProgressBadge.Classes.Set("granted", allGranted);
        ProgressText.Classes.Set("granted", allGranted);
        SummaryWarningDot.IsVisible = !allGranted;
        SummaryGrantedIcon.IsVisible = allGranted;
        Summary.Classes.Set("granted", allGranted);
        Summary.Text = allGranted ? L10n.Get("Permissions.AllGranted") : L10n.Format("Permissions.Remaining", missing);
        DoneButton.Content = L10n.Get(allGranted ? "BackupWindow.Done" : "Permissions.Later");
        DoneButton.IsDefault = allGranted;
        if (Application.Current?.TryFindResource(allGranted ? (object)"Primary" : typeof(Button), out var theme) == true && theme is ControlTheme controlTheme)
            DoneButton.Theme = controlTheme;
        StatesChanged?.Invoke();
    }

    static PermissionRow Row(AppPermission permission, PermissionState state, bool hasDivider)
    {
        var (title, description, iconKey) = permission switch
        {
            AppPermission.Accessibility => (L10n.Get("Permissions.Accessibility"), L10n.Get("Permissions.AccessibilityHint"), "IconPermission"),
            AppPermission.InputMonitoring => (L10n.Get("Permissions.InputMonitoring"), L10n.Get("Permissions.InputMonitoringHint"), "IconKeyboard"),
            _ => (L10n.Get("Permissions.Microphone"), L10n.Get("Permissions.MicrophoneHint"), "IconMicrophone"),
        };
        var icon = (Geometry)Application.Current!.FindResource(iconKey)!;
        string action = state == PermissionState.NotDetermined ? L10n.Get("Permissions.Allow") : L10n.Get("Permissions.OpenSettings");
        return new(permission, state == PermissionState.Granted, hasDivider, icon, title, description,
            state == PermissionState.Granted ? L10n.Get("Permissions.Granted") : L10n.Get("Permissions.Missing"),
            action, L10n.Format("Permissions.ActionName", action, title));
    }

    void Open_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is AppPermission permission) probe.Open(permission);
        Refresh(force: false);
    }

    void Close_Click(object? sender, RoutedEventArgs e) => Close();
    void Drag(object? sender, PointerPressedEventArgs e) { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); }
}
