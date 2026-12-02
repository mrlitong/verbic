using System.IO;

namespace Verbic;

internal sealed partial class AppState
{
    List<MicrophoneChoice> microphoneDevices = [];
    public IReadOnlyList<MicrophoneChoice> MicrophoneChoices { get; private set; } = Array.Empty<MicrophoneChoice>();
    public Exception? MicrophoneListError { get; private set; }
    public bool HasMicrophones => microphoneDevices.Any(d => d.Id is not null && d.Available);
    public event Action? MicrophonesChanged;
    public event Action? TrayMicrophoneSelected;

    internal MicrophoneRefreshSubscription? MicrophoneRefresh { get; set; }
    public bool MicrophonesReady { get; private set; }

    // Desktop refreshes are owned by the subscription; fixtures can enumerate synchronously.
    public void RefreshMicrophones()
    {
        if (MicrophoneRefresh is { } refresh) refresh.Request();
        else ApplyMicrophones(ReadMicrophones());
    }
    public void RefreshMicrophonesForMenu()
    {
        if (MicrophoneRefresh is { } refresh) refresh.RefreshForMenu();
        else RefreshMicrophones();
    }
    public void RelocalizeMicrophones() => UpdateMicrophoneChoices();

    internal sealed record MicrophoneRead(List<MicrophoneChoice> Devices, Exception? Error);
    internal MicrophoneRead ReadMicrophones()
    {
        try { return new(Microphones(), null); }
        catch (Exception error) { return new([], error); }
    }
    internal void ApplyMicrophones(MicrophoneRead read)
    {
        bool changed = !MicrophonesReady || MicrophoneListError != read.Error;
        microphoneDevices = read.Devices; MicrophoneListError = read.Error; MicrophonesReady = true;
        if (read.Error is { } error)
            LocalDiagnostics.Record(Folder, DiagnosticEvent.FailureEvent(DiagnosticArea.Microphone, error));
        UpdateMicrophoneChoices(changed);
    }

    void UpdateMicrophoneChoices(bool statusChanged = false)
    {
        List<MicrophoneChoice> choices = microphoneDevices.Select(d => d.Localized()).ToList();
        // A failed query cannot establish whether a remembered device is disconnected.
        if (MicrophoneListError is null && Config.MicrophoneId is { } id && !choices.Any(d => d.Id == id))
            choices.Add(new(id, L10n.Get("ShortcutWindow.SelectedDisconnected"), false));
        if (!MicrophoneChoices.SequenceEqual(choices))
        {
            MicrophoneChoices = choices;
            statusChanged = true;
        }
        // Selection can change without changing the list; consumers retain their ItemsSource.
        if (statusChanged) MicrophonesChanged?.Invoke();
    }

    public void SelectTrayMicrophone(MicrophoneChoice choice)
    {
        if (Exiting || !CanEditRecognition || !choice.Available
            || !MicrophoneChoices.Any(d => d.Id == choice.Id && d.Available) || choice.Id == Config.MicrophoneId) return;
        try
        {
            SavePreference(Config with { MicrophoneId = choice.Id });
            TrayMicrophoneSelected?.Invoke();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // CommitSettings already records the failure and leaves Config untouched.
            Notice?.Invoke(L10n.Get("MainWindow.SaveFailed") + error.Message);
        }
    }
}
