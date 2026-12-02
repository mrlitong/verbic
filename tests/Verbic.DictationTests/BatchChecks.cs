using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Verbic;

internal static partial class Program
{
    sealed class HttpFixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
    static HttpResponseMessage JsonResponse(string text) => new(HttpStatusCode.OK)
    { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    static async Task BatchChecks()
    {
        byte[] audio = new byte[BatchRecognition.MaxChunkBytes + 32002];
        // Continuous voiced PCM forces a sample-aligned cut when no pause is available.
        for (int i = 0; i < audio.Length; i += 2) { audio[i] = 232; audio[i + 1] = 3; }
        var pieces = BatchRecognition.Split(audio).ToArray();
        Check(pieces.Length == 2 && pieces[0].Length == BatchRecognition.MaxChunkBytes
            && pieces.SelectMany(p => p.ToArray()).SequenceEqual(audio), "batch splitting covers every sample once, including a short tail");
        Array.Clear(audio, BatchRecognition.MaxChunkBytes - 2 * 32000, 32000);
        pieces = BatchRecognition.Split(audio).ToArray();
        Check(pieces[0].Length == BatchRecognition.MaxChunkBytes - 32000
            && pieces.SelectMany(p => p.ToArray()).SequenceEqual(audio), "long recordings prefer the last pause without removing any silence or speech");
        Check(BatchRecognition.Split(new byte[BatchRecognition.MaxChunkBytes]).Count() == 1, "exactly five minutes remains one request");
        try { BatchRecognition.Split(new byte[1]).ToArray(); Check(false, "odd PCM rejected"); }
        catch (InvalidDataException) { Check(true, "odd PCM cannot silently lose its final byte"); }

        var fullVocabulary = Enumerable.Range(0, 2000).ToDictionary(i => "term" + i, _ => 4);
        var uploads = new List<byte[]>();
        using var client = new HttpClient(new HttpFixture(async (request, token) =>
        {
            Check(request.Headers.Authorization?.Scheme == "Bearer" && request.Headers.Authorization.Parameter == "fixture-key", "batch authenticates only in the request header");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            Check(root.GetProperty("model").GetString() == BatchRecognition.Model
                && !root.GetProperty("parameters").TryGetProperty("disfluency_removal_enabled", out _), "batch selects its own model and does not invent a polish parameter");
            var messages = root.GetProperty("input").GetProperty("messages");
            Check(messages.GetArrayLength() == 2 && messages[0].GetProperty("content")[0].GetProperty("text").GetString() == "prior context", "authorized context precedes the audio");
            Check(root.GetProperty("parameters").GetProperty("vocabulary").EnumerateObject()
                .All(p => fullVocabulary.TryGetValue(p.Name, out int weight) && p.Value.GetInt32() == weight)
                && root.GetProperty("parameters").GetProperty("vocabulary").EnumerateObject().Count() == 2000,
                "batch forwards all 2000 acoustic hotwords and their weights without LLM filtering");
            string data = messages[1].GetProperty("content")[0].GetProperty("input_audio").GetProperty("data").GetString()!;
            byte[] wav = Convert.FromBase64String(data.Split(',')[1]);
            Check(Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" && BitConverter.ToInt32(wav, 24) == 16000
                && BitConverter.ToInt16(wav, 22) == 1 && BitConverter.ToInt16(wav, 34) == 16
                && BitConverter.ToInt32(wav, 40) == wav.Length - 44, "each request contains a valid mono 16 kHz PCM WAV");
            uploads.Add(wav[44..]);
            return JsonResponse(uploads.Count == 1 ? "{\"output\":{\"text\":\"first word\"}}" : "{\"output\":{\"text\":\"second word\"}}");
        }));
        var trace = new DictationTrace(false, false);
        string result = await new BatchRecognition("fixture-key", fullVocabulary, ["prior context"], client)
            .TranscribeAsync(audio, trace, CancellationToken.None);
        Check(result == "first word\nsecond word" && uploads.SelectMany(x => x).SequenceEqual(audio), "all segments retain their audio and use an unambiguous text boundary");
        var summary = trace.Complete(AttemptOutcome.Success, FailureKind.None, false, false);
        Check(summary.Model == BatchRecognition.Model && summary.Tasks == 2 && summary.Recognition.All(t => t.RequestedMs is not null && t.ResultMs >= t.RequestedMs), "batch diagnostics name the actual model and each measured request");

        foreach (var texts in new[] { new[] { "hello", "" }, new[] { "", "hello" }, new[] { "", "" } })
        {
            int count = 0;
            using var blanks = new HttpClient(new HttpFixture((_, _) => Task.FromResult(JsonResponse(JsonSerializer.Serialize(new { output = new { text = texts[count++] } })))));
            string joined = await new BatchRecognition("key", new Dictionary<string, int>(), [], blanks).TranscribeAsync(audio, new(false, false), default);
            Check(joined == (texts.Any(t => t.Length > 0) ? "hello" : ""), "legal empty segments are skipped; all-empty remains an empty recognition");
        }
        foreach (string bad in new[] { "[]", "null", "{}", "{\"output\":{}}", "{\"output\":{\"text\":null}}", "broken", "{\"code\":\"denied\",\"message\":\"private transcript fixture-key\"}" })
        {
            int calls = 0;
            using var failing = new HttpClient(new HttpFixture((_, _) => { calls++; return Task.FromResult(JsonResponse(bad)); }));
            try { await new BatchRecognition("fixture-key", new Dictionary<string, int>(), [], failing).TranscribeAsync(audio, new(false, false), default); Check(false, "invalid response rejected"); }
            catch (IOException error) { Check(calls == 1 && !error.Message.Contains("fixture-key") && !error.Message.Contains("private transcript"), "protocol failure stops later chunks and does not expose the raw response"); }
        }
        foreach (bool silence in new[] { true, false })
        {
            using var noWords = new HttpClient(new HttpFixture((_, _) =>
            {
                var response = JsonResponse(JsonSerializer.Serialize(new { code = "CLIENT_ERROR", message = silence ? "ASR_RESPONSE_HAVE_NO_WORDS" : "INVALID_AUDIO" }));
                response.StatusCode = HttpStatusCode.BadRequest;
                return Task.FromResult(response);
            }));
            try
            {
                string empty = await new BatchRecognition("key", new Dictionary<string, int>(), [], noWords).TranscribeAsync(new byte[32000], new(false, false), default);
                Check(silence && empty == "", "the provider's exact no-words response is a valid silent segment");
            }
            catch (IOException) { Check(!silence, "other CLIENT_ERROR responses remain failures"); }
        }
        int failedCalls = 0;
        using (var failing = new HttpClient(new HttpFixture((_, _) => Task.FromResult(++failedCalls == 1 ? JsonResponse("{\"output\":{\"text\":\"partial\"}}") : new(HttpStatusCode.Forbidden)))))
        {
            try { await new BatchRecognition("key", new Dictionary<string, int>(), [], failing).TranscribeAsync(audio, new(false, false), default); Check(false, "partial success not delivered"); }
            catch (IOException) { Check(failedCalls == 2, "a later HTTP failure fails the whole transcription without automatic retry"); }
        }
        int timedCalls = 0;
        using (var timed = new HttpClient(new HttpFixture(async (_, token) => { timedCalls++; await Task.Delay(Timeout.Infinite, token); return JsonResponse("{}"); })) { Timeout = TimeSpan.FromMilliseconds(30) })
        {
            try { await new BatchRecognition("key", new Dictionary<string, int>(), [], timed).TranscribeAsync(audio, new(false, false), default); Check(false, "request timeout must fail"); }
            catch (TimeoutException) { Check(timedCalls == 1, "a request deadline becomes a timeout and prevents later chunk requests"); }
        }
        using (var cts = new CancellationTokenSource())
        using (var hanging = new HttpClient(new HttpFixture(async (_, token) => { cts.Cancel(); await Task.Delay(Timeout.Infinite, token); return JsonResponse("{}"); })))
        {
            try { await new BatchRecognition("key", new Dictionary<string, int>(), [], hanging).TranscribeAsync(audio, new(false, false), cts.Token); Check(false, "cancelled request aborted"); }
            catch (OperationCanceledException) { Check(true, "user cancellation aborts the in-flight HTTP request"); }
        }
        using (var f = new Fixture())
        {
            await f.Controller.ToggleAsync();
            for (int i = 0; i < 400; i++) f.Host.Microphones.Single().Emit([1, 2]);
            Check(f.Host.Sessions.Count == 0 && f.Controller.Phase == DictationPhase.Recording, "batch recording never fills the 300-frame streaming queue or starts a cloud session");
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Host.Sessions.Single().Audio.Count == 800 && f.Host.Insertions.Count == 1, "stopped batch audio is transcribed and inserted once");
        }
        using (var f = new Fixture())
        {
            var pending = Gate<string>(); f.Host.QueueSession().RunOverride = (_, _) => pending.Task;
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]);
            await f.Controller.StopAsync(); var completion = f.Controller.Completion;
            Guid id = f.History.Entries.Single().Id;
            Check(f.AudioExists(id), "first recording has persisted PCM before finishing cancellation");
            Check(f.Host.OverlayVisible && f.Host.CancelEnabled, "batch finishing remains visible and cancellable");
            await f.Controller.CancelAsync(); pending.SetResult("late text"); await completion;
            Check(f.Host.Insertions.Count == 0 && f.History.Entries.Count == 0 && !f.AudioExists(id),
                "cancelled first recording deletes history and PCM; late HTTP completion cannot resurrect either");
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true; f.Host.Stream = new FakeStream();
            var failure = Gate<string>(); var session = f.Host.QueueSession(); session.RunOverride = (_, _) => failure.Task;
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]); session.Update("already written");
            await Until(() => f.Host.Stream.Updates.Count > 0);
            failure.SetException(new IOException("failed")); await f.Controller.Completion;
            f.Host.StreamingOutput = false;
            await f.Controller.RetryLastAsync(); await f.Controller.Completion;
            Check(f.Host.Insertions.Count == 0 && f.Host.Results.Last().Text == "recognized", "switching from a partly delivered stream to a batch retry never pastes duplicate text");
        }
    }
}
