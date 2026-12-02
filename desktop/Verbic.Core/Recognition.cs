using System.IO;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Verbic;

// Preserve the original diagnostic text and IOException behaviour. Only settings connection
// testing gives this explicitly classified provider/HTTP failure a friendlier localized message.
internal interface ICloudFailure
{
    int? HttpStatus { get; }
    ProviderCode? Provider { get; }
    string? RequestId { get; }
}
internal sealed class RecognitionServiceException(string message, Exception? inner = null) : IOException(message, inner), ICloudFailure
{
    public int? HttpStatus { get; init; }
    public ProviderCode? Provider { get; init; }
    public string? RequestId { get; init; }
}
internal sealed class RecognitionAuthorizationException(string message, Exception? inner = null) : IOException(message, inner), ICloudFailure
{
    public int? HttpStatus { get; init; }
    public ProviderCode? Provider { get; init; }
    public string? RequestId { get; init; }
    internal static bool IsDenied(HttpStatusCode status) => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
}

public record Transcript(string Text, bool IsFinal, string ConfirmedText = "");

// Provider boundary: clients consume PCM frames and transcript events, not vendor messages.
public interface IRecognitionSession : IAsyncDisposable
{
    event Action<Transcript>? Updated;
    event Action<bool>? Reconnecting { add { } remove { } }
    Task ConnectAsync(CancellationToken token);
    Task<string> RunAsync(ChannelReader<byte[]> audio, CancellationToken token);
    void AttachTrace(DictationTrace trace) { }
}

