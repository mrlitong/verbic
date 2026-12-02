namespace Verbic;

internal enum LoginStartupState { Off, On, RequiresApproval }

// System state belongs to this computer, never Settings or the backup. Native calls run on
// a worker; OpenSettings is a separate explicit user action on the UI thread.
internal sealed record LoginStartupPorts(Func<Task<LoginStartupState>> Read, Func<bool, Task<bool>> Change, Action? OpenSettings = null)
{
    public static readonly LoginStartupPorts Disabled = new(() => Task.FromResult(LoginStartupState.Off), _ => Task.FromResult(false));
}

internal sealed class LoginStartup(LoginStartupPorts ports)
{
    int revision;
    public LoginStartupState State { get; private set; }
    public bool Changing { get; private set; }
    public bool RequestedEnabled { get; private set; }
    public bool Failed { get; private set; }
    public event Action? Changed;

    public async Task RefreshAsync()
    {
        if (Changing) return;
        int request = ++revision;
        var state = await ports.Read();
        // A read started before a click or a later refresh must not overwrite its result.
        if (request != revision) return;
        State = state;
        Changed?.Invoke();
    }

    public async Task ChangeAsync(bool enabled)
    {
        if (Changing) return;
        ++revision;
        RequestedEnabled = enabled;
        Changing = true;
        Failed = false;
        Changed?.Invoke();
        // Read back even after a partial failure (e.g. Run written, approval delete denied).
        bool success = await ports.Change(enabled);
        State = await ports.Read();
        Failed = !success || (enabled ? State == LoginStartupState.Off : State != LoginStartupState.Off);
        Changing = false;
        Changed?.Invoke();
    }

    public void OpenSettings() => ports.OpenSettings?.Invoke();
}
