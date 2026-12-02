using System.ComponentModel;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace Verbic;

public partial class BackupWindow : Window
{
    internal const int MinPasswordLength = 8;

    readonly AppState app;
    string? source;
    BackupData? prepared;
    bool busy;
    bool missingMicrophone;
    bool statusError;
    // Status lines built from one key (plus optional detail) re-render after a language switch.
    Func<string>? status;
    public bool Restored { get; private set; }

    internal BackupWindow(AppState app, string? source = null)
    {
        this.app = app; this.source = source;
        PickDestination = options => StorageProvider.SaveFilePickerAsync(options);
        InitializeComponent();
        RefreshLanguage();
        L10n.Instance.PropertyChanged += LanguageChanged;
        Opened += (_, _) => Password.Focus();
        // A busy transfer keeps the dialog open, except while Windows ends the session (AppState.EndingSession).
        Closing += (_, e) => e.Cancel = busy && !app.EndingSession;
        Closed += (_, _) =>
        {
            L10n.Instance.PropertyChanged -= LanguageChanged;
            ResetPasswords();
            prepared = null;
        };
    }

    void ResetPasswords()
    {
        Password.RevealPassword = false;
        ConfirmPassword.RevealPassword = false;
        Password.Text = "";
        ConfirmPassword.Text = "";
    }

    void LanguageChanged(object? sender, PropertyChangedEventArgs e) => RefreshLanguage();

    void RefreshLanguage()
    {
        Heading.Text = source is null ? L10n.Get("BackupWindow.ExportHeading") : L10n.Get("BackupWindow.RestoreHeading");
        if (Completed)
        {
            PasswordPanel.IsVisible = AudioPanel.IsVisible = ProceedButton.IsVisible = SourcePanel.IsVisible = SummaryPanel.IsVisible = NoticePanel.IsVisible = Description.IsVisible = false;
            CancelButton.Content = L10n.Get("BackupWindow.Done");
            RefreshPasswordLength();
            Status.Classes.Set("error", statusError);
            Status.Text = status?.Invoke() ?? "";
            return;
        }
        Description.IsVisible = prepared is null;
        NoticePanel.IsVisible = true;
        NoticeInfoIcon.IsVisible = prepared is null;
        RestoreWarningDot.IsVisible = prepared is not null;
        Description.Text = source is null ? L10n.Get("BackupWindow.ExportDescription") : L10n.Get("BackupWindow.RestoreDescription");
        SourcePanel.IsVisible = source is not null;
        SourceFile.Text = source is null ? "" : Path.GetFileName(source);
        ConfirmPanel.IsVisible = AudioPanel.IsVisible = source is null;
        Notice.Text = L10n.Get("BackupWindow.KeyNotice");
        ProceedButton.Content = source is null ? L10n.Get("BackupWindow.Export") : L10n.Get("BackupWindow.Inspect");
        if (prepared is not null) ShowSummary(prepared, missingMicrophone);
        RefreshPasswordLength();
        Status.Classes.Set("error", statusError);
        Status.Text = status?.Invoke() ?? "";
    }

    void Password_Changed(object? sender, TextChangedEventArgs e) => RefreshPasswordLength();

    void RefreshPasswordLength()
    {
        int length = Password.Text?.Length ?? 0;
        bool exporting = source is null && !Completed;
        PasswordLengthBadge.IsVisible = exporting && length >= MinPasswordLength;
        PasswordShortHint.IsVisible = exporting && length is > 0 and < MinPasswordLength;
        PasswordShortHint.Text = PasswordShortHint.IsVisible ? L10n.Format("BackupWindow.PasswordLengthProgress", length, MinPasswordLength) : "";
    }

    bool Completed { get; set; }

    void SetStatus(Func<string>? text, bool error = false)
    {
        status = text;
        statusError = text is not null && error;
        Status.Classes.Set("error", statusError);
        Status.Text = text?.Invoke() ?? "";
    }

    internal void ShowSummary(BackupData data, bool missingMicrophone)
    {
        prepared = data; this.missingMicrophone = missingMicrophone;
        Password.RevealPassword = false; ConfirmPassword.RevealPassword = false;
        PasswordPanel.IsVisible = false;
        SummaryPanel.IsVisible = true;
        CreatedAtValue.Text = data.CreatedAt.ToLocalTime().ToString("g", L10n.Culture);
        WordsValue.Text = L10n.Format(data.Words.Length == 1 ? "DictionaryView.EntryCountOne" : "DictionaryView.EntryCount", data.Words.Length);
        HistoryValue.Text = L10n.Format(data.Entries.Count == 1 ? "BackupWindow.HistoryCountOne" : "BackupWindow.HistoryCount", data.Entries.Count);
        AudioValue.Text = L10n.Format(data.Audio.Count == 1 ? "BackupWindow.AudioCountOne" : "BackupWindow.AudioCount", data.Audio.Count);
        Description.IsVisible = false; NoticeInfoIcon.IsVisible = false; RestoreWarningDot.IsVisible = true;
        Notice.Text = L10n.Get("BackupWindow.OverwriteWarning") + "\n" + L10n.Get("BackupWindow.SafetyBackupNotice")
            + (missingMicrophone ? L10n.Get("BackupWindow.MissingMicrophone") : "")
            + L10n.Get("BackupWindow.RetentionNotice");
        ProceedButton.Content = L10n.Get("BackupWindow.RestoreOverwrite");
    }

