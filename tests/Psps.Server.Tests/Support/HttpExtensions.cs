using System.Net.Http.Json;
using System.Text.Json;
using Psps.Server.Api.Json;

namespace Psps.Server.Tests.Support;

internal static class HttpExtensions
{
    /// <summary><c>path</c> is a virtual path (e.g. <c>/vol/file.txt</c>), URL-encoded into the
    /// <c>?path=</c> query parameter per FS §13. <paramref name="configureRequest"/> runs after the body is
    /// attached, so it can set headers such as <c>X-Psps-Sha256</c>, <c>If-None-Match</c>, or replace
    /// <c>Content</c> entirely (e.g. to force a chunked, Content-Length-less request). This method MUST be
    /// <c>async</c> (not a synchronous pass-through returning <c>client.SendAsync(...)</c>) — <c>using var
    /// request</c> otherwise disposes the request, and its <see cref="ByteArrayContent"/> with it, the instant
    /// <c>SendAsync</c> is merely *called* rather than once it *completes*, which races
    /// <c>TestServer</c>'s in-flight copy of the request body and throws <see cref="ObjectDisposedException"/>.</summary>
    public static async Task<HttpResponseMessage> PutContentAsync(
        this HttpClient client,
        string path,
        byte[] content,
        Action<HttpRequestMessage>? configureRequest = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(content);

        using var request = new HttpRequestMessage(HttpMethod.Put, ContentUri(path))
        {
            Content = new ByteArrayContent(content),
        };
        configureRequest?.Invoke(request);

        return await client.SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>GETs <c>/v1/files/content</c> for <paramref name="path"/> and asserts 200 before returning the
    /// body bytes.</summary>
    public static async Task<byte[]> GetBytesAsync(this HttpClient client, string path, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        using var response = await client.GetAsync(ContentUri(path), ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Parses a response body as JSON (camelCase, per <see cref="PspsJsonOptions.Web"/>) without
    /// asserting the status code — callers check that themselves first.</summary>
    public static async Task<JsonElement> JsonAsync(this HttpResponseMessage response, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(response);
        return await response.Content.ReadFromJsonAsync<JsonElement>(PspsJsonOptions.Web, ct).ConfigureAwait(false);
    }

    /// <summary>One lookup for a header wherever <see cref="HttpResponseMessage"/> filed it — content
    /// headers (<c>Content-Range</c>, <c>Content-Disposition</c>) and response headers alike.</summary>
    public static string? Header(this HttpResponseMessage response, string name)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.Headers.TryGetValues(name, out var values))
        {
            return string.Join(", ", values);
        }

        return response.Content.Headers.TryGetValues(name, out var contentValues)
            ? string.Join(", ", contentValues)
            : null;
    }

    public static string ContentUri(string path) => $"/v1/files/content?path={Uri.EscapeDataString(path)}";

    public static string StatUri(string path) => $"/v1/files/stat?path={Uri.EscapeDataString(path)}";

    public static string ListUri(string path, bool? recursive = null, string? cursor = null, int? limit = null)
    {
        var uri = $"/v1/files?path={Uri.EscapeDataString(path)}";
        if (recursive is not null)
        {
            uri += $"&recursive={(recursive.Value ? "true" : "false")}";
        }

        if (cursor is not null)
        {
            uri += $"&cursor={Uri.EscapeDataString(cursor)}";
        }

        if (limit is not null)
        {
            uri += $"&limit={limit.Value}";
        }

        return uri;
    }

    public static string DeleteUri(string path, bool? recursive = null, bool? permanent = null)
    {
        var uri = $"/v1/files?path={Uri.EscapeDataString(path)}";
        if (recursive is not null)
        {
            uri += $"&recursive={(recursive.Value ? "true" : "false")}";
        }

        if (permanent is not null)
        {
            uri += $"&permanent={(permanent.Value ? "true" : "false")}";
        }

        return uri;
    }
}
