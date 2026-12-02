using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Verbic;

public enum CorrectionOutcome { Success, Timeout, HttpFailure, TransportFailure, InvalidResponse, Cancelled }

internal sealed record CorrectionResult(string Text, CorrectionOutcome Outcome, int? InputTokens = null, int? OutputTokens = null)
{
    internal DiagnosticEvent? Diagnostic { get; init; }
}

// One stopped transcript, one request. Provider failures return the original; caller cancellation
// is never converted to delivery. Neither response bodies nor exception messages leave this boundary.
internal sealed class TranscriptCorrection(string key, HttpClient? client = null)
{
    internal const string Model = "qwen3.7-flash";
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    static readonly HttpClient shared = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    static readonly string prompt = ReadPrompt();
    // The model reads this JSON as text, so keep Chinese words readable rather than sending literal \u escapes.
    static readonly JsonSerializerOptions textJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static string ReadPrompt()
    {
        using var stream = typeof(TranscriptCorrection).Assembly.GetManifestResourceStream("Verbic.TranscriptCorrection.txt")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public async Task<CorrectionResult> CorrectAsync(string text, IReadOnlyList<string> vocabulary, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(Deadline);
        DiagnosticEvent? diagnostic = null;
        CorrectionResult Result(CorrectionOutcome outcome, string? corrected = null, int? input = null, int? output = null)
        {
            if (outcome == CorrectionOutcome.InvalidResponse)
                diagnostic = (diagnostic ?? new(DiagnosticArea.Correction, DiagnosticCode.Failed)) with { Code = DiagnosticCode.Failed, Error = DiagnosticError.InvalidData };
            return new(corrected ?? text, outcome, input, output) { Diagnostic = diagnostic };
        }
        try
        {
            var candidates = CorrectionVocabulary.Select(text, vocabulary, budget.Token);
            var payload = new Dictionary<string, string> { ["transcript"] = text };
            if (candidates.Length > 0) payload["dictionary"] = string.Join("\n", candidates);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Content = JsonContent.Create(new
            {
                model = Model, enable_thinking = false, temperature = 0, stream = false,
                messages = new[]
                {
                    new { role = "system", content = prompt },
                    new { role = "user", content = JsonSerializer.Serialize(payload, textJson) },
                },
            });
            using var response = await (client ?? shared).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode)
            {
                diagnostic = new(DiagnosticArea.Correction, DiagnosticCode.Failed) { HttpStatus = (int)response.StatusCode, RequestId = CloudDiagnostics.RequestId(response), Error = DiagnosticError.Http };
                return Result(CorrectionOutcome.HttpFailure);
            }
            diagnostic = new(DiagnosticArea.Correction, DiagnosticCode.Completed) { HttpStatus = (int)response.StatusCode, RequestId = CloudDiagnostics.RequestId(response) };
            using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            using var body = await JsonDocument.ParseAsync(stream, cancellationToken: budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            var root = body.RootElement;
            diagnostic = diagnostic with { RequestId = DiagnosticSafety.RequestId(root) ?? diagnostic.RequestId };
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var providerError))
                diagnostic = diagnostic with { Provider = DiagnosticSafety.Provider(providerError) };
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _)
                || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() != 1)
                return Result(CorrectionOutcome.InvalidResponse);
            var choice = choices[0];
            if (choice.ValueKind != JsonValueKind.Object
                || !choice.TryGetProperty("finish_reason", out var reason) || reason.ValueKind != JsonValueKind.String || reason.GetString() != "stop"
                || !choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(content.GetString())) return Result(CorrectionOutcome.InvalidResponse);
            int? input = null, output = null;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                input = Count(usage, "prompt_tokens"); output = Count(usage, "completion_tokens");
            }
            return Result(CorrectionOutcome.Success, content.GetString(), input, output);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { diagnostic = new(DiagnosticArea.Correction, DiagnosticCode.Failed) { Error = DiagnosticError.Timeout }; return Result(CorrectionOutcome.Timeout); }
        catch (HttpRequestException error) { diagnostic = DiagnosticEvent.FailureEvent(DiagnosticArea.Correction, error); return Result(CorrectionOutcome.TransportFailure); }
        catch (IOException error) { diagnostic = DiagnosticEvent.FailureEvent(DiagnosticArea.Correction, error); return Result(CorrectionOutcome.TransportFailure); }
        catch (JsonException) { return Result(CorrectionOutcome.InvalidResponse); }
    }

    static int? Count(JsonElement usage, string name) => usage.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count) ? count : null;
}
