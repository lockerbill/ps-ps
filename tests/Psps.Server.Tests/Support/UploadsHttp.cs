using System.Globalization;
using System.Net.Http.Json;
using Psps.Server.Api.Json;

namespace Psps.Server.Tests.Support;

/// <summary>Raw HTTP helpers for the resumable-upload endpoints (FS §6.2), so a test reads as begin / part /
/// complete rather than as URI construction.</summary>
internal static class UploadsHttp
{
    public static Task<HttpResponseMessage> BeginUploadAsync(this HttpClient client, object body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.PostAsJsonAsync("/v1/uploads", body, PspsJsonOptions.Web, ct);
    }

    /// <summary>One part with an explicit <c>Content-Length</c> (<see cref="ByteArrayContent"/> sets it).
    /// Must be <c>async</c> for the same reason as <see cref="HttpExtensions.PutContentAsync"/>: the request
    /// (and its content) must outlive the call, not the invocation.</summary>
    public static async Task<HttpResponseMessage> PutPartAsync(this HttpClient client, string uploadId, int partNumber, byte[] bytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(bytes);

        using var request = new HttpRequestMessage(HttpMethod.Put, PartUri(uploadId, partNumber))
        {
            Content = new ByteArrayContent(bytes),
        };

        return await client.SendAsync(request, ct).ConfigureAwait(false);
    }

    public static async Task<HttpResponseMessage> CompleteUploadAsync(this HttpClient client, string uploadId, string? sha256, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        return await client.PostAsJsonAsync($"{UploadUri(uploadId)}/complete", new { sha256 }, PspsJsonOptions.Web, ct).ConfigureAwait(false);
    }

    public static string UploadUri(string uploadId) => $"/v1/uploads/{Uri.EscapeDataString(uploadId)}";

    public static string PartUri(string uploadId, int partNumber) =>
        $"{UploadUri(uploadId)}/parts/{partNumber.ToString(CultureInfo.InvariantCulture)}";
}
