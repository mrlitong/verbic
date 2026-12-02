using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Verbic;

internal static class CloudDiagnostics
{
    internal static string? RequestId(HttpResponseMessage response) => response.Headers.TryGetValues("x-request-id", out var ids)
        ? DiagnosticSafety.RequestId(ids.FirstOrDefault()) : null;
    internal static async Task<(ProviderCode Code, string? RequestId, bool NoWords)> ErrorAsync(HttpResponseMessage response, CancellationToken token)
    {
        string? id = RequestId(response);
        using var stream = await response.Content.ReadAsStreamAsync(token);
        // Error bodies may contain user data. Inspect a bounded buffer only, never store it.
        byte[] buffer = new byte[16385]; int count = 0;
        while (count < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(count), token);
            if (read == 0) break;
            count += read;
        }
        if (count > 16384) return (ProviderCode.Unknown, id, false);
        try
        {
            using var body = JsonDocument.Parse(buffer.AsMemory(0, count));
            var root = body.RootElement;
            bool noWords = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String && code.GetString() == "CLIENT_ERROR"
                && root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String && message.GetString() == "ASR_RESPONSE_HAVE_NO_WORDS";
            return (noWords ? ProviderCode.NoWords : DiagnosticSafety.Provider(root), DiagnosticSafety.RequestId(root) ?? id, noWords);
        }
        catch (JsonException) { return (ProviderCode.Unknown, id, false); }
    }
}
