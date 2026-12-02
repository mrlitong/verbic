using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
namespace Verbic;

internal sealed record HistoryDay(string Name, bool First = false)
{
    public Thickness HeaderMargin => new(2, First ? 6 : 16, 0, 8);
}

internal sealed record HistoryRow(HistoryEntry Entry, bool CanRetry, HistoryView Owner)
{
    public string Text => Entry.Text;
    public bool HasText => Text.Length > 0;
    public bool Completed => Entry.Status == HistoryStatus.Completed;
    public bool Processing => Entry.Status == HistoryStatus.Processing;
    public bool Failed => Entry.Status == HistoryStatus.Failed;
    public bool Finished => Entry.Status != HistoryStatus.Processing;
    public string Time => Entry.CreatedAt.ToLocalTime().ToString("HH:mm");
    public string Timestamp => Entry.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string Day => Entry.CreatedAt.LocalDateTime.Date == Owner.Today ? L10n.Get("HistoryView.Today")
        : Entry.CreatedAt.LocalDateTime.Date == Owner.Today.AddDays(-1) ? L10n.Get("HistoryView.Yesterday")
        : Entry.CreatedAt.LocalDateTime.ToString(L10n.Get("HistoryView.DateFormat"), L10n.Culture);
    public string Detail => Failed ? CanRetry ? L10n.Get("History.FailedRetained") : L10n.Get("MainWindow.NoRecording")
        : Entry.Status == HistoryStatus.Processing ? L10n.Get("HistoryView.Recognizing") : "";
    public bool HasDetail => Detail.Length > 0;

    public bool Matches(string query)
        => Text.Contains(query, StringComparison.OrdinalIgnoreCase)
            || Detail.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(Entry.Error) && Entry.Error.Contains(query, StringComparison.OrdinalIgnoreCase));
}

public partial class HistoryView : UserControl, IDisposable
{
    AppState app = null!;
    bool dirty, refreshQueued;
    Guid? pendingDelete;
    Func<string>? error;
    Border? activeRow;
    internal int DataRefreshes { get; private set; }
    public static readonly DirectProperty<HistoryView, bool> CanManageProperty = AvaloniaProperty.RegisterDirect<HistoryView, bool>(nameof(CanManage), v => v.CanManage);
    bool canManage;
    public bool CanManage { get => canManage; private set => SetAndRaise(CanManageProperty, ref canManage, value); }
    internal DateTime Today => app.Today;
    internal IReadOnlyList<HistoryRow> Rows { get; private set; } = [];
    internal IReadOnlyList<HistoryRow> FilteredRows { get; private set; } = [];
    public event Action<Func<string>, bool>? FeedbackRequested;

    public HistoryView()
    {
        InitializeComponent();
        DeletePopup.Closed += (_, _) => { activeRow?.Classes.Remove("active"); activeRow = null; pendingDelete = null; };
    }

    internal void Initialize(AppState state)
    {
        app = state;
        app.History.Changed += RequestRefresh;
        app.ActivityChanged += RefreshState;
        Refresh();
    }

    bool OnScreen => IsEffectivelyVisible && TopLevel.GetTopLevel(this) is { IsVisible: true };

    void RequestRefresh()
    {
        dirty = true;
        if (!OnScreen || refreshQueued) return;
        refreshQueued = true;
        Dispatcher.UIThread.Post(() => { refreshQueued = false; if (dirty && OnScreen) Refresh(); }, DispatcherPriority.Background);
    }

    void RefreshState()
    {
        CanManage = app.CanChangeData && app.History.IsAvailable;
        if (!CanManage) Dismiss();
    }

    internal void RefreshLanguage() { Dismiss(); Refresh(); HistoryError.Text = error?.Invoke() ?? ""; }

    public void Refresh()
    {
        dirty = false; DataRefreshes++;
        Rows = app.History.Entries.OrderByDescending(e => e.CreatedAt).Select(e => new HistoryRow(e, app.History.CanRetry(e), this)).ToArray();
        if (Rows.Count == 0 && !string.IsNullOrEmpty(SearchBox.Text))
            SearchBox.Text = "";
        ApplyFilter();
        RefreshState();
    }

    void ApplyFilter()
    {
        string raw = SearchBox.Text ?? "";
        ClearSearchButton.IsVisible = raw.Length > 0;
        string query = raw.Trim();
        var filtered = query.Length == 0 ? Rows : Rows.Where(r => r.Matches(query)).ToArray();
        FilteredRows = filtered;
        bool noMatches = Rows.Count > 0 && filtered.Count == 0;
        SearchEmptyState.IsVisible = noMatches;
        HistoryList.IsVisible = !noMatches;
        HistoryList.ItemsSource = filtered.GroupBy(r => r.Day)
            .SelectMany((g, index) => g.Cast<object>().Prepend(new HistoryDay(g.Key, index == 0)))
            .ToArray();
    }

    void Search_Changed(object? sender, TextChangedEventArgs e)
    {
        Dismiss();
        ApplyFilter();
    }

    void Search_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(SearchBox.Text))
        {
            SearchBox.Text = "";
            e.Handled = true;
        }
    }

    void ClearSearch_Click(object? sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        if (OnScreen) SearchBox.Focus();
    }

    internal void ClearSearch()
    {
        if (!string.IsNullOrEmpty(SearchBox.Text)) SearchBox.Text = "";
    }

    static HistoryRow Item(object? sender) => (HistoryRow)((Control)sender!).DataContext!;

    async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        try { await app.Copy(TopLevel.GetTopLevel(this)!, Item(sender).Text); FeedbackRequested?.Invoke(() => L10n.Get("HistoryView.Copied"), false); }
        catch (Exception) { FeedbackRequested?.Invoke(() => L10n.Get("HistoryView.ClipboardBusy"), true); }
    }

    async void Retry_Click(object? sender, RoutedEventArgs e) { if (CanManage) await app.RetryHistoryAsync(Item(sender).Entry.Id); }

    void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (!CanManage || sender is not Button button) return;
        Dismiss(); pendingDelete = Item(sender).Entry.Id;
        activeRow = button.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("historyRow")); activeRow.Classes.Add("active");
        DeletePopup.PlacementTarget = button; DeletePopup.IsOpen = true;
    }

    internal void Dismiss() { DeletePopup.IsOpen = false; pendingDelete = null; activeRow?.Classes.Remove("active"); activeRow = null; }
    void Cancel_Click(object? sender, RoutedEventArgs e) => Dismiss();

    void Confirm_Click(object? sender, RoutedEventArgs e)
    {
        if (!CanManage) { Dismiss(); return; }
        var id = pendingDelete; Dismiss(); if (id is null) return;
        try { app.History.Delete(id.Value); app.ForgetHistoryResultIfRemoved(); HistoryError.IsVisible = false; error = null; FeedbackRequested?.Invoke(() => L10n.Get("HistoryView.Updated"), false); }
        catch (Exception ex) { error = () => L10n.Get("HistoryView.OperationIncomplete") + ex.Message; HistoryError.Text = error(); HistoryError.IsVisible = true; }
        finally { Refresh(); }
    }

    public void Dispose() { Dismiss(); app.History.Changed -= RequestRefresh; app.ActivityChanged -= RefreshState; }
}
