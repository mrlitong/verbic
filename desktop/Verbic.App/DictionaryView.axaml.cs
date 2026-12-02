using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace Verbic;

public partial class DictionaryView : UserControl, IDisposable
{
    AppState app = null!;
    readonly HashSet<string> selectedWords = new(StringComparer.Ordinal);
    string[] filteredWords = [];
    bool batchMode, syncingSelection, canManage;
    VocabularyStore Store => app.Vocabulary;

    public static readonly DirectProperty<DictionaryView, bool> CanManageProperty =
        AvaloniaProperty.RegisterDirect<DictionaryView, bool>(nameof(CanManage), v => v.CanManage);
    public bool CanManage { get => canManage; private set => SetAndRaise(CanManageProperty, ref canManage, value); }

    internal bool IsBatchMode => batchMode;
    internal IReadOnlyList<string> FilteredWords => filteredWords;
    internal ConfirmationWindow? Confirmation { get; private set; }
    public event Action<Func<string>>? FeedbackRequested;

    public DictionaryView() => InitializeComponent();

    internal void Initialize(AppState state)
    {
        app = state;
        app.ActivityChanged += RefreshActivity;
        Refresh();
    }

    public void Dispose()
    {
        Confirmation?.Close();
        app.ActivityChanged -= RefreshActivity;
    }

    internal void Leave()
    {
        Confirmation?.Close();
        ClearFilter();
        if (batchMode) ExitBatchMode();
    }

    void RefreshActivity()
    {
        UpdateControls();
        if (!CanManage) Confirmation?.Close();
    }

    internal void ClearFeedback()
    {
        Status.Text = "";
        UpdateCountsAndToolbar();
    }

    internal void Refresh()
    {
        if (Store.Words.Count == 0)
        {
            if (!string.IsNullOrEmpty(FilterBox.Text)) FilterBox.Text = "";
            batchMode = false;
        }
        ApplyFilter();
        UpdateControls();
    }

