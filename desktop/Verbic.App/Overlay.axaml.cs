using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Verbic;

// Shared obsidian glass recording capsule used by both heads through DictationHost.
public partial class Overlay : Window
{
    internal const double NormalWidth = 268, NormalHeight = 64, MaxDynamicWidth = 460;
    readonly Border[] bars = new Border[18];
    readonly double[] levels = new double[9];
    readonly DispatcherTimer animationTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    readonly DispatcherTimer hintTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    readonly FloatingWindowPorts platform;
    string? displayKey;
    internal bool Active => IsVisible && Capsule.IsHitTestVisible;
    bool processingHint;
    long hintStarted;
    internal TimeProvider HintClock { get; init; } = TimeProvider.System;
    CancellationTokenSource? fade;
    double activityPhase;
    bool ReduceMotion => platform.ReduceMotion?.Invoke() == true;
    OverlayState state;
    bool microphoneWarning, cancelling;
    double level;
    public event Action? FinishRequested;
    public event Action? CancelRequested;

    // Offscreen previews and checks: no timers, transitions, fades or platform window calls, so
    // captures are deterministic and nothing reaches the desktop.
    internal bool Offscreen { get; init; }

    internal Overlay(FloatingWindowPorts platform)
    {
        this.platform = platform;
        InitializeComponent();
        var centerJade = Color.Parse("#2DD4BF");
        var edgeWhite = Colors.White;
        for (int i = 0; i < bars.Length; i++)
        {
            int distance = i < 9 ? 8 - i : i - 9;
            double ratio = distance / 8.0;
            var barColor = Color.FromRgb(
                (byte)Math.Round(centerJade.R + (edgeWhite.R - centerJade.R) * ratio),
                (byte)Math.Round(centerJade.G + (edgeWhite.G - centerJade.G) * ratio),
                (byte)Math.Round(centerJade.B + (edgeWhite.B - centerJade.B) * ratio));
            bars[i] = new Border
            {
                Width = 3, Height = 2, CornerRadius = new CornerRadius(1.5), Background = new SolidColorBrush(barColor),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, i == bars.Length - 1 ? 0 : 3, 0),
            };
            Waveform.Children.Add(bars[i]);
        }
        animationTimer.Tick += (_, _) =>
        {
            if (state == OverlayState.Recording) AdvanceWaveform();
            else { activityPhase += .05 / 2.8; AdvanceActivity(activityPhase); }
        };
        hintTimer.Tick += (_, _) => ExpireProcessingHint();
        L10n.Instance.PropertyChanged += LanguageChanged;
        Closed += (_, _) => { animationTimer.Stop(); hintTimer.Stop(); fade?.Cancel(); L10n.Instance.PropertyChanged -= LanguageChanged; };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty) return;
        if (!IsVisible) ClearProcessingHint();
        UpdateAnimation();
    }

    public void Present(OverlayState next)
    {
        if (!PrepareToPresent(next)) return;
        bool returning = IsVisible;
        Capsule.IsHitTestVisible = true;
        _ = Animate(revealing: true, immediate: returning);
        Show();
    }

    // Everything Present does before showing: the state, the placement and, for a hidden capsule,
    // the platform window behaviour (the Windows window checks run it on a hidden capsule).
    // False when the capsule is already shown.
    internal bool PrepareToPresent(OverlayState next)
    {
        SetState(next);
        PositionAtCursorDisplay();
        if (Active) return false;
        if (!Offscreen) platform.Apply(this);
        return true;
    }

    internal void PositionAtCursorDisplay(bool force = true)
    {
        if (Offscreen) return;
        PositionAtPointer(platform.Pointer(), force);
    }

    internal void PositionAtPointer(PixelPoint? pointer, bool force)
    {
        if (FloatingPlacement.Follow(ref displayKey, pointer, point => FloatingDisplay.Of(Screens.ScreenFromPoint(point)),
            FloatingDisplay.Of(Screens.Primary), force) is { } display)
            Position = FloatingPlacement.Capsule(display.WorkingArea, FloatingPlacement.Scale(platform, display, DesktopScaling), new Size(Width, Height));
    }

    public void Retire()
    {
        if (!Active) return;
        Capsule.IsHitTestVisible = false;
        CancelButton.IsEnabled = FinishButton.IsEnabled = BusyCancelButton.IsEnabled = ReconnectFinishButton.IsEnabled = false;
        hintTimer.Stop();
        _ = Animate(revealing: false);
    }

    async Task Animate(bool revealing, bool immediate = false)
    {
        double from = revealing ? 0 : Capsule.Opacity;
        fade?.Cancel();
        using var current = new CancellationTokenSource();
        fade = current;
        double to = revealing ? 1 : 0;
        if (!immediate && !Offscreen && !ReduceMotion)
        {
            Capsule.Opacity = from;
            await Fade(from, to).RunAsync(Capsule, current.Token);
        }
        if (current.IsCancellationRequested) return;
        Capsule.Opacity = to;
        fade = null;
        if (!revealing) Hide();
    }

    // Only the text and adaptive width update on language switches, so a pressed button is never re-enabled.
    internal void RefreshLanguage()
    {
        Status.Text = cancelling ? L10n.Get("Overlay.Cancelling") : processingHint ? L10n.Get("Overlay.PreviousProcessing") : StatusText(state);
        MicrophoneWarning.Text = ReconnectMicrophoneWarning.Text = L10n.Get("Overlay.NoSound");
        ConnectingActivity.IsVisible = !cancelling && !processingHint && state == OverlayState.Connecting;
        ProcessingActivity.IsVisible = !cancelling && !processingHint && state is OverlayState.Finishing or OverlayState.Retrying;
        UpdateMicrophoneWarning();
    }

    void LanguageChanged(object? sender, PropertyChangedEventArgs e) => RefreshLanguage();

    static string StatusText(OverlayState state) => state switch
    {
        OverlayState.Connecting => L10n.Get("Overlay.Connecting"),
        OverlayState.Recording => L10n.Get("Overlay.Listening"),
        OverlayState.Retrying => L10n.Get("Overlay.Retrying"),
        OverlayState.Finishing => L10n.Get("Overlay.Finishing"),
        OverlayState.Reconnecting => L10n.Get("Overlay.Reconnecting"),
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    internal void SetState(OverlayState next)
    {
        ClearProcessingHint();
        state = next; cancelling = false;
        BusyCancelButton.IsVisible = true;
        if (next is not (OverlayState.Recording or OverlayState.Reconnecting)) microphoneWarning = false;
        bool recording = next == OverlayState.Recording;
        RecordingControls.IsVisible = recording;
        StatusControls.IsVisible = !recording;
        ReconnectFinishButton.IsVisible = next == OverlayState.Reconnecting;
        CancelButton.IsEnabled = FinishButton.IsEnabled = BusyCancelButton.IsEnabled = ReconnectFinishButton.IsEnabled = true;
        RefreshLanguage();
        level = 0; Array.Clear(levels);
        foreach (var bar in bars) SetHeight(bar, 2, animate: false);
        UpdateAnimation();
    }

    public void ShowProcessingHint()
    {
        processingHint = true;
        hintStarted = HintClock.GetTimestamp();
        Status.MaxWidth = MaxDynamicWidth - 116;
        Status.TextWrapping = TextWrapping.Wrap;
        hintTimer.Stop();
        if (!Offscreen) hintTimer.Start();
        RefreshLanguage();
        if (!Offscreen) PositionAtCursorDisplay();
    }

    internal void ExpireProcessingHint()
    {
        if (processingHint && HintClock.GetElapsedTime(hintStarted) >= TimeSpan.FromSeconds(4)) ClearProcessingHint();
    }

    internal void ClearProcessingHint()
    {
        hintTimer.Stop();
        if (!processingHint) return;
        processingHint = false;
        Status.MaxWidth = double.PositiveInfinity;
        Status.TextWrapping = TextWrapping.NoWrap;
        RefreshLanguage();
        if (!Offscreen) PositionAtCursorDisplay();
    }

    public void SetMicrophoneWarning(bool visible)
    {
        microphoneWarning = visible;
        UpdateMicrophoneWarning();
    }

    void UpdateMicrophoneWarning()
    {
        NoSoundPanel.IsVisible = MicrophoneWarning.IsVisible = !cancelling && microphoneWarning && state == OverlayState.Recording;
        Waveform.IsVisible = !MicrophoneWarning.IsVisible;
        bool reconnecting = !cancelling && !processingHint && state == OverlayState.Reconnecting;
        StatusWarningDot.IsVisible = reconnecting;
        bool combinedNoSound = reconnecting && microphoneWarning;
        ReconnectSeparator.IsVisible = ReconnectMicrophoneWarning.IsVisible = combinedNoSound;
        var warning = state == OverlayState.Reconnecting ? ReconnectMicrophoneWarning : MicrophoneWarning;
        AutomationProperties.SetName(Capsule, microphoneWarning && !cancelling && !processingHint
            ? L10n.Format("Overlay.NoSoundStatus", Status.Text, warning.Text) : Status.Text);
        UpdateDimensions();
    }

    void UpdateDimensions()
    {
        Height = NormalHeight;
        double width = NormalWidth;
        if (processingHint || (!cancelling && microphoneWarning && state == OverlayState.Reconnecting))
        {
            foreach (var element in StatusRow.GetSelfAndVisualDescendants().OfType<Layoutable>()) element.InvalidateMeasure();
            StatusRow.Measure(Size.Infinity);
            // 24 (window margin) + 16 (capsule padding) + 48 (cancel & finish buttons) + 28 (14px breathing room on each side) = 116 DIP
            width = Math.Clamp(Math.Ceiling(StatusRow.DesiredSize.Width + 116), NormalWidth, MaxDynamicWidth);
        }
        if (processingHint)
            Height = Math.Max(NormalHeight, Math.Ceiling(StatusRow.DesiredSize.Height) + 32);
        bool changed = Math.Abs(Width - width) > .01;
        Width = width;
        if (changed && !Offscreen) PositionAtCursorDisplay();
    }

    void UpdateAnimation()
    {
        animationTimer.Stop();
        activityPhase = .35;
        ConnectingActivity.SetPhase(activityPhase);
        ProcessingActivity.SetPhase(activityPhase);
        if (IsVisible && !Offscreen && !cancelling) animationTimer.Start();
    }

    internal void AdvanceActivity(double phase)
    {
        // Read while shown so a system preference change takes effect during recognition too.
        double next = ReduceMotion ? .35 : phase;
        ConnectingActivity.SetPhase(next);
        ProcessingActivity.SetPhase(next);
    }

    internal static Animation Fade(double from, double to) => new()
    {
        Duration = TimeSpan.FromMilliseconds(140),
        FillMode = FillMode.Forward,
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, from) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, to) } },
        },
    };

    public void Meter(float value) => level = Math.Clamp(value * 5, 0, 1);

    internal void AdvanceWaveform()
    {
        // Recent real microphone levels spread from the centre; silence settles to small dots.
        Array.Copy(levels, 0, levels, 1, levels.Length - 1);
        levels[0] = Math.Sqrt(level);
        bool animate = !Offscreen && !ReduceMotion;
        for (int i = 0; i < bars.Length; i++)
        {
            int distance = i < 9 ? 8 - i : i - 9;
            SetHeight(bars[i], 2 + 22 * levels[distance] * (1 - distance * 0.08), animate: animate);
        }
    }

    static readonly TimeSpan BarDuration = TimeSpan.FromMilliseconds(80);
    static void SetHeight(Border bar, double height, bool animate)
    {
        if (animate && bar.Transitions is null)
            bar.Transitions = [new DoubleTransition { Property = HeightProperty, Duration = BarDuration }];
        else if (!animate) bar.Transitions = null;
        bar.Height = height;
    }

    internal void RequestFinish()
    {
        if (state is not (OverlayState.Recording or OverlayState.Reconnecting) || !FinishButton.IsEnabled) return;
        FinishButton.IsEnabled = ReconnectFinishButton.IsEnabled = false;
        FinishRequested?.Invoke();
    }

    internal void RequestCancel()
    {
        if (!CancelButton.IsEnabled) return;
        CancelButton.IsEnabled = FinishButton.IsEnabled = BusyCancelButton.IsEnabled = ReconnectFinishButton.IsEnabled = false;
        ClearProcessingHint();
        cancelling = true; RecordingControls.IsVisible = false; StatusControls.IsVisible = true;
        BusyCancelButton.IsVisible = ReconnectFinishButton.IsVisible = false;
        animationTimer.Stop(); RefreshLanguage();
        CancelRequested?.Invoke();
    }

    void FinishClick(object? sender, RoutedEventArgs e) => RequestFinish();
    void CancelClick(object? sender, RoutedEventArgs e) => RequestCancel();
}
