using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Verbic;

// The acceptance VM uses the installed shipping app, its ordinary UI actions, and the
// real OS installers. This driver only replaces the test operator's button press.
internal static class HostedUpdateDiagnostics
{
    public static void Attach(string[]? args, AppState state, MainWindow window, Action quit)
    {
        int flag = Array.IndexOf(args ?? [], "--upgrade-acceptance");
        if (args is null || flag < 0 || flag + 2 >= args.Length || !Guid.TryParseExact(args[flag + 2], "N", out _) ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            !state.Vocabulary.Words.Contains("upgrade-" + args[flag + 2])) return;
        string action = args[flag + 1];
        void Changed()
        {
            File.WriteAllText(Path.Combine(state.Folder, "upgrade-observed.txt"), state.UpdateStage.ToString());
            if (state.UpdateStage != UpdateStage.Ready) return;
            state.UpdatesChanged -= Changed;
            if (action == "click")
                Dispatcher.UIThread.Post(() => window.RestartUpdate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            if (action == "quit") Dispatcher.UIThread.Post(quit);
        }
        state.UpdatesChanged += Changed;
        Changed();
        if (action == "manual") window.SettingsPage.CheckUpdate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
