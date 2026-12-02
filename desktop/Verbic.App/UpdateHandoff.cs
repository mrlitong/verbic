using System.Diagnostics;
using System.IO;

namespace Verbic;

internal static class UpdateHandoff
{
    // The helper has opened its own package handle / completed Sparkle staging and holds
    // the launch lock before the app is allowed to exit. EOF leaves the running app intact.
    internal static async Task Start(string executable, IEnumerable<string> arguments, CancellationToken token)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardInput = true, CreateNoWindow = true };
        foreach (string a in arguments) info.ArgumentList.Add(a);
        using var child = Process.Start(info) ?? throw new IOException();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMinutes(3));
        if (await child.StandardOutput.ReadLineAsync(budget.Token) != "READY") throw new IOException();
        await child.StandardInput.WriteLineAsync("APPLY");
        await child.StandardInput.FlushAsync();
    }
}
