using System.IO;
namespace Verbic;

internal static partial class PreviewDiagnostics
{
    sealed record DesignStateCoverage(string State, bool Applicable, string? Reason, string[] Files);

    static List<DesignStateCoverage> DesignCoverage(string folder, Action<bool,string> check)
    {
        // Design README IDs point to the same fixtures used by runtime behaviour and layout checks.
        var targets = new Dictionary<string,string[]>
        {
            ["T1"]=["T1"], ["T2"]=["T2"], ["T3"]=["T3"], ["T4"]=["T4"], ["T5"]=["T5"], ["T6"]=["T6"], ["T7"]=["T7"],
            ["D1"]=["dictionary"], ["D2"]=["dictionary-selected"], ["D3"]=["dictionary-empty"], ["D4"]=["dictionary-edit"],
            ["S1"]=["settings"], ["S2"]=["settings-key-editing","settings-key-empty","settings-key-testing","settings-key-failed","settings-key-other-error","settings-key-correction-unavailable"],
            ["S3"]=["settings-capturing"], ["S4"]=["settings-audio","settings-audio-on","settings-audio-off","settings-bottom"], ["S5"]=["settings","settings-audio"],
            ["P1"]=["permissions","permissions-granted"], ["P2"]=["history-clear"], ["B1"]=["backup-export"], ["B2"]=["backup-confirm"],
            ["F1"]=["overlay-connecting","overlay-recording","overlay-no-sound","overlay-reconnecting","overlay-reconnecting-no-sound","overlay-transcribing","overlay-processing-hint","overlay-retrying","overlay-cancelling"],
            ["F2"]=["result","result-copied","result-retry","result-retry-copy","result-error","result-audio-unavailable","result-audio-restore-failed","result-streaming","result-long"], ["F3"]=["overlay-document"],
            ["K1"]=["T1"], ["W1"]=["T1"],
            ["history-disabled"]=["T5-history-disabled"], ["settings-busy"]=["settings-busy"],
            ["microphone-unavailable"]=["settings-microphone-disconnected","settings-no-microphones"],
            ["backup-completed"]=["backup-done","backup-restored"], ["dictionary-feedback"]=["dictionary-imported","dictionary-deleted"], ["dictionary-single"]=["dictionary-single"]
        };
        var result = new List<DesignStateCoverage>();
        foreach (var (state, names) in targets)
        {
            string? reason = state == "P1" && !preview.PermissionGuide ? "macOS permissions only" : state == "W1" && !Windows ? "Windows frame only" : null;
            if (reason is not null) { result.Add(new(state,false,reason,[])); continue; }
            var themes = state is "K1" or "S5" ? new[] {"dark"} : new[] {"light","dark"};
            string[] files = L10n.Languages.SelectMany(l=>names.SelectMany(name=>themes.SelectMany(theme=>Scales.Select(scale=>$"{l.Culture}/{name}-{theme}{(scale==1 ? "" : "@2x")}.png")))).ToArray();
            check(files.All(f=>File.Exists(Path.Combine(folder,f))), $"design state {state}: every language, theme and scale is captured");
            result.Add(new(state,true,null,files));
        }
        return result;
    }
}
