using Verbic;

internal static partial class Program
{
    static async Task NoSpeechChecks()
    {
        foreach (bool streaming in new[] { false, true })
        foreach (bool retry in new[] { false, true })
        foreach (string text in new[] { "", " \t\n" })
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = streaming;
            f.Host.QueueSession().Text = text;
            Guid id;
            if (retry)
            {
                id = f.History.Begin();
                f.History.SaveAudio(id, [1, 2]);
                f.History.Fail(id, "", "interrupted");
                await f.Controller.RetryHistoryAsync(id);
            }
            else
            {
                await f.Controller.ToggleAsync();
                id = f.History.Entries.Single().Id;
                f.Host.Microphones.Single().Emit([1, 2]);
                await f.Controller.StopAsync();
            }
            await f.Controller.Completion;
            var result = f.Host.Results.Single();
            Check(result.Error && !result.Retry && result.Message == L10n.Get("App.NoSpeech"),
                $"no speech gives one error without retry (streaming={streaming}, history retry={retry})");
            Check(f.Controller.IsIdle && !f.Host.OverlayVisible && !f.Host.CancelEnabled
                && f.Host.Sessions.All(s => s.Disposals == 1) && f.Host.Microphones.All(m => m.Disposals == 1),
                "no speech releases recording resources and UI");
            Check(f.History.Find(id) is null && !f.AudioExists(id) && f.Host.Insertions.Count == 0,
                "no speech removes the history entry and recording without inserting text");
            var loaded = new HistoryStore(f.Root); loaded.Load();
            Check(loaded.Entries.Count == 0, "no speech leaves no history after reload");
            int sessions = f.Host.Sessions.Count;
            await f.Controller.RetryLastAsync();
            Check(f.Host.Sessions.Count == sessions, "no speech leaves no in-memory audio to retry");
        }
    }
}