    void ApplyFilter()
    {
        string raw = FilterBox.Text ?? "";
        ClearFilterButton.IsVisible = raw.Length > 0;
        string query = raw.Trim();
        var allWords = Store.Words;
        filteredWords = query.Length == 0
            ? allWords.ToArray()
            : allWords.Where(w => w.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        selectedWords.IntersectWith(filteredWords);

        syncingSelection = true;
        try
        {
            WordList.ItemsSource = filteredWords;
            WordList.SelectedItems?.Clear();
            if (batchMode && WordList.SelectedItems is { } items)
            {
                foreach (string word in filteredWords)
                {
                    if (selectedWords.Contains(word)) items.Add(word);
                }
            }
        }
        finally { syncingSelection = false; }

        bool emptyStore = allWords.Count == 0;
        bool noMatches = !emptyStore && filteredWords.Length == 0;
        SubToolbar.IsVisible = !emptyStore;
        EmptyHint.IsVisible = emptyStore;
        FilterEmptyState.IsVisible = noMatches;
        WordList.IsVisible = !emptyStore && !noMatches;
        UpdateCountsAndToolbar();
    }

    void UpdateCountsAndToolbar()
    {
        int total = Store.Words.Count;
        string query = (FilterBox.Text ?? "").Trim();
        WordCount.IsVisible = !batchMode && total > 0;
        BatchSummaryPanel.IsVisible = batchMode && total > 0;

        WordCount.Text = query.Length == 0
            ? L10n.Format(total == 1 ? "DictionaryView.TotalCountOne" : "DictionaryView.TotalCount", total)
            : L10n.Format("DictionaryView.FilteredCount", filteredWords.Length, total);
        ToolTip.SetTip(WordCount, $"{total} / {VocabularyStore.Limit}");

        NormalHeaderActions.IsVisible = !batchMode;
        BatchHeaderActions.IsVisible = batchMode;
        AddBar.IsVisible = !batchMode;
        WordList.Classes.Set("batch", batchMode);

        int selectedCount = selectedWords.Count;
        DeleteSelectionText.Text = L10n.Format("DictionaryView.DeleteSelectedCount", selectedCount);
        SelectionCount.Text = L10n.Format("DictionaryView.SelectedCount", selectedCount, filteredWords.Length);

        bool allVisibleChecked = filteredWords.Length > 0 && filteredWords.All(selectedWords.Contains);
        SelectAllCheckBox.IsChecked = allVisibleChecked;
        UpdateControls();
    }

    void UpdateControls()
    {
        bool manageable = CanManage = app.CanChangeData;
        WordList.Classes.Set("readonly", !manageable);
        NewWord.IsEnabled = AddWord.IsEnabled = ImportCsv.IsEnabled = manageable;
        BatchManageButton.IsEnabled = manageable && Store.Words.Count > 0;
        SelectAllCheckBox.IsEnabled = manageable && filteredWords.Length > 0;
        DeleteSelection.IsEnabled = manageable && batchMode && selectedWords.Count > 0;
    }

    internal void EnterBatchMode()
    {
        if (Store.Words.Count == 0) return;
        batchMode = true;
        Status.Text = "";
        ApplyFilter();
    }

    internal void ExitBatchMode()
    {
        Confirmation?.Close();
        batchMode = false;
        selectedWords.Clear();
        ApplyFilter();
    }

    void BatchManage_Click(object? sender, RoutedEventArgs e) => EnterBatchMode();
    void DoneBatch_Click(object? sender, RoutedEventArgs e) => ExitBatchMode();

    void SelectAll_Click(object? sender, RoutedEventArgs e)
    {
        if (!batchMode || filteredWords.Length == 0) return;
        bool shouldSelectAll = !filteredWords.All(selectedWords.Contains);
        foreach (string word in filteredWords)
        {
            if (shouldSelectAll) selectedWords.Add(word);
            else selectedWords.Remove(word);
        }
        ApplyFilter();
    }

    void ApplyEdit(Func<Func<string>> edit)
    {
        try
        {
            int previousCount = Store.Words.Count;
            var result = edit();
            Status.Text = "";
            Refresh();
            if (Store.Words.Count > previousCount && filteredWords.Length > 0) WordList.ScrollIntoView(0);
            FeedbackRequested?.Invoke(result);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        { Status.Text = error.Message; }
    }

    internal void Add_Click(object? sender, RoutedEventArgs e)
    {
        if (!CanManage) return;
        if (string.IsNullOrWhiteSpace(NewWord.Text)) { Status.Text = L10n.Get("DictionaryView.EnterWord"); NewWord.Focus(); return; }
        ApplyEdit(() =>
        {
            int added = Store.Add([NewWord.Text]);
            if (added == 0) return () => L10n.Get("DictionaryView.DuplicateWord");
            NewWord.Text = ""; NewWord.Focus();
            return () => L10n.Get("DictionaryView.WordAdded");
        });
    }

    void NewWord_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; Add_Click(sender, e); }
    }

    void Filter_Changed(object? sender, TextChangedEventArgs e) => ApplyFilter();

    void ClearFilter_Click(object? sender, RoutedEventArgs e)
    {
        FilterBox.Text = "";
        if (IsEffectivelyVisible && TopLevel.GetTopLevel(this) is { IsVisible: true }) FilterBox.Focus();
    }

    internal void ClearFilter()
    {
        if (!string.IsNullOrEmpty(FilterBox.Text)) FilterBox.Text = "";
    }

    internal bool HandleEscape()
    {
        if (!string.IsNullOrEmpty(FilterBox.Text))
        {
            FilterBox.Text = "";
            return true;
        }
        if (batchMode && Confirmation is null)
        {
            ExitBatchMode();
            return true;
        }
        return false;
    }

