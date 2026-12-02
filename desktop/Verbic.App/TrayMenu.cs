using System.ComponentModel;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace Verbic;

internal enum TrayAction { Home, Dictionary, Settings, LastResult, Help, Exit }

// Menu-bar status item (macOS) or notification-area icon (Windows) with the native menu; items
// mirror the WPF TrayMenu. The head supplies the icon image, whether it is a template and whether a
// left click opens the main window (AppPlatform.TrayIcon).
internal sealed class TrayMenu : IDisposable
{
    readonly Func<bool> hasResult;
    readonly Func<string>? toolTip;
    readonly AppState? state;
    readonly TrayIcon icon;
    readonly NativeMenu menu = new();
    readonly NativeMenuItem lastResult, version;
    readonly Dictionary<NativeMenuItem, string> keys = new();
    NativeMenuItem microphone = new();
    readonly NativeMenuItem update = new();
    IReadOnlyList<MicrophoneChoice>? shownChoices;
    string? shownStatus;

    public event Action<TrayAction>? ActionRequested;
    // A left click on the icon (TrayIconImage.ClickOpensMain); the menu opens on a right click.
    public event Action? OpenRequested;

    // toolTip: the app's title with the shortcut, or why the shortcut is unavailable.
    // state: the app's, whose changes can change hasResult (a finished or started recording, a removed
    // history entry, a restore); "last result" follows them, since Avalonia raises NativeMenu.Opening
    // for the macOS menu but not for its Win32 tray menu (WPF refreshed the item as the menu opened).
    public TrayMenu(Application app, TrayIconImage image, Func<bool> hasResult, Func<string>? toolTip = null, AppState? state = null)
    {
        this.hasResult = hasResult;
        this.toolTip = toolTip;
        this.state = state;
        Add("TrayMenu.Open", TrayAction.Home);
        Add("TrayMenu.Dictionary", TrayAction.Dictionary);
        menu.Add(new NativeMenuItemSeparator());
        Add("TrayMenu.Settings", TrayAction.Settings);
        menu.Add(microphone);
        lastResult = Add("TrayMenu.LastResult", TrayAction.LastResult);
        Add("Help.Title", TrayAction.Help);
        menu.Add(new NativeMenuItemSeparator());
        version = new NativeMenuItem { IsEnabled = false };
        menu.Add(version);
        Add("TrayMenu.Exit", TrayAction.Exit);
        menu.NeedsUpdate += NeedsUpdate;
        menu.Opening += (_, _) => RefreshLastResult();

        // Avalonia.Native passes the tool tip to AppKit on attach and throws on null, so it must be set first.
        using (var stream = image.Open())
            icon = new TrayIcon { Icon = new WindowIcon(stream), Menu = menu, ToolTipText = L10n.Get("MainWindow.Title"), IsVisible = true };
        // A template image lets the menu bar tint the glyph for light, dark and highlighted states.
        if (image.IsTemplate) MacOSProperties.SetIsTemplateIcon(icon, true);
        if (image.ClickOpensMain) icon.Clicked += (_, _) => OpenRequested?.Invoke();
        TrayIcon.SetIcons(app, [icon]);
        L10n.Instance.PropertyChanged += LanguageChanged;
        if (state is not null)
        {
            update.Click += async (_, _) => { if (state.ApplyUpdate is { } apply) await apply(); };
            state.UpdatesChanged += RefreshActivity;
            state.ActivityChanged += RefreshActivity;
            state.MicrophonesChanged += DevicesChanged;
            state.SettingsChanged += RefreshMicrophones;
            state.History.Changed += RefreshLastResult;
            state.DataRestored += RefreshLastResult;
        }
        RefreshState();

        NativeMenuItem Add(string key, TrayAction action)
        {
            var item = new NativeMenuItem();
            item.Click += (_, _) => ActionRequested?.Invoke(action);
            keys[item] = key;
            menu.Add(item);
            return item;
        }
    }

    internal static string ProductVersion => Assembly.GetEntryAssembly()!.GetName().Version!.ToString(3);
    internal NativeMenu Menu => menu;
    internal TrayIcon Icon => icon;

    internal void RefreshState()
    {
        RefreshActivity();
        RefreshMicrophones();
        foreach (var (item, key) in keys) item.Header = L10n.Get(key);
        // The product version is the head's (the entry assembly), which also stamps the macOS bundle.
        RefreshToolTip();
    }

