using System.Diagnostics;
using Avalonia;
using Avalonia.Styling;

namespace Verbic;

// Avalonia follows the system appearance itself when the requested variant is Default; the
// platform's own reading (macOS NSAppearance, from the head) only cross-checks that result and
// never overrides it.
internal sealed class ThemeManager : IDisposable
{
    readonly Application app;
    readonly Func<bool?>? systemIsDark;
    public AppearanceMode Mode { get; private set; } = AppearanceMode.System;
    public bool IsDark { get; private set; }

    // Raised with the new is-dark value after the effective variant changes.
    public event Action<bool>? Changed;

    // systemIsDark: null skips the cross-check.
    public ThemeManager(Application app, Func<bool?>? systemIsDark)
    {
        this.app = app;
        this.systemIsDark = systemIsDark;
        IsDark = app.ActualThemeVariant == ThemeVariant.Dark;
        app.ActualThemeVariantChanged += OnActualThemeVariantChanged;
    }

    public void Apply(AppearanceMode mode)
    {
        Mode = mode;
        app.RequestedThemeVariant = mode switch
        {
            AppearanceMode.Light => ThemeVariant.Light,
            AppearanceMode.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
        Refresh();
    }

    void OnActualThemeVariantChanged(object? sender, EventArgs e) => Refresh();

    void Refresh()
    {
        bool dark = app.ActualThemeVariant == ThemeVariant.Dark;
        if (Mode == AppearanceMode.System && systemIsDark?.Invoke() is bool native && native != dark)
            Trace.WriteLine($"Theme check: Avalonia resolved {(dark ? "Dark" : "Light")} but the platform reports {(native ? "Dark" : "Light")}.");
        if (dark == IsDark) return;
        IsDark = dark;
        Changed?.Invoke(dark);
    }

    public void Dispose() => app.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
}
