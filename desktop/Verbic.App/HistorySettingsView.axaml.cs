using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
namespace Verbic;

internal sealed record RetentionChoice(int Days, string Label) { public override string ToString() => Label; }
public partial class HistorySettingsView : UserControl, IDisposable
{
    AppState app = null!;
    bool refreshing;
    internal ConfirmationWindow? Confirmation { get; private set; }
    Func<string>? error;
    public HistorySettingsView() => InitializeComponent();
    bool CanManage => app.CanChangeData && app.History.IsAvailable;
    internal void Initialize(AppState state)
    { app = state; app.History.Changed += Refresh; app.ActivityChanged += RefreshState; L10n.Instance.PropertyChanged += LanguageChanged; Refresh(); }
    void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    { Refresh(); Feedback.Text = error?.Invoke() ?? ""; }
    void RefreshState()
    {
        Retention.IsEnabled = CanManage; ClearButton.IsEnabled = CanManage && app.History.Entries.Count > 0;
        if (!CanManage) Dismiss();
    }
    void Refresh()
    {
        refreshing = true;
        var choices = new RetentionChoice[] { new(0, L10n.Get("MainWindow.DoNotSave")), new(1, L10n.Get("HistoryView.OneDay")), new(7, L10n.Get("HistoryView.OneWeek")), new(30, L10n.Get("HistoryView.OneMonth")), new(365, L10n.Get("HistoryView.OneYear")), new(-1, L10n.Get("HistoryView.Forever")) };
        Retention.ItemsSource = choices;
        Retention.SelectedItem = app.History.IsAvailable ? choices.Single(c => c.Days == app.History.RetentionDays) : null;
        int count = app.History.Entries.Count;
        HistoryCountHint.Text = !app.History.IsAvailable ? app.History.Warning
            : app.History.RetentionDays == 0 ? L10n.Get("HistoryView.HistoryDisabled")
            : L10n.Format(count == 1 ? "HistoryView.LocalRecordCountOne" : "HistoryView.LocalRecordCount", count);
        RetentionHint.Text = L10n.Get(app.History.RetentionDays == 0 ? "HistoryView.NoRetentionHint" : "HistoryView.RetentionHint");
        RefreshState(); refreshing = false;
    }
    void Retention_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (refreshing || !CanManage || Retention.SelectedItem is not RetentionChoice choice || choice.Days == app.History.RetentionDays) return;
        int count = app.History.CountExpired(choice.Days);
        if (count > 0) Confirm(() => L10n.Get("HistoryView.Retention"), () => L10n.Format("HistoryView.ConfirmRetention", count), () => L10n.Get("HistoryView.Confirm"), () => app.History.SetRetention(choice.Days), destructive: true);
        else Execute(() => app.History.SetRetention(choice.Days));
    }
    internal void RequestClear() => Clear_Click(null, new RoutedEventArgs());
    void Clear_Click(object? sender, RoutedEventArgs e)
    { int count = app.History.Entries.Count; Confirm(() => L10n.Get("History.ClearTitle"), () => L10n.Format("HistoryView.ConfirmClear", count), () => L10n.Get("HistoryView.Clear"), app.History.Clear, destructive: true); }
    async void Confirm(Func<string> title, Func<string> text, Func<string> actionLabel, Action action, bool destructive = false)
    {
        if (!CanManage || Confirmation is not null) return;
        var dialog = Confirmation = new ConfirmationWindow(title, text, actionLabel, destructive);
        try
        {
            await ((MainWindow)TopLevel.GetTopLevel(this)!).ShowOwnedDialog(dialog);
            Confirmation = null;
            if (dialog.Confirmed) Execute(action); else Refresh();
        }
        finally { Confirmation = null; }
    }
    internal void Dismiss() => Confirmation?.Close();
    void Execute(Action action)
    {
        if (!CanManage) return;
        try { action(); app.ForgetHistoryResultIfRemoved(); error = null; Feedback.IsVisible = false; }
        catch (Exception ex) { error = () => L10n.Get("HistoryView.OperationIncomplete") + ex.Message; Feedback.Text = error(); Feedback.IsVisible = true; }
        finally { Dismiss(); Refresh(); }
    }
    public void Dispose() { app.History.Changed -= Refresh; app.ActivityChanged -= RefreshState; L10n.Instance.PropertyChanged -= LanguageChanged; }
}
