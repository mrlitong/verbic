using System.Diagnostics;
using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Verbic;

internal static class CloudChecks
{
    public static async Task<int> RunAsync(string audioPath, string reportPath)
    {
        string folder = Path.Combine(Path.GetTempPath(), "verbic-history-cloud-" + Guid.NewGuid());
        var checks = new List<string>(); var trials = new List<object>(); string? key = null;
        void Check(bool ok, string label)
        {
            if (!ok) throw new Exception(label);
            checks.Add(label); Console.WriteLine("PASS " + label);
        }
        try
        {
            byte[] pcm = File.ReadAllBytes(audioPath);
            if (pcm.Length < 32000 || pcm.Length % 2 != 0) throw new InvalidDataException("Expected public 16 kHz mono PCM audio.");
            // Exercise the production encoder without opening a microphone device.
            using (var buffer = new AudioSampleBuffer())
            {
                float[] samples = new float[1600];
                for (int offset = 0; offset < pcm.Length; offset += samples.Length * 2)
                {
                    int sampleCount = Math.Min(samples.Length, (pcm.Length - offset) / 2);
                    for (int i = 0; i < sampleCount; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(offset + i * 2, 2)) / 32768f;
                    buffer.Append(samples.AsSpan(0, sampleCount));
                }
                byte[] encoded = buffer.Snapshot();
                Check(encoded.Length == pcm.Length, "production-encoder-preserves-public-sample-duration");
                pcm = encoded;
            }
            key = KeyStore.Load(throwOnError: true) ?? throw new InvalidOperationException("No configured provider credential.");
            var history = new HistoryStore(folder); history.Load();
            Guid failed = history.Begin();
            history.SaveAudio(failed, pcm);
            string partial = ""; bool interrupted = false;
            // Interrupt an actual streaming request; do not change system networking.
            using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
            await using (var session = new DashScopeSession(key, true))
            {
                session.Updated += result => partial = result.Text;
                await session.ConnectAsync(cancel.Token);
                var frames = Channel.CreateUnbounded<byte[]>();
                Task<string> response = session.RunAsync(frames.Reader, cancel.Token);
                for (int offset = 0; offset < Math.Min(pcm.Length, 32000); offset += 3200)
                {
                    await frames.Writer.WriteAsync(pcm.AsSpan(offset, Math.Min(3200, pcm.Length - offset)).ToArray(), cancel.Token);
                    await Task.Delay(100, cancel.Token);
                }
                cancel.Cancel(); frames.Writer.TryComplete();
                try { await response.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException) { interrupted = true; }
            }
            Check(interrupted, "real-stream-request-interrupted");
            history.Fail(failed, partial, "测试主动中断识别请求");
            Check(history.CanRetry(history.Find(failed)!), "interrupted-request-retains-retry-audio");

            Guid newer = history.Begin(); history.SaveAudio(newer, pcm);
            string freshText = await RecognizeAsync(key, pcm, "new-recording", trials, ["今天介绍语音识别模型。", "阿里云提供多种人工智能服务。"]);
            Check(freshText.Contains("语音识别") && freshText.Contains("模型"), "new-recording-recognizes-public-speech");
            history.Complete(newer, freshText);
            Check(history.ReadAudio(failed).SequenceEqual(pcm), "new-success-preserves-older-failed-audio");
            Check(!File.Exists(Path.Combine(folder, newer.ToString("N") + ".pcm")), "new-success-removes-own-recording");

            history = new HistoryStore(folder); history.Load();
            Check(history.Find(newer)!.Text == freshText && history.CanRetry(history.Find(failed)!), "restart-restores-success-and-independent-failure");
            int count = history.Entries.Count;
            byte[] retryAudio = history.ReadAudio(failed);
            history.BeginRetry(failed);
            string retryText = await RecognizeAsync(key, retryAudio, "retry-after-restart", trials, history.RecognitionContext(true));
            Check(retryText.Contains("语音识别") && retryText.Contains("模型"), "saved-recording-recognized-by-real-provider");
            history.Complete(failed, retryText);
            Check(history.Entries.Count == count && history.Find(failed)!.Text == retryText, "retry-updates-original-history-entry");
            Check(Directory.GetFiles(folder, "*.pcm").Length == 0, "all-successful-audio-removed");
            history = new HistoryStore(folder); history.Load();
            Check(history.Entries.All(e => e.Status == HistoryStatus.Completed) && history.Find(failed)!.Text == retryText, "retry-result-survives-second-restart");

            var cancelled = history.Begin(); history.SaveAudio(cancelled, pcm); history.Delete(cancelled);
            Check(history.Find(cancelled) is null && Directory.GetFiles(folder, "*.pcm").Length == 0, "cancel-removes-record-and-audio");
            history.SetRetention(0);
            Guid ephemeral = history.Begin(); history.SaveAudio(ephemeral, pcm); history.Complete(ephemeral, freshText);
            Check(history.Entries.Count == 0 && !File.ReadAllText(Path.Combine(folder, "history.json")).Contains("语音识别")
                && Directory.GetFiles(folder, "*.pcm").Length == 0, "never-mode-does-not-persist-real-result-or-audio");
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new
            {
                ok = true, model = DashScopeSession.Model, audioSeconds = pcm.Length / 32000.0,
                source = "https://isv-data.oss-cn-hangzhou.aliyuncs.com/ics/MaaS/ASR/test_audio/asr_example_zh.wav",
                scope = "Production sample encoder, real provider and history store; request cancellation is injected; no App UI orchestration, microphone, clipboard or target-app insertion.",
                checks, trials
            }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{checks.Count} live checks passed."); return 0;
        }
        catch (Exception error)
        {
            string message = key is null ? error.Message : error.Message.Replace(key, "[redacted]");
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new { ok = false, checks, error = message }));
            Console.WriteLine("Live checks failed; see report."); return 1;
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    static async Task<string> RecognizeAsync(string key, byte[] pcm, string scenario, List<object> trials, IReadOnlyList<string> context)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var vocabulary = new Dictionary<string, int> { ["语音识别"] = 4, ["模型"] = 4 };
        await using var session = new DashScopeSession(key, true, vocabulary, context);
        var clock = Stopwatch.StartNew();
        await session.ConnectAsync(timeout.Token);
        double connected = clock.Elapsed.TotalSeconds;
        var channel = Channel.CreateUnbounded<byte[]>();
        Task<string> response = session.RunAsync(channel.Reader, timeout.Token);
        for (int offset = 0; offset < pcm.Length; offset += 3200)
        {
            int size = Math.Min(3200, pcm.Length - offset);
            double due = connected + (offset + size) / 32000.0;
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, due - clock.Elapsed.TotalSeconds)), timeout.Token);
            await channel.Writer.WriteAsync(pcm.AsSpan(offset, size).ToArray(), timeout.Token);
        }
        double stopped = clock.Elapsed.TotalSeconds;
        channel.Writer.TryComplete();
        string text = await response;
        trials.Add(new { scenario, text, contextMessages = context.Count, hotwords = vocabulary.Count, connectSeconds = connected, finishAfterAudioSeconds = clock.Elapsed.TotalSeconds - stopped });
        return text;
    }
}