public sealed class DashScopeSession(string key, bool polish, IReadOnlyDictionary<string, int>? vocabulary = null,
    IReadOnlyList<string>? context = null) : IRecognitionSession
{
    public const string Model = "qwen-audio-3.1-asr-flash-message";
    WebSocket? socket;
    readonly Func<CancellationToken, Task<WebSocket>>? openTransport;
    readonly TimeProvider clock = TimeProvider.System;
    internal DashScopeSession(string key, bool polish, Func<CancellationToken, Task<WebSocket>> openTransport,
        TimeProvider clock) : this(key, polish)
    { this.openTransport = openTransport; this.clock = clock; }
    public event Action<bool>? Reconnecting;
    Task<JsonDocument>? firstResponse;
    readonly string taskId = Guid.NewGuid().ToString();
    DictationTrace? trace;
    RecognitionTiming? timing;
    public void AttachTrace(DictationTrace value) { trace = value; timing = value.AddTask(taskId); }
    readonly Dictionary<string, int> hotwords = vocabulary is null ? [] : new(vocabulary);
    readonly string[] previousTranscripts = context is null ? [] : context.TakeLast(5)
        .Select(text => string.Concat(text.EnumerateRunes().Take(400).Select(rune => rune.ToString()))).ToArray();
    public event Action<Transcript>? Updated;
    internal static Transcript Combine(IReadOnlyList<Transcript> sentences, bool final) => new(
        string.Concat(sentences.Select(s => s.Text)), final,
        string.Concat(sentences.TakeWhile(s => s.IsFinal).Select(s => s.Text)));
    async Task SendAsync(string action, object payload, CancellationToken token)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { header = new { action, task_id = taskId, streaming = "duplex" }, payload });
        await socket!.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, token);
    }
    Task<JsonDocument> ReceiveAsync(CancellationToken token) => ReadAsync(socket!, token);
    internal static async Task<JsonDocument> ReadAsync(WebSocket socket, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(chunk.AsMemory(), token);
            if (result.MessageType == WebSocketMessageType.Close) throw new IOException(L10n.Get("Recognition.ConnectionClosed"));
            buffer.Write(chunk, 0, result.Count);
        } while (!result.EndOfMessage);
        return JsonDocument.Parse(buffer.ToArray());
    }
    internal static string Event(JsonDocument message, DictationTrace? trace = null)
    {
        var header = message.RootElement.GetProperty("header");
        string kind = header.GetProperty("event").GetString()!;
        if (kind == "task-failed")
        {
            string? code = header.GetProperty("error_code").GetString();
            trace?.Cloud(DiagnosticArea.Recognition, null, DiagnosticSafety.Provider(code),
                header.TryGetProperty("task_id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null, DiagnosticError.Http);
            string detail = $"{code}：{header.GetProperty("error_message").GetString()}";
            // Exact structured codes documented by the provider, never words in error_message.
            if (code is "InvalidApiKey" or "invalid_api_key" or "AccessDenied" or "access_denied" or "AccessDenied.Unpurchased")
                throw new RecognitionAuthorizationException(detail) { Provider = DiagnosticSafety.Provider(code), RequestId = DiagnosticSafety.RequestId(header.TryGetProperty("task_id", out var task) && task.ValueKind == JsonValueKind.String ? task.GetString() : null) };
            throw new RecognitionServiceException(detail) { Provider = DiagnosticSafety.Provider(code) };
        }
        return kind;
    }
    async Task<WebSocket> OpenTransportAsync(CancellationToken token)
    {
        if (openTransport is not null) return await openTransport(token);
        var transport = new ClientWebSocket();
        try { await OpenSocketAsync(transport, key, token, trace); return transport; }
        catch { transport.Dispose(); throw; }
    }
    public async Task ConnectAsync(CancellationToken token)
    {
        bool prepared = firstResponse is not null;
        socket ??= await OpenTransportAsync(token);
        async Task<JsonDocument> StartTask(CancellationToken startToken)
        {
            if (timing is not null) { timing.RequestedMs ??= trace!.ElapsedMs; timing.RequestId = taskId; }
            await SendAsync("run-task", CreateStartPayload(), startToken);
            var started = await (firstResponse ?? ReceiveAsync(startToken)).WaitAsync(startToken);
            firstResponse = null;
            return started;
        }
        JsonDocument started;
        try
        {
            if (prepared)
            {
                // Confirm the real task on the idle transport; no extra billable probe.
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), clock);
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
                started = await StartTask(startup.Token);
            }
            else started = await StartTask(token);
        }
        catch (Exception error) when (prepared && !token.IsCancellationRequested
            && error is WebSocketException or IOException or OperationCanceledException)
        {
            // A black-holed idle socket or keepalive abort has sent no audio yet.
            // Retry once on a fresh transport, within the caller's original deadline.
            DropTransport();
            Reconnecting?.Invoke(true);
            socket = await OpenTransportAsync(token);
            started = await StartTask(token);
        }
        using var response = started;
        if (Event(response, trace) != "task-started") throw new IOException(L10n.Get("Recognition.TaskNotStarted"));
        if (timing is not null) timing.ReadyMs = trace!.ElapsedMs;
        Reconnecting?.Invoke(false);
    }
    internal void UsePreparedSocket(WebSocket prepared, Task<JsonDocument> response)
    {
        socket?.Dispose(); socket = prepared; firstResponse = response;
    }
    void DropTransport()
    {
        socket?.Abort(); socket?.Dispose(); socket = null;
        if (firstResponse is { } response) _ = DiscardResponseAsync(response);
        firstResponse = null;
    }
    static async Task DiscardResponseAsync(Task<JsonDocument> response)
    {
        // The standby transferred this pending read. Observe failure or dispose a late
        // response after abort, without holding up the replacement connection.
        try { using var message = await response; }
        catch (Exception error) when (error is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException or JsonException) { }
    }
    internal static Task OpenSocketAsync(ClientWebSocket socket, string key, CancellationToken token) => OpenSocketAsync(socket, key, token, null);
    static async Task OpenSocketAsync(ClientWebSocket socket, string key, CancellationToken token, DictationTrace? trace)
    {
        socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        socket.Options.CollectHttpResponseDetails = true;
        try { await socket.ConnectAsync(new Uri("wss://dashscope.aliyuncs.com/api-ws/v1/inference"), token); }
        catch (WebSocketException error)
        {
            trace?.Cloud(DiagnosticArea.Recognition, (int)socket.HttpStatusCode is >= 100 and <= 599 ? (int)socket.HttpStatusCode : null, error: DiagnosticError.Transport);
            if (RecognitionAuthorizationException.IsDenied(socket.HttpStatusCode)) throw new RecognitionAuthorizationException(error.Message, error) { HttpStatus = (int)socket.HttpStatusCode };
            throw new RecognitionServiceException(error.Message, error) { HttpStatus = (int)socket.HttpStatusCode is >= 100 and <= 599 ? (int)socket.HttpStatusCode : null };
        }
    }
    internal object CreateStartPayload()
    {
        var parameters = new Dictionary<string, object>
        {
            ["format"] = "pcm", ["sample_rate"] = 16000,
            ["intermediate_result_enabled"] = true, ["disfluency_removal_enabled"] = polish
        };
        if (hotwords.Count > 0) parameters["vocabulary"] = hotwords;
        var input = new Dictionary<string, object>();
        if (previousTranscripts.Length > 0)
            input["context"] = previousTranscripts.Select(text => new
            {
                role = "user", content = new[] { new { type = "input_text", text } }
            }).ToArray();
        return new { task_group = "audio", task = "asr", function = "recognition", model = Model, parameters, input };
    }
    public async Task<string> RunAsync(ChannelReader<byte[]> audio, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task Upload()
        {
            await foreach (var frame in audio.ReadAllAsync(linked.Token))
            {
                long started = Stopwatch.GetTimestamp();
                await socket!.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, linked.Token);
                if (timing is not null)
                {
                    timing.Frames++; timing.Bytes += frame.Length;
                    timing.SendWaitMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
            }
            await SendAsync("finish-task", new { input = new { } }, linked.Token);
            if (timing is not null) timing.UploadFinishedMs = trace!.ElapsedMs;
        }
        async Task<string> Receive()
        {
            var sentences = new SortedDictionary<int, Transcript>();
            while (true)
            {
                using var response = await ReceiveAsync(linked.Token);
                string kind = Event(response, trace);
                if (kind == "task-finished")
                {
                    if (timing is not null) timing.ResultMs = trace!.ElapsedMs;
                    return string.Concat(sentences.Values.Where(s => s.IsFinal).Select(s => s.Text));
                }
                if (kind != "result-generated") continue;
                var output = response.RootElement.GetProperty("payload").GetProperty("output");
                if (!output.TryGetProperty("sentence", out var sentence)) continue;
                if (sentence.TryGetProperty("heartbeat", out var heartbeat) && heartbeat.ValueKind == JsonValueKind.True) continue;
                if (!sentence.TryGetProperty("text", out var text)) continue;
                int index = sentence.TryGetProperty("sentence_id", out var id) ? id.GetInt32() : sentence.GetProperty("begin_time").GetInt32();
                bool final = sentence.TryGetProperty("sentence_end", out var end) && end.ValueKind == JsonValueKind.True;
                sentences[index] = new Transcript(text.GetString() ?? "", final);
                Updated?.Invoke(Combine(sentences.Values.ToArray(), final));
            }
        }
        Task upload = Upload(); Task<string> receive = Receive();
        try
        {
            var first = await Task.WhenAny(upload, receive);
            await first;
            if (first == receive && !upload.IsCompleted) throw new IOException(L10n.Get("Recognition.TaskEndedEarly"));
            await upload;
            return await receive;
        }
        finally
        {
            linked.Cancel();
            try { await Task.WhenAll(upload, receive); } catch { }
        }
    }
    public ValueTask DisposeAsync() { DropTransport(); return ValueTask.CompletedTask; }
}