    internal void RefreshLastResult() => lastResult.IsEnabled = hasResult();

    // Cheap enough for a polling timer: the shortcut becomes available once permission is granted.
    internal void RefreshToolTip()
    {
        string text = toolTip?.Invoke() ?? L10n.Get("MainWindow.Title");
        if (icon.ToolTipText != text) icon.ToolTipText = text;
    }

    internal string? ToolTip => icon.ToolTipText;

    void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    { state?.RelocalizeMicrophones(); RefreshState(); }

    void NeedsUpdate(object? sender, EventArgs e)
    {
        state?.RefreshMicrophonesForMenu();
        RefreshState();
    }

    void DevicesChanged() { RefreshActivity(); RefreshMicrophones(); }

    void RefreshActivity()
    {
        RefreshLastResult();
        if (state?.UpdateStage == UpdateStage.Ready)
        {
            if (!menu.Items.Contains(update)) menu.Items.Insert(menu.Items.IndexOf(version) + 1, update);
            update.Header = L10n.Get("Update.Restart") + " · " + state.UpdateVersion;
            update.IsEnabled = state.CanInstallUpdate;
            version.Header = state.UpdateMessage;
        }
        else
        {
            if (menu.Items.Contains(update)) menu.Items.Remove(update);
            version.Header = L10n.Get("TrayMenu.Version") + ProductVersion;
        }
        bool enabled = state is not null && state.MicrophonesReady && state.CanEditRecognition && !state.Exiting;
        // AppKit validates submenu parents differently from leaves. Replace only this item;
        // mutating Menu on an already-exported item also leaves stale exporter subscriptions.
        bool submenu = state?.Platform != PlatformKind.MacOS || enabled;
        if ((microphone.Menu is not null) != submenu)
        {
            var replacement = new NativeMenuItem { Header = L10n.Get("TrayMenu.SelectMicrophone"), IsEnabled = enabled };
            if (submenu)
            {
                replacement.Menu = new NativeMenu();
                replacement.Menu.NeedsUpdate += NeedsUpdate;
            }
            menu.Items[4] = microphone = replacement;
            shownChoices = null; shownStatus = null;
            RefreshMicrophones();
        }
        microphone.IsEnabled = enabled;
    }

    void RefreshMicrophones()
    {
        microphone.Header = L10n.Get("TrayMenu.SelectMicrophone");
        if (microphone.Menu is not { } submenu) return;
        var choices = state?.MicrophoneChoices ?? Array.Empty<MicrophoneChoice>();
        string? status = state?.MicrophoneListError is not null ? L10n.Get("TrayMenu.MicrophonesFailed")
            : state?.HasMicrophones != true ? L10n.Get("TrayMenu.NoMicrophones") : null;
        if (!ReferenceEquals(choices, shownChoices) || status != shownStatus)
        {
            submenu.Items.Clear();
            if (status is not null) submenu.Add(new NativeMenuItem(status) { IsEnabled = false });
            foreach (var choice in choices)
            {
                var item = new NativeMenuItem(choice.Name) { ToggleType = MenuItemToggleType.Radio, IsEnabled = choice.Available };
                item.Click += (_, _) =>
                {
                    try { state?.SelectTrayMicrophone(choice); }
                    finally { RefreshMicrophones(); } // Win32 toggles before Click, including on failed saves.
                };
                submenu.Add(item);
            }
            shownChoices = choices; shownStatus = status;
        }
        int offset = status is null ? 0 : 1;
        for (int i = 0; i < choices.Count; i++)
            ((NativeMenuItem)submenu.Items[i + offset]).IsChecked = choices[i].Id == state?.Config.MicrophoneId;
    }

    public void Dispose()
    {
        L10n.Instance.PropertyChanged -= LanguageChanged;
        if (state is not null)
        {
            state.UpdatesChanged -= RefreshActivity;
            state.ActivityChanged -= RefreshActivity;
            state.MicrophonesChanged -= DevicesChanged;
            state.SettingsChanged -= RefreshMicrophones;
            state.History.Changed -= RefreshLastResult;
            state.DataRestored -= RefreshLastResult;
        }
        icon.IsVisible = false;
        icon.Dispose();
    }
}
