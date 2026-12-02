using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Verbic;

internal static partial class PreviewDiagnostics
{
    static IEnumerable<PreviewTarget> HelpTargets()
    {
        // Every section has its own viewport, including the tail of the expanded FAQ.
        // The common runner keeps each window alive across all languages, themes and scales.
        foreach (bool minimum in new[] { false, true })
        foreach (string section in new[] { "start", "permissions", "permissions-missing", "features", "context", "faq", "faq-expanded", "faq-tail", "faq-diagnostics", "privacy" })
        {
            if (Windows && section.StartsWith("permissions")) continue;
            var fixture = NewFixture(busy: true, permissions: section == "permissions-missing"
                ? new FakePermissions(PermissionState.Missing, PermissionState.Granted, PermissionState.Granted) : null);
            UseSettings(fixture, s => s with { Shortcut = "33" });
            yield return new("help-" + section + (minimum ? "-minimum" : ""),
                () => new MainWindow(fixture.State) { Width = minimum ? 988 : 1080, Height = minimum ? 685 : 750 },
                (window, check) =>
                {
                    var w = (MainWindow)window;
                    var h = w.HelpPage;
                    var pack = L10n.Languages.Single(l => l.Culture == L10n.Culture.Name).Messages;
                    check(w.SelectedPage == MainPage.Help && h.IsVisible && w.HelpNav.IsEnabled && !w.Toast.IsVisible,
                        "help: read-only navigation stays available while dictation is busy");
                    check(h.PermissionsSection.IsVisible == !Windows && h.MacPageUp.IsVisible == !Windows && !h.MacPageDown.IsVisible,
                        "help: permission section and MacBook shortcut hint follow the platform");
                    foreach (string key in new[] { "Modes", "Delivery", "Shortcut", "Key" })
                    {
                        var visible = Find<TextBlock>(h, key + (Windows ? "Windows" : "Mac"));
                        var hidden = Find<TextBlock>(h, key + (Windows ? "Mac" : "Windows"));
                        check(visible.IsVisible && !hidden.IsVisible && visible.Text == pack["Help." + key + (Windows ? "Windows" : "Mac")].Text,
                            "help: paired platform text refreshes: " + key);
                    }
                    check(h.CurrentShortcut.Text == L10n.Format("Help.CurrentShortcut", fixture.State.ShortcutText)
                        && h.Version.Text == L10n.Format("Help.Version", TrayMenu.ProductVersion), "help: shortcut and version refresh with language");
                    check(h.GetVisualDescendants().OfType<Expander>().All(e => e.IsExpanded == section.StartsWith("faq-") ),
                        "help: FAQ defaults collapsed and expanded answers survive language changes");
                }, window =>
                {
                    var w = (MainWindow)window;
                    w.ShowHelp();
                    var h = w.HelpPage;
                    foreach (var e in new[] { h.DeliveryFaq, h.RetryFaq, h.ShortcutFaq, h.MigrationFaq, h.DiagnosticsFaq }) e.IsExpanded = section.StartsWith("faq-");
                    Pump();
                    h.HelpScroll.Offset = default;
                    if (section != "start")
                    {
                        Control anchor = section switch
                        {
                            "features" => h.FeaturesCard,
                            "context" => h.ContextHeading,
                            "permissions" or "permissions-missing" => h.PermissionsSection,
                            "faq-diagnostics" => h.DiagnosticsFaq,
                            "faq" or "faq-expanded" => h.FaqCard,
                            "faq-tail" => h.ShortcutFaq,
                            _ => h.PrivacyCard,
                        };
                        // Align the section at the top rather than only revealing its bottom edge.
                        var point = anchor.TranslatePoint(default, (Control)h.HelpScroll.Content!);
                        h.HelpScroll.Offset = new Vector(0, point!.Value.Y);
                    }
                });
        }
    }

    static void HelpBehaviour(Action<bool, string> check)
    {
        var f = NewFixture();
        var w = new MainWindow(f.State);
        w.Show(); w.ShowHelp(); Pump();
        try
        {
            var h = w.HelpPage;
            check(new[] { h.DeliveryFaq, h.RetryFaq, h.ShortcutFaq, h.MigrationFaq, h.DiagnosticsFaq }.All(e => !e.IsExpanded),
                "help: all FAQ answers start collapsed");
            h.DeliveryFaq.IsExpanded = true;
            string language = L10n.Culture.Name;
            L10n.SetLanguage(language == "en" ? "zh-Hant" : "en"); Pump();
            check(h.DeliveryFaq.IsExpanded && (Windows ? h.DeliveryWindows : h.DeliveryMac).Text
                == L10n.Get(Windows ? "Help.DeliveryWindows" : "Help.DeliveryMac"), "help: live language switch preserves expanded answers");
            L10n.SetLanguage(language); Pump();
            Press(w.SettingsNav); Press(w.HelpNav);
            check(w.SelectedPage == MainPage.Help && w.HelpNav.Classes.Contains("selected") && !w.SettingsPage.IsVisible,
                "help: sidebar opens the help page");
            Press(h.ShortcutSettingsButton);
            check(w.SelectedPage == MainPage.Settings, "help: shortcut settings link opens settings");
            w.ShowHelp(); Press(h.DictionaryButton);
            check(w.SelectedPage == MainPage.Dictionary, "help: dictionary link opens dictionary");
            w.ShowHelp(); h.DiagnosticsFaq.IsExpanded = true; Pump(); Press(h.DiagnosticsButton);
            check(w.SelectedPage == MainPage.Performance, "help: diagnostics link opens diagnostics");
            w.ShowHelp(); Press(h.ConsoleButton);
            check(f.OpenedUrls.SequenceEqual([AppState.BailianApiKeyUrl]), "help: console link uses the safe external URL mechanism");
            UseSettings(f, s => s with { Shortcut = "34" }); Pump();
            check(h.CurrentShortcut.Text == L10n.Format("Help.CurrentShortcut", f.State.ShortcutText)
                && h.MacPageDown.IsVisible == !Windows && !h.MacPageUp.IsVisible, "help: committed shortcuts immediately refresh including Fn down hint");
            if (!Windows)
            {
                f.Permissions.States[AppPermission.Microphone] = PermissionState.Missing;
                h.Refresh();
                check(h.PermissionSummary.Text == L10n.Format("Permissions.SummaryMissing", 1), "help: permission summary refreshes after revocation");
                Press(h.PermissionsButton); Pump();
                var guide = w.OwnedWindows.OfType<PermissionWindow>().Single();
                check(ReferenceEquals(guide.Probe, f.Permissions), "help: permission button opens the existing guide");
                guide.Close(); Pump();
            }
        }
        finally { w.State.Exiting = true; w.Close(); }
    }
}
