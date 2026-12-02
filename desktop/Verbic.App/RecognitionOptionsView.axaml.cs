using System.ComponentModel;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
namespace Verbic;

public partial class RecognitionOptionsView : UserControl, IDisposable
{
    AppState app = null!;
    Settings? shown;
    bool showSettingsLink;
    readonly Dictionary<TextBlock, string> errors = new();

    public event Action? SettingsRequested;

    public bool ShowSettingsLink
    {
        get => showSettingsLink;
        set
        {
            showSettingsLink = value;
            Root.Classes.Set("popover", value);
            SettingsLinkDivider.IsVisible = ViewSettingsButton.IsVisible = value;
        }
    }

    public RecognitionOptionsView() => InitializeComponent();

    internal void Initialize(AppState state)
    {
        app = state;
        StreamingError.IsVisible = PolishError.IsVisible = ContextError.IsVisible = false;
        ToolTip.SetTip(StreamingOutput, L10n.Get(app.Platform == PlatformKind.Windows ? "Settings.StreamingOutputHint" : "Mac.StreamingOutputHint"));
        app.SettingsChanged += Refresh; app.ActivityChanged += Refresh; app.DataRestored += Refresh;
        L10n.Instance.PropertyChanged += LanguageChanged;
        Refresh();
    }

    void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        ToolTip.SetTip(StreamingOutput, L10n.Get(app.Platform == PlatformKind.Windows ? "Settings.StreamingOutputHint" : "Mac.StreamingOutputHint"));
        foreach (var (label, detail) in errors) label.Text = L10n.Get("MainWindow.SaveFailed") + detail;
        Refresh();
    }

    internal void Refresh()
    {
        if (shown is not null)
        {
            if (shown.StreamingOutput != app.Config.StreamingOutput) Clear(StreamingError);
            if (shown.Polish != app.Config.Polish) Clear(PolishError);
            if (shown.ContextEnhancement != app.Config.ContextEnhancement) Clear(ContextError);
        }
        shown = app.Config;
        StreamingOutput.IsChecked = app.Config.StreamingOutput; Polish.IsChecked = app.Config.Polish; ContextEnhancement.IsChecked = app.Config.ContextEnhancement;
        StreamingOutput.IsEnabled = Polish.IsEnabled = app.CanEditRecognition;
        ContextEnhancement.IsEnabled = app.CanEditRecognition && app.History.IsAvailable;
    }

    void Clear(TextBlock error) { errors.Remove(error); error.Text = ""; error.IsVisible = false; }

    void Change(Settings candidate, TextBlock error)
    {
        if (!app.CanEditRecognition) { Refresh(); return; }
        try { app.SavePreference(candidate); errors.Remove(error); error.Text = ""; error.IsVisible = false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { error.IsVisible = true; errors[error] = ex.Message; error.Text = L10n.Get("MainWindow.SaveFailed") + ex.Message; }
        Refresh();
    }

    void Streaming_Click(object? sender, RoutedEventArgs e) => Change(app.Config with { StreamingOutput = StreamingOutput.IsChecked == true }, StreamingError);
    void Polish_Click(object? sender, RoutedEventArgs e) => Change(app.Config with { Polish = Polish.IsChecked == true }, PolishError);
    void Context_Click(object? sender, RoutedEventArgs e) => Change(app.Config with { ContextEnhancement = ContextEnhancement.IsChecked == true }, ContextError);
    void ViewSettings_Click(object? sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    public void Dispose()
    { app.SettingsChanged -= Refresh; app.ActivityChanged -= Refresh; app.DataRestored -= Refresh; L10n.Instance.PropertyChanged -= LanguageChanged; }
}
