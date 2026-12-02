using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Verbic;

public partial class HelpView : UserControl, IDisposable
{
    AppState app = null!;
    internal event Action? SettingsRequested, DictionaryRequested, DiagnosticsRequested, PermissionsRequested;

    public HelpView() => InitializeComponent();

    internal void Initialize(AppState state)
    {
        app = state;
        app.SettingsChanged += Refresh;
        app.ShortcutChanged += Refresh;
        app.DataRestored += Refresh;
        L10n.Instance.PropertyChanged += LanguageChanged;
        bool windows = app.Platform == PlatformKind.Windows;
        ModesWindows.IsVisible = DeliveryWindows.IsVisible = ShortcutWindows.IsVisible = KeyWindows.IsVisible = windows;
        ModesMac.IsVisible = DeliveryMac.IsVisible = ShortcutMac.IsVisible = KeyMac.IsVisible = !windows;
        PermissionsSection.IsVisible = !windows && app.Permissions is not null;
        Refresh();
    }

    internal void Refresh()
    {
        CurrentShortcut.Text = L10n.Format("Help.CurrentShortcut", app.ShortcutText);
        var keys = ShortcutBinding.Parse(app.Config.Shortcut).Keys;
        MacPageUp.IsVisible = app.Platform == PlatformKind.MacOS && keys.Contains(0x21);
        MacPageDown.IsVisible = app.Platform == PlatformKind.MacOS && !MacPageUp.IsVisible && keys.Contains(0x22);
        Version.Text = L10n.Format("Help.Version", TrayMenu.ProductVersion);
        if (app.Permissions is { } probe)
        {
            int missing = PermissionWindow.Required.Count(p => probe.State(p) != PermissionState.Granted);
            PermissionSummary.Text = missing == 0 ? L10n.Get("Permissions.SummaryGranted") : L10n.Format("Permissions.SummaryMissing", missing);
        }
    }

    void LanguageChanged(object? sender, PropertyChangedEventArgs e) => Refresh();
    void Settings_Click(object? sender, RoutedEventArgs e) => SettingsRequested?.Invoke();
    void Dictionary_Click(object? sender, RoutedEventArgs e) => DictionaryRequested?.Invoke();
    void Diagnostics_Click(object? sender, RoutedEventArgs e) => DiagnosticsRequested?.Invoke();
    void Permissions_Click(object? sender, RoutedEventArgs e) => PermissionsRequested?.Invoke();
    void Console_Click(object? sender, RoutedEventArgs e) => app.OpenBailianApiKeyConsole();

    public void Dispose()
    {
        app.SettingsChanged -= Refresh;
        app.ShortcutChanged -= Refresh;
        app.DataRestored -= Refresh;
        L10n.Instance.PropertyChanged -= LanguageChanged;
    }
}
