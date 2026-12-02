using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Verbic;

internal static class StreamingCloudChecks
{
    internal static async Task<int> RunAsync(string audioPath, string reportPath)
    {
        var checks = new List<string>(); var trials = new List<object>();
        void Check(bool ok, string name)
        {
            if (!ok) throw new Exception(name);
            checks.Add(name); Console.WriteLine("PASS " + name);
        }
        string? key = null;
        try
        {
            key = KeyStore.Load(true) ?? throw new Exception("No configured credential");
            byte[] pcm = File.ReadAllBytes(audioPath);
            pcm = [.. pcm, .. new byte[96000], .. pcm, .. new byte[32000]];
            using var standby = new RecognitionStandby();
            await standby.EnsureAsync(key);
            Console.WriteLine("Idle transport prepared; waiting 35 seconds without starting recognition.");
            await Task.Delay(TimeSpan.FromSeconds(35));
            for (int run = 0; run < 2; run++)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                int segments = 0;
                Task next = Task.CompletedTask;
                await using var session = new SentenceRecognitionSession(() =>
                {
                    var request = new DashScopeSession(key, true); segments++;
                    Check(standby.TryTake(key, request), "prepared transport available for recording " + run + " segment " + segments);
                    next = standby.EnsureAsync(key);
                    return request;
                });
                var watch = Stopwatch.StartNew();
                await session.ConnectAsync(timeout.Token);
                double startMs = watch.Elapsed.TotalMilliseconds;
                var channel = Channel.CreateUnbounded<byte[]>();
                bool ended = false, confirmedGrows = true; int intermediate = 0, confirmedBeforeEnd = 0; int updates = 0;
                string confirmed = "";
                session.Updated += update =>
                {
                    updates++; if (!ended && !string.IsNullOrWhiteSpace(update.Text)) intermediate++;
                    confirmedGrows &= update.ConfirmedText.StartsWith(confirmed, StringComparison.Ordinal);
                    if (!ended && update.ConfirmedText.Length > confirmed.Length) confirmedBeforeEnd++;
                    confirmed = update.ConfirmedText;
                };
                var result = session.RunAsync(channel.Reader, timeout.Token);
                for (int offset = 0; offset < pcm.Length; offset += 3200)
                {
                    await channel.Writer.WriteAsync(pcm.AsSpan(offset, Math.Min(3200, pcm.Length - offset)).ToArray());
                    await Task.Delay(100, timeout.Token);
                }
                ended = true; channel.Writer.Complete();
                string text = await result;
                Check(intermediate > 0, "text arrives before recording ends " + run);
                Check(text.Contains("语音识别"), "final public sample recognized " + run);
                Check(confirmedBeforeEnd > 0, "sentences finalize during pauses before recording ends " + run);
                Check(confirmedGrows && confirmed == text, "confirmed prefix only grows and matches the final result " + run);
                trials.Add(new { run, startMs, updates, intermediate, confirmedBeforeEnd, text });
                await next;
            }
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new { ok = true, checks, trials }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception e)
        {
            var error = key is null ? e.Message : e.Message.Replace(key, "[redacted]");
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new { ok = false, checks, trials, error }));
            Console.WriteLine("FAIL; see report"); return 1;
        }
    }
}
