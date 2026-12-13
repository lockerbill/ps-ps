using System.Net.Http.Json;
using System.Text.Json;

namespace Psps.Server.Tests.Support;

/// <summary>The FS §15 error envelope, parsed out of a response body for assertions.</summary>
internal sealed record Envelope(string Code, string Message, string RequestId, JsonElement? Details)
{
    public static async Task<Envelope> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(response);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
        var error = json.GetProperty("error");

        var details = error.TryGetProperty("details", out var detailsElement) && detailsElement.ValueKind != JsonValueKind.Null
            ? detailsElement
            : (JsonElement?)null;

        return new Envelope(
            error.GetProperty("code").GetString()!,
            error.GetProperty("message").GetString()!,
            error.GetProperty("requestId").GetString()!,
            details);
    }
}
