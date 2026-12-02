using System.Text.Json;
using Verbic;

internal static partial class Program
{
    static async Task ReadyFailureChecks()
    {
        foreach (bool streaming in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = streaming;
            f.Host.OpenGate = Gate<bool>();
            f.Host.ShowError = new InvalidOperationException("test-key private-speech");
            var starting = f.Controller.ActivateAsync(Confirm(Press()));
            await f.Host.OpenEntered.Task;
            Check(!f.Host.OverlayVisible && f.Controller.Phase == DictationPhase.Connecting,
                $"{streaming}: confirmation precedes blocked device startup");
            f.Host.OpenGate.SetResult(true);
            await starting;
            await Until(() => f.Controller.IsIdle && f.Host.ReadyFailures.Count > 0);
            var mic = f.Host.Microphones.Single();
            Check(mic.Disposals == 1 && mic.Stops == 1,
                $"{streaming}: hidden ready-task failure stops and releases capture");
            Check(f.Host.ReadyFailures.Count == 1 && f.Host.Results.Count == 1,
                $"{streaming}: ready failure is recorded and follows the existing failure flow");
            await LocalDiagnostics.WriteReadyFailureAsync(f.Root, f.Host.ReadyFailures.Single());
            string json = await File.ReadAllTextAsync(Path.Combine(f.Root, "diagnostics", "events-0.jsonl"));
            Check(JsonDocument.Parse(json).RootElement.GetProperty("Event").GetProperty("Area").GetString() == "Microphone",
                $"{streaming}: ready failure uses the existing local diagnostic log");
            Check(!json.Contains("test-key") && !json.Contains("private-speech")
                && f.Host.ReadyFailures.Single().Error == ReadyFailureCategory.InvalidOperation,
                $"{streaming}: ready-failure diagnostics retain category and code without exception text");
            if (streaming) await f.Controller.Completion;
        }
    }
}
