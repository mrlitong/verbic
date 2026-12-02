using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Verbic;

internal static partial class PreviewDiagnostics
{
    // Use Avalonia's actual recursive container conversion, including two-way radio binding.
    static Control NativeRow(NativeMenuItemBase item)
    {
        var type = typeof(NativeMenu).Assembly.GetType("Avalonia.Controls.NativeMenuBarPresenter")!;
        var method = type.GetMethod("CreateContainerForNativeItem", BindingFlags.Static | BindingFlags.NonPublic)!;
        var row = (Control)method.Invoke(null, [item, 0, null])!;
        row.DataContext = item;
        return row;
    }
    static MenuFlyoutPresenter NativePresenter(NativeMenu menu)
    {
        var presenter = new MenuFlyoutPresenter { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        foreach (var item in menu.Items) presenter.Items.Add(NativeRow(item));
        return presenter;
    }
    static StackPanel SubmenuRows(NativeMenu menu)
    {
        var panel = new StackPanel();
        foreach (var item in menu.Items) panel.Children.Add(NativeRow(item));
        return panel;
    }
    static void NeedsUpdate(NativeMenu menu)
    {
        typeof(INativeMenuExporterEventsImplBridge).GetMethod("RaiseNeedsUpdate")!.Invoke(menu, null);
        Pump();
    }
    sealed class WatchProbe : IDisposable
    {
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }
    static void TrayMicrophoneBehaviour(Action<bool, string> check)
    {
        var f = NewFixture();
        var w = OpenSettings(f);
        using var tray = new TrayMenu(Application.Current!, preview.TrayIcon, () => false, state: f.State);
        NativeMenuItem Parent() => (NativeMenuItem)tray.Menu.Items[4];
        NativeMenuItem Device(string? id) => Parent().Menu!.Items.OfType<NativeMenuItem>()
            .Single(i => i.Header == f.State.MicrophoneChoices.Single(d => d.Id == id).Name);
        if (Windows)
        {
            var presenter = NativePresenter(tray.Menu);
            var host = new Window { Content = presenter, Width = 400, Height = 350 };
            host.Show(); Pump();
            var parent = (MenuItem)presenter.Items[4]!;
            parent.IsSubMenuOpen = true; Pump();
            var popup = parent.GetVisualDescendants().OfType<Popup>().Single();
            check(popup.IsOpen && parent.ContainerFromIndex(1) is MenuItem, "microphone menu: actual submenu template opens and creates recursive device containers");
            var device = (MenuItem)parent.ContainerFromIndex(1)!;
            failSaves = true;
            var handler = new Avalonia.Controls.Platform.DefaultMenuInteractionHandler(true);
            typeof(Avalonia.Controls.Platform.DefaultMenuInteractionHandler).GetMethod("Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(handler, [device]);
            failSaves = false;
            check(f.State.Config.MicrophoneId is null && Device(null).IsChecked && !Device("usb").IsChecked,
                "microphone menu: real Win32 radio conversion and interaction roll back failed save");
            host.Close();
        }
        var box = Find<ComboBox>(w, "Microphones");
        var choices = box.ItemsSource;
        var firstItem = Device(null);
        f.State.RefreshMicrophones();
        check(ReferenceEquals(choices, box.ItemsSource) && ReferenceEquals(firstItem, Device(null)), "microphone menu: unchanged refresh retains both list and menu items");
        w.SettingsPage.TestMicrophone_Click(null, new RoutedEventArgs());
        var source = f.Sources.Single();
        f.State.RefreshMicrophones();
        check(!source.Disposed && w.SettingsPage.MicrophoneTest.IsRunning, "microphone menu: ordinary refresh preserves explicit test");
        failSaves = true;
        Device("usb").IsChecked = true; // Win32 sets this before delivering Click.
        Click(Device("usb"));
        failSaves = false;
        check(f.State.Config.MicrophoneId is null && Device(null).IsChecked && !Device("usb").IsChecked
            && !source.Disposed && w.SettingsPage.MicrophoneTest.IsRunning,
            "microphone menu: failed save restores radio state and preserves test");
        Click(Device("usb"));
        check(f.State.Config.MicrophoneId == "usb" && Persisted(f).MicrophoneId == "usb"
            && box.SelectedItem is MicrophoneChoice { Id: "usb" } && source.Disposed && !w.SettingsPage.MicrophoneTest.IsRunning
            && f.Sources.Count == 1, "microphone menu: successful save synchronizes settings and stops test without reopening hardware");
        denySaves = true;
        Click(Device("airpods"));
        denySaves = false;
        check(f.State.Config.MicrophoneId == "usb" && Device("usb").IsChecked && !Device("airpods").IsChecked,
            "microphone menu: access denial leaves saved device and radio state unchanged");
        var originalDefault = Device(null).Header;
        f.Devices.DefaultName = "Changed system input";
        f.State.RefreshMicrophones();
        check(Device(null).Header != originalDefault && f.State.Config.MicrophoneId == "usb", "microphone menu: system default name changes without selecting it");
        f.Devices.DefaultAvailable = false; f.State.RefreshMicrophones();
        check(!Device(null).IsEnabled && Device("usb").IsChecked, "microphone menu: unavailable default does not replace explicit selection");
        f.Devices.DefaultAvailable = true; f.State.RefreshMicrophones();
        foreach (var activity in new[] { SettingsActivity.Shortcut, SettingsActivity.Connection })
        {
            f.State.BeginSettingsActivity(activity);
            check(!Parent().IsEnabled && (Windows || Parent().Menu is null), "microphone menu: busy parent disabled for " + activity);
            f.State.SelectTrayMicrophone(f.State.MicrophoneChoices.First());
            check(f.State.Config.MicrophoneId == "usb", "microphone menu: stale click rejected during " + activity);
            f.State.EndSettingsActivity(activity);
        }
        f.State.BeginDataTransfer();
        check(!Parent().IsEnabled && (Windows || Parent().Menu is null), "microphone menu: transfer and diagnostics disable parent");
        f.State.EndDataTransfer();
        var dictation = new FakeDictation(false); f.State.Dictation = dictation;
        check(!Parent().IsEnabled, "microphone menu: recording or recognition disables parent");
        dictation.IsIdle = true; dictation.Raise();
        check(Parent().IsEnabled && Parent().Menu is not null && Device("usb").IsChecked, "microphone menu: idle restores subtree and selection");
        f.Devices.Connected = false;
        NeedsUpdate(tray.Menu);
        check(Parent().Menu!.Items.Count == 2 && Device("usb") is { IsEnabled: false, IsChecked: true }
            && box.SelectedItem is MicrophoneChoice { Id: "usb", Available: false }, "microphone menu: no hardware keeps disabled selected disconnected device beside empty status");
        f.Devices.Fails = true; NeedsUpdate(tray.Menu);
        check(Parent().Menu!.Items.Count == 1 && Parent().Menu!.Items[0] is NativeMenuItem { IsEnabled: false, IsChecked: false }, "microphone menu: enumeration failure has one disabled status");
        f.Devices.Fails = false; f.Devices.Connected = true;
        NeedsUpdate(tray.Menu);
        Click(Device(null));
        check(f.State.Config.MicrophoneId is null && Device(null).IsChecked, "microphone menu: reconnect and return to system default");
        foreach (var language in L10n.Languages)
        {
            L10n.SetLanguage(language.Culture); Pump();
            check(Parent().Header == language.Messages["TrayMenu.SelectMicrophone"].Text
                && Device(null).Header == L10n.Format("Microphone.DefaultDevice", f.Devices.DefaultName),
                language.Culture + ": existing microphone menu title and default name refresh immediately");
            f.Devices.Fails = true; f.State.RefreshMicrophones();
            check(((NativeMenuItem)Parent().Menu!.Items[0]).Header == language.Messages["TrayMenu.MicrophonesFailed"].Text,
                language.Culture + ": microphone failure uses reviewed translation");
            f.Devices.Fails = false; f.State.RefreshMicrophones();
        }
        L10n.SetLanguage("zh-Hans");
        w.Hide(); denySaves = true; Click(Device("usb")); denySaves = false;
        check(!w.IsVisible && f.State.Config.MicrophoneId is null, "microphone menu: background save failure never reveals main window");
        CloseSettings(w);
    }

    static void MicrophoneRefreshBehaviour(Action<bool, string> check)
    {
        void Await(Func<bool> done)
        {
            var budget = System.Diagnostics.Stopwatch.StartNew();
            while (!done() && budget.Elapsed < TimeSpan.FromSeconds(10)) { Pump(); Thread.Sleep(1); }
            if (!done()) throw new TimeoutException("Microphone refresh test did not complete");
            Pump();
        }
        var f = NewFixture();
        using var firstEntered = new ManualResetEventSlim();
        using var firstRelease = new ManualResetEventSlim();
        using var secondEntered = new ManualResetEventSlim();
        using var secondRelease = new ManualResetEventSlim();
        using var lateEntered = new ManualResetEventSlim();
        using var lateRelease = new ManualResetEventSlim();
        int reads = 0;
        f.Devices.ReadOverride = () =>
        {
            int read = Interlocked.Increment(ref reads);
            var entered = read == 1 ? firstEntered : secondEntered;
            var release = read == 1 ? firstRelease : secondRelease;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Controlled device read was not released");
            string name = read == 1 ? "Obsolete default" : "Latest default";
            return [new(null, name) { DefaultDeviceName = name }, new("latest", name)];
        };
        var probe = new WatchProbe(); Action? notify = null;
        using var subscription = new MicrophoneRefreshSubscription(f.State, callback => { notify = callback; return probe; });
        try
        {
            Await(() => firstEntered.IsSet);
            check(!f.State.MicrophonesReady && !subscription.Completion.IsCompleted, "microphone refresh: startup returns while enumeration runs off the UI thread");
            subscription.Request(); subscription.Request(); subscription.Request();
            firstRelease.Set(); Await(() => secondEntered.IsSet);
            check(!f.State.MicrophonesReady && reads == 2, "microphone refresh: invalidated first result is skipped and burst has one rerun");
            f.State.SavePreference(f.State.Config with { MicrophoneId = "latest" });
            L10n.SetLanguage("en"); f.State.RelocalizeMicrophones();
            check(reads == 2, "microphone refresh: language and configuration changes never query hardware");
            secondRelease.Set(); Await(() => subscription.Completion.IsCompleted);
            check(f.State.MicrophonesReady && f.State.MicrophoneChoices[0].Name == L10n.Format("Microphone.DefaultDevice", "Latest default")
                && f.State.MicrophoneChoices.Single(d => d.Id == "latest").Available && f.State.Config.MicrophoneId == "latest",
                "microphone refresh: completion uses current language and selection, not request-time state");
            f.Devices.ReadOverride = null;
            int before = f.Devices.Calls;
            Task.Run(() => { notify!(); notify(); notify(); }).GetAwaiter().GetResult();
            Await(() => f.Devices.Calls == before + 1 && subscription.Completion.IsCompleted);
            check(f.Devices.Calls == before + 1, "microphone notifications: burst coalesces into one background enumeration");
            f.Devices.Fails = true; subscription.Request(); Await(() => subscription.Completion.IsCompleted);
            check(f.State.MicrophoneListError is not null, "microphone refresh: background query failure reaches UI error state");
            f.Devices.Fails = false; subscription.Request(); Await(() => subscription.Completion.IsCompleted);
            var last = f.State.MicrophoneChoices;
            f.Devices.ReadOverride = () =>
            {
                lateEntered.Set();
                if (!lateRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Late read was not released");
                return [];
            };
            subscription.Request(); Await(() => lateEntered.IsSet);
            subscription.Dispose();
            check(probe.Disposed && !subscription.Completion.IsCompleted, "microphone refresh: disposal unregisters without waiting for an uncancellable native read");
            lateRelease.Set(); Await(() => subscription.Completion.IsCompleted);
            check(ReferenceEquals(last, f.State.MicrophoneChoices), "microphone refresh: late completion after disposal cannot alter UI state");
            before = f.Devices.Calls; notify!(); Pump();
            check(f.Devices.Calls == before, "microphone notifications: callbacks after disposal do not enumerate");
        }
        finally { firstRelease.Set(); secondRelease.Set(); lateRelease.Set(); L10n.SetLanguage("zh-Hans"); }
        var failed = NewFixture();
        using var failedWatch = new MicrophoneRefreshSubscription(failed.State, _ => throw new COMException("Registration failed"));
        Await(() => failedWatch.Completion.IsCompleted);
        check(failed.State.HasMicrophones && failed.State.MicrophoneListError is null && failed.State.MicrophonesReady,
            "microphone notifications: registration failure still publishes usable devices");
    }

    static IEnumerable<PreviewTarget> TrayMicrophoneTargets()
    {
        if (!Windows) yield break; // AppKit menus are not Avalonia visuals.
        foreach (string scenario in new[] { "default", "device", "disconnected", "empty", "empty-disconnected", "unavailable-default", "failed", "busy", "many", "long" })
        {
            var f = NewFixture();
            if (scenario is "device" or "disconnected") UseSettings(f, s => s with { MicrophoneId = scenario == "device" ? "usb" : "gone" });
            if (scenario is "empty" or "empty-disconnected") f.Devices.Connected = false;
            if (scenario == "empty-disconnected") UseSettings(f, s => s with { MicrophoneId = "gone" });
            if (scenario == "unavailable-default") f.Devices.DefaultAvailable = false;
            if (scenario == "long") f.Devices.DefaultName = "USB Conference Microphone — External Audio Interface";
            if (scenario == "failed") f.Devices.Fails = true;
            if (scenario == "busy") f.State.BeginDataTransfer();
            if (scenario == "many") f.Devices.Many = true;
            f.State.RefreshMicrophones();
            TrayMenu? tray = null;
            yield return new("tray-microphone-" + scenario, () =>
            {
                tray = new TrayMenu(Application.Current!, preview.TrayIcon, () => true, state: f.State);
                var window = new Window { Width = 920, Height = 680 };
                window.Closed += (_, _) => tray.Dispose();
                return window;
            }, (window, check) =>
            {
                var root = (StackPanel)window.Content!;
                var presenter = (MenuFlyoutPresenter)root.Children[0];
                var parent = (MenuItem)presenter.Items[4]!;
                parent.ApplyTemplate();
                check(parent.GetVisualDescendants().OfType<Panel>().Single(p => p.Name == "ToggleSpace").IsVisible == false,
                    scenario + ": root menu has no check gutter");
                check(parent.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(p => p.Name == "SubmenuArrow").IsVisible,
                    scenario + ": submenu arrow visible");
                check(parent.IsEnabled == (scenario != "busy"), scenario + ": parent gate");
            }, window =>
            {
                tray!.RefreshState();
                // A composed offscreen view of root and submenu, using the real exporter containers.
                // Live popup opening is checked separately; this composition includes its full surface in the raster.
                var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
                row.Children.Add(NativePresenter(tray.Menu));
                if (scenario != "busy")
                {
                    var submenu = ((NativeMenuItem)tray.Menu.Items[4]).Menu!;
                    var border = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(4),
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                        Child = new ScrollViewer { MaxHeight = 480, Content = SubmenuRows(submenu) } };
                    border.Bind(Border.BackgroundProperty, window.GetResourceObservable("Surface"));
                    border.Bind(Border.BorderBrushProperty, window.GetResourceObservable("Line"));
                    row.Children.Add(border);
                }
                window.Content = row;
                window.UpdateLayout();
                if (row.Children.Count > 1) row.Children[1].Margin = new Thickness(0, ((MenuItem)((MenuFlyoutPresenter)row.Children[0]).Items[4]!).Bounds.Y, 0, 0);
            });
        }
    }
}
