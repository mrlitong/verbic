using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Verbic;

// Obsidian glass result card and floating toast used by both heads through App and DictationHost.
public partial class ResultWindow : Window
{
    CancellationTokenSource? fade;
    bool retiring, automaticFade;
    Overlay? capsule;
    const double PreviewLift = 58;
    internal double Lift { get; private set; }
    readonly DispatcherTimer copiedTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly DispatcherTimer positionTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromMilliseconds(25) };
    long toastDeadline;
    internal bool IsToast { get; private set; }
    internal bool PersistentError { get; set; }
    readonly Func<string, Task> writeClipboard;
    readonly FloatingWindowPorts platform;
    string? displayKey;
    string fullText = "", presentationReason = "";
    bool isStreaming;
    int contentVersion;
    public event Action? RetryRequested;
    internal bool Dismissed { get; private set; }

    // Offscreen previews and checks: the window sizes itself to its content but never reads the
    // pointer, starts the position timer or calls the platform window layer.
    internal bool Offscreen { get; init; }

    internal ResultWindow(FloatingWindowPorts platform, Func<string, Task>? writeClipboard = null)
    {
        this.platform = platform;
        this.writeClipboard = writeClipboard ?? WriteSystemClipboard;
        InitializeComponent();
        toastTimer.Tick += (_, _) => AdvanceToast();
        Toast.PointerEntered += (_, _) =>
        {
            if (!IsToast) return;
            toastTimer.Stop();
            if (!automaticFade) return;
            fade?.Cancel();
            fade = null;
            retiring = automaticFade = false;
            Root.Opacity = 1;
        };
        Toast.PointerExited += (_, _) => { if (IsToast && IsVisible) StartToastTimer(2); };
        copiedTimer.Tick += (_, _) => Dismiss();
        positionTimer.Tick += (_, _) => PositionAtCursorDisplay();
        L10n.Instance.PropertyChanged += LanguageChanged;
        Closed += (_, _) =>
        {
            fade?.Cancel(); toastTimer.Stop(); copiedTimer.Stop(); positionTimer.Stop();
            if (capsule is not null) capsule.PropertyChanged -= CapsuleChanged;
            L10n.Instance.PropertyChanged -= LanguageChanged;
        };
    }

    Task WriteSystemClipboard(string text)
        => Clipboard is { } clipboard ? clipboard.SetTextAsync(text) : Task.FromException(new InvalidOperationException());

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty) return;
        UpdatePositionTimer();
        if (!IsVisible) { toastTimer.Stop(); copiedTimer.Stop(); }
    }

    internal void FollowWith(Overlay overlay)
    {
        capsule = overlay;
        overlay.PropertyChanged += CapsuleChanged;
    }

    void CapsuleChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) UpdatePositionTimer();
    }

    void UpdatePositionTimer()
    {
        if (!Offscreen && (IsVisible || capsule?.IsVisible == true)) positionTimer.Start();
        else positionTimer.Stop();
    }

    Func<string>? reasonSource;

    internal void SetContent(string text, string reason, bool error = false, bool retry = false, Func<string>? source = null)
    {
        reasonSource = source;
        ApplyContent(text, reason, error, retry);
        if (Offscreen) FitToContent();
    }

    void ApplyContent(string text, string reason, bool error, bool retry)
    {
        toastTimer.Stop();
        IsToast = error && text.Length == 0 && !retry && !PersistentError;
        Card.IsVisible = !IsToast; Toast.IsVisible = IsToast;
        ToastText.Text = reason;
        Root.Width = IsToast ? double.NaN : 360;
        Root.Margin = IsToast ? new Thickness(12) : new Thickness(32, 32, 32, 24);
        Root.MinWidth = IsToast ? Overlay.NormalWidth - 24 : 0;
        Root.MaxWidth = IsToast ? Overlay.MaxDynamicWidth - 24 : 360;
        copiedTimer.Stop(); Dismissed = false; fullText = text; contentVersion++;
        isStreaming = false;
        presentationReason = reason;
        TitleGroup.IsVisible = !error;
        TitleText.Text = reason.Length > 0 ? reason : L10n.Get("ResultWindow.CopyLast");
        Grid.SetRow(ReasonScroll, error ? 0 : 2);
        ReasonScroll.Margin = error ? new Thickness(0, 0, 32, 0) : new Thickness(0, 12, 0, 0);
        Result.Text = text.Trim();
        Result.TextWrapping = TextWrapping.Wrap;
        ResultScroll.MaxHeight = 220;
        ResultScroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        ResultScroll.Offset = default;
        ResultPreview.IsVisible = text.Length > 0;
        Reason.Text = reason; Reason.IsVisible = error;
        Retry.IsVisible = retry; Retry.IsEnabled = true;
        Copy.IsVisible = !error || text.Length > 0;
        Copy.Margin = new Thickness(retry && Copy.IsVisible ? 8 : 0, 0, 0, 0);
        Copy.Classes.Remove("copied"); Copy.IsEnabled = text.Length > 0;
        CopyLabel.Text = L10n.Get("MainWindow.Copy");
        CopyIcon.IsVisible = true; CopiedIcon.IsVisible = false;
        Actions.IsVisible = Retry.IsVisible || Copy.IsVisible;
        // The displayed text wraps and scrolls; Copy retains the exact original transcript.
        AutomationProperties.SetHelpText(Root, reason);
    }

    internal void RefreshLanguage()
    {
        if (reasonSource is not null)
        {
            presentationReason = reasonSource();
            Reason.Text = ToastText.Text = presentationReason;
            AutomationProperties.SetHelpText(Root, presentationReason);
        }
        TitleText.Text = isStreaming ? L10n.Get("ResultWindow.Streaming") : presentationReason.Length > 0 ? presentationReason : L10n.Get("ResultWindow.CopyLast");
        CopyLabel.Text = L10n.Get(CopiedIcon.IsVisible ? "ResultWindow.Copied" : "MainWindow.Copy");
        if (Offscreen) FitToContent();
        else if (IsVisible) PositionAtCursorDisplay(force: true);
    }

    void LanguageChanged(object? sender, PropertyChangedEventArgs e) => RefreshLanguage();

    internal Size MeasureContent()
    {
        // Measuring the root alone would reuse cached sizes of children that were not invalidated
        // (notably collapsed 32 px retry controls and text that starts wrapping). A window layout
        // pass would also resize the native window to the stale size, so invalidate the subtree.
        foreach (var element in Root.GetSelfAndVisualDescendants().OfType<Layoutable>()) element.InvalidateMeasure();
        Root.Measure(new Size(IsToast ? Overlay.MaxDynamicWidth : 424, double.PositiveInfinity));
        return Root.DesiredSize;
    }

    internal Size FitToContent()
    {
        var size = MeasureContent();
        Width = size.Width; Height = size.Height;
        return size;
    }

    public void Present(string text, string reason, bool error = false, bool retry = false, Func<string>? source = null, bool continuesPreview = false)
    {
        PrepareToPresent(text, reason, error, retry, source, continuesPreview);
        Reveal();
        PositionAtCursorDisplay(force: true);
        if (IsToast) StartToastTimer(ToastText.TextLayout.TextLines.Count > 1 ? 8 : 5);
        if (!error) { copiedTimer.Interval = TimeSpan.FromSeconds(999); copiedTimer.Start(); }
    }

    // What Present and PresentStreaming do before showing: the content, the placement and the
    // platform window behaviour (the Windows window checks run them on a hidden card).
    internal void PrepareToPresent(string text, string reason, bool error = false, bool retry = false, Func<string>? source = null, bool continuesPreview = false)
    {
        double previousLift = continuesPreview && isStreaming && !Dismissed ? Lift : 0;
        SetContent(text, reason, error, retry, source);
        Lift = IsToast ? 0 : previousLift;
        if (capsule?.Active == true) Lift = Math.Max(Lift, capsule.Height - Overlay.NormalHeight + PreviewLift);
        PositionAtCursorDisplay(force: true);
        if (!Offscreen) platform.Apply(this);
    }

    // False when the user dismissed the card during this recording.
    internal bool PrepareToPresentStreaming(string text)
    {
        if (Dismissed) return false;
        SetStreamingContent(text);
        Lift = PreviewLift;
        PositionAtCursorDisplay(force: true);
        if (!Offscreen) platform.Apply(this);
        return true;
    }

    internal void SetStreamingContent(string text)
    {
        reasonSource = null;
        ApplyContent(text, "", false, false); isStreaming = true;
        TitleText.Text = L10n.Get("ResultWindow.Streaming");
        Result.Text = text; Result.TextWrapping = TextWrapping.Wrap;
        ResultScroll.MaxHeight = 220;
        ResultScroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        Actions.IsVisible = false;
        if (Offscreen) FitToContent();
        // The new extent exists only after a layout pass.
        Dispatcher.UIThread.Post(ResultScroll.ScrollToEnd, DispatcherPriority.Background);
    }

    public void PresentStreaming(string text)
    {
        if (PrepareToPresentStreaming(text)) Reveal();
    }

    internal void PositionAtCursorDisplay(bool force = false)
    {
        if (Offscreen) { FitToContent(); return; }
        // Follows the display under the pointer every 100 ms; Avalonia reports macOS screens in
        // points with the origin at the top-left of the primary display, Windows screens in
        // physical pixels (FloatingWindowPorts.ScreenScaling converts with the target's own DPI).
        var pointer = platform.Pointer();
        if (capsule?.IsVisible == true) capsule.PositionAtPointer(pointer, force);
        if (!force && !IsVisible) return;
        if (FloatingPlacement.Follow(ref displayKey, pointer, point => FloatingDisplay.Of(Screens.ScreenFromPoint(point)),
            FloatingDisplay.Of(Screens.Primary), force) is not { } display) return;
        double scale = FloatingPlacement.Scale(platform, display, DesktopScaling);
        var size = FitToContent();
        // A streaming card leaves the recording capsule and its controls accessible.
        Position = FloatingPlacement.Card(display.WorkingArea, scale, size, Lift, Root.Margin.Bottom);
    }

    // Shared by the click handler and offscreen checks. A failed write keeps the card and
    // its full text so the user can try again.
    internal async Task CopyAsync()
    {
        if (!Copy.IsEnabled || !Copy.IsVisible) return;
        int version = contentVersion;
        try
        {
            await writeClipboard(fullText);
            if (version != contentVersion) return;
            CopyLabel.Text = L10n.Get("ResultWindow.Copied");
            CopyIcon.IsVisible = false; CopiedIcon.IsVisible = true;
            Copy.Classes.Add("copied"); Copy.IsEnabled = false;
            copiedTimer.Interval = TimeSpan.FromMilliseconds(400); copiedTimer.Start();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Trace.WriteLine("Copy failed: " + error.Message);
            if (version != contentVersion) return;
            copiedTimer.Stop();
            Reason.Text = L10n.Get("ResultWindow.ClipboardBusy"); Reason.IsVisible = true;
            if (Offscreen) FitToContent();
            else if (IsVisible) PositionAtCursorDisplay(force: true);
        }
    }

    internal void RequestRetry()
    {
        if (!Retry.IsEnabled || !Retry.IsVisible) return;
        Retry.IsEnabled = false; Dismiss(); RetryRequested?.Invoke();
    }

    void StartToastTimer(double seconds)
    {
        toastTimer.Stop();
        if (Toast.IsPointerOver) return;
        toastDeadline = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
        toastTimer.Start();
    }

    void AdvanceToast()
    {
        double elapsed = (Stopwatch.GetTimestamp() - toastDeadline) / (double)Stopwatch.Frequency;
        if (elapsed < 0) return;
        Retire(automatic: true);
    }

    void Reveal()
    {
        if (!IsVisible || retiring)
        {
            retiring = automaticFade = false;
            Root.IsHitTestVisible = true;
            _ = Animate(revealing: true);
        }
        Show();
    }

    public void ResetForRecording()
    {
        isStreaming = false;
        Retire();
        Dismissed = false;
    }

    internal void Retire(bool automatic = false)
    {
        toastTimer.Stop();
        copiedTimer.Stop();
        if (!IsVisible || (retiring && (!automaticFade || automatic))) return;
        contentVersion++;
        retiring = true;
        automaticFade = automatic;
        Root.IsHitTestVisible = automatic;
        _ = Animate(revealing: false);
    }

    async Task Animate(bool revealing)
    {
        double from = revealing ? 0 : Root.Opacity;
        fade?.Cancel();
        using var current = new CancellationTokenSource();
        fade = current;
        double to = revealing ? 1 : 0;
        if (!Offscreen && platform.ReduceMotion?.Invoke() != true)
        {
            Root.Opacity = from;
            await Overlay.Fade(from, to).RunAsync(Root, current.Token);
        }
        if (current.IsCancellationRequested) return;
        Root.Opacity = to;
        fade = null;
        if (!revealing)
        {
            if (automaticFade) Dismissed = true;
            Hide();
            Root.IsHitTestVisible = true;
            Root.Opacity = 1;
            retiring = automaticFade = false;
        }
    }

    internal void Dismiss()
    {
        Dismissed = true;
        Retire();
    }

    async void Copy_Click(object? sender, RoutedEventArgs e) => await CopyAsync();
    void Close_Click(object? sender, RoutedEventArgs e) => Dismiss();
    void Retry_Click(object? sender, RoutedEventArgs e) => RequestRetry();
}
