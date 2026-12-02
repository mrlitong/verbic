using System.Security.Cryptography;
using System.Text.Json;

namespace Verbic;

// Used by the disposable hosted runner after each real installation. Only reads the
// fixture credential after the random dictionary and history sentinels match.
internal static class UpgradeFixtureDiagnostics
{
    public static int Run(string[] args, IKeyStore keys)
    {
        if (args.Length != 2 || !Guid.TryParseExact(args[1], "N", out var id) ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted") return 2;
        var vocabulary = new VocabularyStore(System.IO.Path.Combine(Settings.Folder, "dictionary.json"));
        vocabulary.Load();
        string marker = "upgrade-" + args[1];
        if (!vocabulary.Words.Contains(marker)) return 3;
        var history = new HistoryStore(System.IO.Path.Combine(Settings.Folder, "history"));
        history.Load();
        if (history.Find(id) is not { } entry ||
            entry.Text != marker || !history.CanRetry(entry)) return 3;
        var settings = Settings.Load();
        bool credential = keys.Load() == marker;
        byte[] pcm = history.ReadAudio(id);
        history.BeginRetry(id);
        history.CancelRetry(entry);
        Console.WriteLine(JsonSerializer.Serialize(new { version = ReleaseUpdate.Current.ToString(), stable = ReleaseUpdate.Stable,
            credential, settings.Shortcut, settings.Language, settings.AutomaticUpdates, retry = history.CanRetry(entry),
            pcm = Convert.ToHexString(SHA256.HashData(pcm)) }));
        return credential ? 0 : 4;
    }
}
