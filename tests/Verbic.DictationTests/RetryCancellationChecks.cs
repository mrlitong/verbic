using System.IO;
using Verbic;

internal static partial class Program
{
    static async Task RetryCancellationChecks()
    {
        foreach (bool streaming in new[] { false, true })
        foreach (bool fromHistory in new[] { false, true })
        foreach (string partial in new[] { "original partial", "" })
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = streaming;
            Guid id = f.History.Begin();
            byte[] pcm = [1, 2, 3, 4];
            f.History.SaveAudio(id, pcm);
            f.History.Fail(id, partial, "original failure");
            var original = f.History.Find(id)!;
            var pending = Gate<string>();
            var session = f.Host.QueueSession();
            session.RunOverride = (_, _) => pending.Task;
            await f.Controller.RetryHistoryAsync(id);
            var completion = f.Controller.Completion;
            Check(f.History.Find(id)!.Status == HistoryStatus.Processing && f.AudioExists(id),
                "retry is processing with its original PCM retained");
            if (streaming) session.Update("new partial from cancelled retry");
            await f.Controller.CancelAsync();
            pending.SetResult("late cancelled result");
            await completion;
            Check(f.Controller.IsIdle && f.History.Find(id) == original && f.AudioExists(id)
                && f.History.ReadAudio(id).SequenceEqual(pcm) && f.History.CanRetry(original),
                "cancelled retry restores original error, partial text, identity, timestamp and PCM");
            Check(f.Host.Results.Count == 0 && f.Host.Insertions.Count == 0 && !f.Host.CancelEnabled && !f.Host.OverlayVisible,
                "cancelled retry and its late result neither show a card nor deliver text");
            var reloaded = new HistoryStore(f.Root); reloaded.Load();
            Check(reloaded.Find(id) == original && reloaded.CanRetry(original),
                "cancelled retry remains failed and retryable after restart");
            Check(f.Controller.CanShowLastResult, "tray last result is available even for a failure without partial text");
            f.Controller.ShowLastResult();
            Check(f.Host.Results.Single() == (partial, "original failure", true, true),
                "explicit tray last result shows the original failure with Retry");
            if (fromHistory) await f.Controller.RetryHistoryAsync(id);
            else await f.Controller.RetryLastAsync();
            await f.Controller.Completion;
            Check(f.History.Entries.Single().Id == id && f.History.Find(id)!.Status == HistoryStatus.Completed
                && f.Host.Sessions.Last().Audio.SequenceEqual(pcm) && f.Host.Microphones.Count == 0 && !f.AudioExists(id),
                "history and last-result retry reuse the same restored entry and audio successfully");
        }

        foreach (string text in new[] { "", "  ", "new partial" })
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            Guid id = f.History.Begin(); f.History.SaveAudio(id, [1, 2]);
            f.History.Fail(id, "original partial", "original failure");
            var pending = Gate<string>();
            var session = f.Host.QueueSession(); session.RunOverride = (_, _) => pending.Task;
            await f.Controller.RetryHistoryAsync(id);
            session.Update(text);
            pending.SetException(new IOException("retry failure"));
            await f.Controller.Completion;
            var failed = f.History.Find(id)!;
            Check(failed.Text == (string.IsNullOrWhiteSpace(text) ? "original partial" : text)
                && failed.Error == "retry failure" && f.History.CanRetry(failed),
                "failed retry replaces partial text only when new nonempty text is available");
        }

        using (var f = new Fixture())
        {
            f.History.SetRetention(0);
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([2, 2]);
            f.Host.Microphones.Single().Fail("unplugged");
            await Until(() => f.Controller.IsIdle);
            var pending = Gate<string>(); f.Host.QueueSession().RunOverride = (_, _) => pending.Task;
            await f.Controller.RetryLastAsync(); var completion = f.Controller.Completion;
            await f.Controller.CancelAsync(); pending.SetResult("late"); await completion;
            await f.Controller.RetryLastAsync(); await f.Controller.Completion;
            Check(f.Host.Results.Last().Text == "recognized" && f.Host.Microphones.Count == 1
                && f.History.Entries.Count == 0 && !Directory.EnumerateFiles(f.Root, "*.pcm").Any(),
                "cancelled memory-only retry can retry again without persisting audio");
        }
    }
}
