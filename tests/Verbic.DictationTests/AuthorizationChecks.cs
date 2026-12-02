using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Verbic;

internal static partial class Program
{
    static async Task AuthorizationChecks()
    {
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError })
        {
            int calls = 0;
            using var client = new HttpClient(new HttpFixture((_, _) =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("Invalid API Key") });
            }));
            try
            {
                await new BatchRecognition("fixture-key", new Dictionary<string, int>(), [], client).TranscribeAsync(new byte[32000], new(false, false), default);
                Check(false, "failed batch request must propagate");
            }
            catch (IOException error)
            {
                Check((error is RecognitionAuthorizationException) == (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    && calls == 1 && error.Message == L10n.Format("Recognition.HttpError", (int)status),
                    $"HTTP {status}: structured authorization classification preserves the existing message and performs no retry");
            }
        }
        foreach (var (code, denied) in new[] { ("InvalidApiKey", true), ("invalid_api_key", true), ("AccessDenied", true), ("access_denied", true),
            ("AccessDenied.Unpurchased", true), ("InvalidParameter", false), ("Throttling", false) })
        {
            // The same English text on every response must not determine the classification.
            using var response = JsonDocument.Parse(JsonSerializer.Serialize(new { header = new { @event = "task-failed", error_code = code, error_message = "Invalid API Key" } }));
            try { DashScopeSession.Event(response); Check(false, "failed streaming task must propagate"); }
            catch (IOException error)
            {
                Check((error is RecognitionAuthorizationException) == denied && error.Message == code + "：Invalid API Key",
                    $"streaming {code}: uses the structured code and retains diagnostic text");
            }
        }
    }
}