    async void ChangeSource_Click(object? sender, RoutedEventArgs e)
    {
        if (busy) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = L10n.Get("ShortcutWindow.SelectBackup"), AllowMultiple = false, FileTypeFilter = [FileFilter.From(L10n.Get("ShortcutWindow.BackupFilter"))] });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) ChangeSource(path);
        }
        catch (Exception error) { SetStatus(() => L10n.Get("BackupWindow.OperationFailed") + error.Message, error: true); }
    }
    internal void ChangeSource(string path)
    {
        source = path; prepared = null; missingMicrophone = false;
        ResetPasswords();
        PasswordPanel.IsVisible = true; SummaryPanel.IsVisible = false;
        SetStatus(null); RefreshLanguage(); Password.Focus();
    }

    internal async void Proceed_Click(object? sender, RoutedEventArgs e)
    {
        if (busy) return;
        string password = Password.Text ?? "";
        string? destination = null;
        if (source is null)
        {
            if (password.Length < MinPasswordLength) { SetStatus(() => L10n.Get("BackupStore.PasswordTooShort"), error: true); return; }
            if (password != (ConfirmPassword.Text ?? "")) { SetStatus(() => L10n.Get("BackupWindow.PasswordMismatch"), error: true); return; }
            // Busy while the save panel is open: no second panel, and the dialog cannot close under it.
            SetBusy(true);
            try
            {
                var file = await PickDestination(new FilePickerSaveOptions
                {
                    Title = L10n.Get("BackupWindow.SaveBackup"), DefaultExtension = ".verbicbackup",
                    SuggestedFileName = L10n.Format("BackupWindow.BackupFilename", DateTime.Now),
                    FileTypeChoices = [FileFilter.From(L10n.Get("ShortcutWindow.BackupFilter"))],
                });
                destination = file?.TryGetLocalPath();
            }
            catch (Exception error) { SetStatus(() => L10n.Get("BackupWindow.OperationFailed") + error.Message, error: true); }
            finally { SetBusy(false); }
            if (destination is null) return;
        }
        else if (password.Length == 0) { SetStatus(() => L10n.Get("BackupWindow.EnterPassword"), error: true); return; }
        SetBusy(true);
        try
        {
            if (source is null)
            {
                SetStatus(() => L10n.Get("BackupWindow.Encrypting"));
                var data = BackupStore.Capture(app.Config, app.Vocabulary, app.History, IncludeAudio.IsChecked == true);
                await Task.Run(() => BackupStore.Export(destination!, password, data));
                Complete(() => L10n.Get("BackupWindow.Saved") + destination);
            }
            else if (prepared is null)
            {
                SetStatus(() => L10n.Get("BackupWindow.Decrypting"));
                var data = await Task.Run(() => BackupStore.Read(source, password));
                var devices = app.Microphones();
                ShowSummary(data, data.Settings.MicrophoneId is { } id && !devices.Any(d => d.Id == id && d.Available));
                SetStatus(null);
            }
            else
            {
                SetStatus(() => L10n.Get("BackupWindow.Restoring"));
                var current = BackupStore.Capture(app.Config, app.Vocabulary, app.History, true);
                var devices = app.Microphones().Where(d => d.Id is not null && d.Available).Select(d => d.Id!).ToArray();
                string rollback = await Task.Run(() => BackupStore.Restore(app.Folder, prepared, current, password, devices));
                Restored = true;
                bool keptLocalShortcut = BackupStore.KeepLocalShortcut(prepared.Settings.Shortcut);
                bool shortcutReady = app.ReloadRestoredData();
                CompleteRestore(rollback, keptLocalShortcut, shortcutReady, !app.HasSavedKey);
            }
        }
        catch (Exception error)
        {
            bool recovery = app.DataRecoveryPending, restored = Restored;
            SetStatus(() => (recovery ? L10n.Get("BackupWindow.RecoveryFailed")
                : restored ? L10n.Get("BackupWindow.RefreshFailed") : L10n.Get("BackupWindow.OperationFailed")) + error.Message, error: true);
            if (Restored || app.DataRecoveryPending) ProceedButton.IsVisible = false;
        }
        finally { SetBusy(false); }
    }

    void SetBusy(bool value)
    {
        busy = value;
        ChangeSourceButton.IsEnabled = ProceedButton.IsEnabled = CancelButton.IsEnabled = PasswordPanel.IsEnabled = AudioPanel.IsEnabled = !value;
    }

    internal void CompleteRestore(string rollback, bool keptLocalShortcut, bool shortcutReady, bool keyMissing)
        => Complete(() => L10n.Get("BackupWindow.Restored") + rollback + L10n.Get("BackupWindow.PasswordNotice")
            + (keptLocalShortcut ? L10n.Get("BackupWindow.MacOnlyShortcut") : "")
            + (!shortcutReady ? L10n.Get("BackupWindow.ShortcutConflict") : "")
            + (keyMissing ? L10n.Get("BackupWindow.ConfigureKey") : ""));

    internal void Complete(Func<string> message)
    {
        Completed = true;
        prepared = null;
        SetStatus(message);
        ResetPasswords();
        PasswordPanel.IsVisible = AudioPanel.IsVisible = ProceedButton.IsVisible = SourcePanel.IsVisible = SummaryPanel.IsVisible = NoticePanel.IsVisible = Description.IsVisible = false;
        CancelButton.Content = L10n.Get("BackupWindow.Done");
        CancelButton.IsDefault = true;
    }

    void Close_Click(object? sender, RoutedEventArgs e) => Close();
    void Drag(object? sender, PointerPressedEventArgs e) { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); }

    // The save panel; previews replace it to hold the dialog in the waiting state.
    internal Func<FilePickerSaveOptions, Task<IStorageFile?>> PickDestination { get; set; }

    // Preview hook: type both passwords as a user would.
    internal void EnterPasswords(string password, string confirm) { Password.Text = password; ConfirmPassword.Text = confirm; }
}