    void View_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !e.Handled && HandleEscape())
            e.Handled = true;
    }

    async void Import_Click(object? sender, RoutedEventArgs e)
    {
        if (!CanManage || TopLevel.GetTopLevel(this) is not { } top) return;
        IReadOnlyList<IStorageFile> files;
        // The system panel can fail to open; say so instead of ending the app (async void).
        try
        {
            files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L10n.Get("DictionaryView.ImportDictionary"), AllowMultiple = false,
                FileTypeFilter = [FileFilter.From(L10n.Get("DictionaryView.CsvFilter"))],
            });
        }
        catch (Exception error) { Status.Text = L10n.Get("BackupWindow.OperationFailed") + error.Message; return; }
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        ImportFile(path);
    }

    internal void ImportFile(string path) => ApplyEdit(() =>
    {
        int added = Store.ImportCsv(path, out int duplicates);
        int total = Store.Words.Count;
        return () => L10n.Format("DictionaryView.ImportSummary", added, duplicates, total);
    });

    void WordList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (syncingSelection) return;
        if (!batchMode)
        {
            if (WordList.SelectedItems is { Count: > 0 } stray)
            {
                syncingSelection = true;
                try { stray.Clear(); } finally { syncingSelection = false; }
            }
            return;
        }

        foreach (string added in e.AddedItems.OfType<string>()) selectedWords.Add(added);
        foreach (string removed in e.RemovedItems.OfType<string>()) selectedWords.Remove(removed);
        UpdateCountsAndToolbar();
    }

    void WordCard_Tapped(object? sender, TappedEventArgs e)
    {
        if (batchMode || !CanManage) return;
        if (e.Source is Visual visual && visual.GetSelfAndVisualAncestors().Any(a => a is Button)) return;
        if (sender is Control { DataContext: string word })
        {
            e.Handled = true;
            _ = OpenEditDialogAsync(word);
        }
    }

    void WordList_KeyDown(object? sender, KeyEventArgs e)
    {
        if (batchMode || !CanManage || e.Key != Key.Enter) return;
        if (e.Source is Visual visual && visual.GetSelfAndVisualAncestors().OfType<ListBoxItem>().FirstOrDefault() is { DataContext: string word })
        {
            e.Handled = true;
            _ = OpenEditDialogAsync(word);
        }
    }

    void Edit_Click(object? sender, RoutedEventArgs e)
    {
        if (batchMode || !CanManage || sender is not Control { DataContext: string word }) return;
        e.Handled = true;
        _ = OpenEditDialogAsync(word);
    }

    internal async Task<bool> OpenEditDialogAsync(string word)
    {
        if (!CanManage || this.FindAncestorOfType<MainWindow>() is not { } main) return false;
        if (!await main.EditDictionaryWord(word)) return false;
        Refresh();
        FeedbackRequested?.Invoke(() => L10n.Get("DictionaryView.WordSaved"));
        return true;
    }

    void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (!CanManage || sender is not Control { DataContext: string word }) return;
        e.Handled = true;
        ApplyEdit(() =>
        {
            Store.Remove(word);
            return () => L10n.Get("DictionaryView.WordDeleted");
        });
    }

    async void DeleteSelection_Click(object? sender, RoutedEventArgs e)
    {
        if (!CanManage || !batchMode || selectedWords.Count == 0 || Confirmation is not null) return;
        if (this.FindAncestorOfType<MainWindow>() is not { } main) return;
        int count = selectedWords.Count;
        var dialog = Confirmation = new ConfirmationWindow(
            () => L10n.Get("DictionaryView.ConfirmDeleteTitle"),
            () => count == 1 ? L10n.Get("DictionaryView.ConfirmDeleteDescriptionOne") : L10n.Format("DictionaryView.ConfirmDeleteDescription", count),
            () => L10n.Get("DictionaryView.Delete"),
            destructive: true);
        try
        {
            await main.ShowOwnedDialog(dialog);
        }
        finally { Confirmation = null; }
        if (dialog.Confirmed && CanManage) ExecuteBatchDeletion();
    }

    void ExecuteBatchDeletion()
    {
        string[] toRemove = selectedWords.ToArray();
        ApplyEdit(() =>
        {
            Store.RemoveMany(toRemove);
            selectedWords.Clear();
            batchMode = false;
            return () => toRemove.Length == 1 ? L10n.Get("DictionaryView.WordDeleted") : L10n.Format("DictionaryView.WordsDeleted", toRemove.Length);
        });
    }

    // Preview hook: enters batch mode and checks the requested words.
    internal void SelectWords(params string[] words)
    {
        EnterBatchMode();
        selectedWords.Clear();
        foreach (string word in words)
        {
            if (Store.Words.Contains(word, StringComparer.Ordinal))
                selectedWords.Add(word);
        }
        ApplyFilter();
    }
}

// Windows file dialog filters ("Name (*.csv)|*.csv") as Avalonia picker types.
internal static class FileFilter
{
    public static FilePickerFileType From(string filter)
    {
        string[] parts = filter.Split('|');
        return new FilePickerFileType(parts[0]) { Patterns = parts.Length > 1 ? parts[1].Split(';') : null };
    }
}
