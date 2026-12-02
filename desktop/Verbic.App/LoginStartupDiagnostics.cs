using Avalonia.Controls;
namespace Verbic;

internal static partial class PreviewDiagnostics
{
    sealed class FakeLoginStartup
    {
        public LoginStartupState State;
        public int Changes, Opens;
        public bool Success = true;
        public TaskCompletionSource<bool>? Pending;
        public LoginStartupPorts Ports => new(() => Task.FromResult(State), async enabled =>
        {
            Changes++;
            bool success = Pending is { } pending ? await pending.Task : Success;
            if (success) State = enabled ? LoginStartupState.On : LoginStartupState.Off;
            return success;
        }, () => Opens++);
    }

    static void LoginStartupBehaviour(Action<bool, string> check)
    {
        var fixture = NewFixture();
        var system = new FakeLoginStartup();
        fixture.State.LoginStartup = new(system.Ports);
        var window = OpenSettings(fixture);
        var toggle = Find<CheckBox>(window, "LoginStartupToggle");
        check(toggle.IsChecked == false && system.Changes == 0, "login startup: showing settings reads without registering");
        system.Pending = new();
        toggle.IsChecked = true; Press(toggle);
        check(toggle.IsChecked == true, "login startup: pending enable keeps the requested switch position");
        check(!toggle.IsEnabled && system.Changes == 1, "login startup: native operation leaves UI responsive and prevents a second change");
        _ = fixture.State.LoginStartup.ChangeAsync(false);
        check(system.Changes == 1, "login startup: repeated clicks do not queue a conflicting write");
        // Run can be written even when clearing StartupApproved fails: show readback, not the old value.
        system.State = LoginStartupState.On;
        system.Pending.SetResult(false); Pump(); system.Pending = null;
        check(toggle.IsChecked == true && toggle.IsEnabled && Find<TextBlock>(window, "LoginStartupError").IsVisible,
            "login startup: partial failure keeps actual state and shows inline error");
        system.Pending = new();
        toggle.IsChecked = false; Press(toggle); Pump();
        check(toggle.IsChecked == false && !toggle.IsEnabled, "login startup: pending disable keeps the requested switch position");
        system.Pending.SetResult(true); Pump(); system.Pending = null;
        check(toggle.IsChecked == false && !Find<TextBlock>(window, "LoginStartupError").IsVisible && !System.IO.File.Exists(fixture.SettingsPath),
            "login startup: successful change clears error and never saves preferences");
        system.State = Windows ? LoginStartupState.On : LoginStartupState.RequiresApproval;
        window.SettingsPage.Enter(); Pump();
        check(toggle.IsChecked == Windows && Find<Button>(window, "LoginStartupSettings").IsVisible == !Windows,
            "login startup: returning to settings reflects external changes and mac consent");
        if (!Windows)
        {
            int changes = system.Changes;
            Press(Find<Button>(window, "LoginStartupSettings"));
            check(system.Opens == 1 && system.Changes == changes, "login startup: consent button opens settings without registering");
        }
        CloseSettings(window);

        // A refresh already in flight when the user clicks must not overwrite the newer readback.
        var pendingRead = new TaskCompletionSource<LoginStartupState>();
        int reads = 0;
        var state = new LoginStartup(new(() => ++reads == 1 ? pendingRead.Task : Task.FromResult(LoginStartupState.Off), _ => Task.FromResult(true)));
        _ = state.RefreshAsync(); _ = state.ChangeAsync(false);
        pendingRead.SetResult(LoginStartupState.On); Pump();
        check(state.State == LoginStartupState.Off, "login startup: stale read cannot undo the result of a user change");
    }
}
