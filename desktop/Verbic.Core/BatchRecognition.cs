using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Verbic;

// Receives stopped audio only. Each HTTP request contains at most five minutes;
// a failure leaves the caller's complete recording available for an explicit retry.
internal sealed class BatchRecognition(string key, IReadOnlyDictionary<string, int> vocabulary,
    IReadOnlyList<string> context, HttpClient? client = null)
{
    internal const string Model = "qwen-audio-3.1-asr-flash";
    internal const int BytesPerSecond = 32000, MaxChunkBytes = 300 * BytesPerSecond;
    static readonly HttpClient shared = new() { Timeout = Timeout.InfiniteTimeSpan };
    readonly Dictionary<string, int> hotwords = new(vocabulary);
    readonly string[] previous = context.TakeLast(5)
        .Select(text => string.Concat(text.EnumerateRunes().Take(400).Select(r => r.ToString()))).ToArray();

    internal static IEnumerable<ReadOnlyMemory<byte>> Split(byte[] pcm, int maxChunkBytes = MaxChunkBytes)
    {
        if (pcm.Length % 2 != 0) throw new InvalidDataException(L10n.Get("Recognition.InvalidAudio"));
        for (int offset = 0; offset < pcm.Length;)
        {
            int size = Math.Min(maxChunkBytes, pcm.Length - offset);
            if (offset + size < pcm.Length)
            {
                // Choose the latest 800 ms pause in the last ten seconds of this chunk.
                const int quiet = BytesPerSecond * 8 / 10;
                for (int end = size; end >= size - 10 * BytesPerSecond; end -= 3200)
                    if (!SpeechPause.HasSpeech(pcm.AsSpan(offset + end - quiet, quiet)))
                    { size = end; break; }
            }
            yield return pcm.AsMemory(offset, size);
            offset += size;
        }
    }

    internal static byte[] Wav(ReadOnlyMemory<byte> pcm)
    {
        byte[] wav = new byte[44 + pcm.Length];
        "RIFF"u8.CopyTo(wav); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), wav.Length - 8);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8)); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), 16000);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), BytesPerSecond);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36)); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), pcm.Length);
        pcm.CopyTo(wav.AsMemory(44));
        return wav;
    }

    public async Task<string> TranscribeAsync(byte[] pcm, DictationTrace trace, CancellationToken token)
    {
        var texts = new List<string>();
        foreach (var chunk in Split(pcm))
        {
            token.ThrowIfCancellationRequested();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(60));
            var messages = new List<object>();
            foreach (string text in previous)
                messages.Add(new { role = "user", content = new[] { new { type = "input_text", text } } });
            messages.Add(new { role = "user", content = new[] { new { type = "input_audio",
                input_audio = new { data = "data:audio/wav;base64," + Convert.ToBase64String(Wav(chunk)) } } } });
            var parameters = new Dictionary<string, object> { ["format"] = "wav", ["sample_rate"] = "16000" };
            if (hotwords.Count > 0) parameters["vocabulary"] = hotwords;
            using var request = new HttpRequestMessage(HttpMethod.Post,
                "https://dashscope.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Content = JsonContent.Create(new { model = Model, input = new { messages }, parameters });
            var timing = trace.AddTask(Guid.NewGuid().ToString());
            timing.RequestedMs = trace.ElapsedMs; timing.Bytes = chunk.Length;
            try
            {
                using var response = await (client ?? shared).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
                timing.HttpStatus = (int)response.StatusCode;
                timing.RequestId = CloudDiagnostics.RequestId(response);
                if (!response.IsSuccessStatusCode)
                {
                    trace.Cloud(DiagnosticArea.Recognition, (int)response.StatusCode, requestId: CloudDiagnostics.RequestId(response), error: DiagnosticError.Http);
                    if (response.StatusCode == System.Net.HttpStatusCode.BadRequest)
                    {
                        var safe = await CloudDiagnostics.ErrorAsync(response, budget.Token);
                        trace.Cloud(DiagnosticArea.Recognition, (int)response.StatusCode, safe.Code, safe.RequestId, DiagnosticError.Http);
                        if (safe.NoWords) { timing.ResultMs = trace.ElapsedMs; continue; }
                    }
                    string detail = L10n.Format("Recognition.HttpError", (int)response.StatusCode);
                    if (RecognitionAuthorizationException.IsDenied(response.StatusCode)) throw new RecognitionAuthorizationException(detail) { HttpStatus = (int)response.StatusCode };
                    throw new RecognitionServiceException(detail) { HttpStatus = (int)response.StatusCode };
                }
                trace.Cloud(DiagnosticArea.Recognition, (int)response.StatusCode, requestId: CloudDiagnostics.RequestId(response));
                using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(budget.Token), cancellationToken: budget.Token);
                var root = body.RootElement;
                timing.RequestId ??= DiagnosticSafety.RequestId(root);
                if (root.ValueKind != JsonValueKind.Object) throw new IOException(L10n.Get("Recognition.InvalidResponse"));
                if (root.TryGetProperty("code", out _))
                {
                    trace.Cloud(DiagnosticArea.Recognition, (int)response.StatusCode, DiagnosticSafety.Provider(root), DiagnosticSafety.RequestId(root), DiagnosticError.Http);
                    throw new IOException(L10n.Get("Recognition.RequestFailed"));
                }
                if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Object
                    || !output.TryGetProperty("text", out var value) || value.ValueKind != JsonValueKind.String)
                    throw new IOException(L10n.Get("Recognition.InvalidResponse"));
                string text = value.GetString()!;
                if (!string.IsNullOrWhiteSpace(text)) texts.Add(text.Trim());
                timing.ResultMs = trace.ElapsedMs;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { trace.Cloud(DiagnosticArea.Recognition, null, error: DiagnosticError.Timeout); throw new TimeoutException(L10n.Get("App.ResultTimeout")); }
            catch (JsonException)
            { throw new IOException(L10n.Get("Recognition.InvalidResponse")); }
            finally { trace.RecognitionWaitMs = (trace.RecognitionWaitMs ?? 0) + trace.ElapsedMs - timing.RequestedMs!.Value; }
        }
        token.ThrowIfCancellationRequested();
        return string.Join("\n", texts);
    }
}
