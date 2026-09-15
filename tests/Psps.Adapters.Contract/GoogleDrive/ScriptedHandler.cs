using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Google.Apis.Http;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>What the Drive adapter's tests talk to instead of Google: a handler holding an ordered script of
/// (match, respond) rules. Every request is recorded — method, URI, headers, <c>Content-Range</c>, body
/// length and body hash — so a test can assert on the exact wire traffic, which is the only way to pin
/// things like "the folder cache issued three <c>files.list</c> calls the first time and none the second" or
/// "the media part of the multipart POST is byte-for-byte the caller's content".
///
/// <para>An unmatched request throws, naming the request line: a silent default response would let a test
/// pass while the adapter talked to an endpoint nobody meant it to.</para></summary>
internal sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly List<Rule> _rules = [];
    private readonly List<RecordedRequest> _requests = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Adds a rule used at most <paramref name="times"/> times, in script order: the first rule
    /// that both matches and has uses left answers the request.</summary>
    public ScriptedHandler On(Func<HttpRequestMessage, bool> match, Func<HttpRequestMessage, HttpResponseMessage> respond, int times = 1)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(respond);

        lock (_gate)
        {
            _rules.Add(new Rule(match, request => Task.FromResult(respond(request)), times));
        }

        return this;
    }

    /// <summary>Adds a rule with no use limit — the token endpoint, and any call a test does not want to
    /// count.</summary>
    public ScriptedHandler Always(Func<HttpRequestMessage, bool> match, Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        On(match, respond, int.MaxValue);

    /// <summary>Adds a rule that fails instead of answering: a transport failure (connection refused, a
    /// request timeout) has no response to script.</summary>
    public ScriptedHandler Throw(Func<HttpRequestMessage, bool> match, Func<Exception> fault, int times = 1)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(fault);

        lock (_gate)
        {
            _rules.Add(new Rule(match, _ => Task.FromException<HttpResponseMessage>(fault()), times));
        }

        return this;
    }

    public IReadOnlyList<RecordedRequest> RequestsMatching(Func<RecordedRequest, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return [.. Requests.Where(predicate)];
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The body is read here because that is what the network would do: an adapter that hands over a
        // forward-only content stream must see it drained, and a stream that faults must fault here.
        byte[] body = [];
        if (request.Content is not null)
        {
            using var buffer = new MemoryStream();
            await request.Content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            body = buffer.ToArray();
        }

        var recorded = new RecordedRequest(
            request.Method,
            request.RequestUri ?? new Uri("about:blank"),
            Snapshot(request.Headers),
            request.Content?.Headers.ContentType?.ToString(),
            Raw(request.Content?.Headers, "Content-Range"),
            body);

        Rule? rule = null;
        lock (_gate)
        {
            _requests.Add(recorded);

            foreach (var candidate in _rules)
            {
                if (candidate.Remaining > 0 && candidate.Match(request))
                {
                    candidate.Remaining--;
                    rule = candidate;
                    break;
                }
            }
        }

        if (rule is null)
        {
            throw new InvalidOperationException($"No scripted response for {recorded.Method} {recorded.Uri}");
        }

        return await rule.Respond(request).ConfigureAwait(false);
    }

    private static IReadOnlyDictionary<string, string> Snapshot(HttpRequestHeaders headers) =>
        headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);

    /// <summary>A content header exactly as it goes on the wire. Read raw rather than through the typed
    /// accessor because the resumable protocol sends <c>Content-Range: bytes */*</c>, which
    /// <see cref="System.Net.Http.Headers.ContentRangeHeaderValue"/> cannot even represent — the typed
    /// accessor answers null for it, and an assertion would silently pass against nothing.</summary>
    private static string? Raw(HttpHeaders? headers, string name) =>
        headers is not null && headers.TryGetValues(name, out var values) ? string.Join(", ", values) : null;

    private sealed class Rule(Func<HttpRequestMessage, bool> match, Func<HttpRequestMessage, Task<HttpResponseMessage>> respond, int times)
    {
        public Func<HttpRequestMessage, bool> Match { get; } = match;

        public Func<HttpRequestMessage, Task<HttpResponseMessage>> Respond { get; } = respond;

        public int Remaining { get; set; } = times;
    }
}

/// <summary>One request as it reached the wire.</summary>
internal sealed record RecordedRequest(
    HttpMethod Method,
    Uri Uri,
    IReadOnlyDictionary<string, string> Headers,
    string? ContentType,
    string? ContentRange,
    byte[] Body)
{
    public string Path => Uri.AbsolutePath;

    public string Query => Uri.Query;

    public long BodyLength => Body.Length;

    public string BodyMd5 => Convert.ToHexStringLower(MD5.HashData(Body));

    public string BodyText => Encoding.UTF8.GetString(Body);

    /// <summary>The body as the SERVER reads it. The Google client library gzips the request bodies of its
    /// generated calls (<c>files.create</c>, <c>files.update</c>, <c>files.copy</c>), so a recorded body that
    /// starts with the gzip magic number is inflated before an assertion looks at it. The raw calls the
    /// adapter makes itself — the multipart POST, a resumable chunk — are not compressed and pass
    /// through.</summary>
    public byte[] DecodedBody
    {
        get
        {
            if (Body.Length < 2 || Body[0] != 0x1F || Body[1] != 0x8B)
            {
                return Body;
            }

            using var compressed = new MemoryStream(Body);
            using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
            using var plain = new MemoryStream();
            gzip.CopyTo(plain);
            return plain.ToArray();
        }
    }

    public string DecodedBodyText => Encoding.UTF8.GetString(DecodedBody);

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    /// <summary>The value of one query parameter, un-escaped.</summary>
    public string? QueryValue(string name) => Scripted.QueryValue(Uri, name);

    /// <summary>The parts of a <c>multipart/related</c> body, split on the boundary this request declared.
    /// Parsing the envelope is the only way to assert what actually went up: the media part must be
    /// byte-for-byte the caller's content, and the metadata part must be the JSON Drive was told.</summary>
    public IReadOnlyList<MultipartPart> Parts()
    {
        var boundary = Scripted.Boundary(ContentType)
            ?? throw new InvalidOperationException($"{Method} {Uri} is not a multipart request.");

        // The body opens with "--boundary"; a leading CRLF makes every delimiter look the same.
        var buffer = new byte[2 + Body.Length];
        buffer[0] = (byte)'\r';
        buffer[1] = (byte)'\n';
        Body.CopyTo(buffer, 2);

        var delimiter = Encoding.ASCII.GetBytes("\r\n--" + boundary);
        var blank = Encoding.ASCII.GetBytes("\r\n\r\n");

        var parts = new List<MultipartPart>();
        for (var at = IndexOf(buffer, delimiter, 0); at >= 0;)
        {
            var start = at + delimiter.Length;
            if (start + 2 <= buffer.Length && buffer[start] == (byte)'-' && buffer[start + 1] == (byte)'-')
            {
                break; // the closing delimiter.
            }

            start += 2; // the CRLF that ends the delimiter line.
            var next = IndexOf(buffer, delimiter, start);
            if (next < 0)
            {
                break;
            }

            var section = buffer[start..next];
            var split = IndexOf(section, blank, 0);
            parts.Add(split < 0
                ? new MultipartPart("", section)
                : new MultipartPart(Encoding.ASCII.GetString(section[..split]), section[(split + blank.Length)..]));

            at = next;
        }

        return parts;
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int from)
    {
        for (var i = from; i + needle.Length <= haystack.Length; i++)
        {
            var found = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    found = false;
                    break;
                }
            }

            if (found)
            {
                return i;
            }
        }

        return -1;
    }
}

/// <summary>One part of a <c>multipart/related</c> request body.</summary>
internal sealed record MultipartPart(string Headers, byte[] Body)
{
    public string BodyText => Encoding.UTF8.GetString(Body);

    public string BodyMd5 => Convert.ToHexStringLower(MD5.HashData(Body));
}

/// <summary>Hands the Google client library — both the <c>DriveService</c> and the OAuth flow behind it —
/// a client built on the test's <see cref="ScriptedHandler"/>, while keeping every initializer the library
/// installs (the credential's <c>Authorization</c> interceptor above all). The library's own retry loop is
/// switched off here as it is in production, so one logical call is one recorded request.</summary>
/// <para>The library's <see cref="HttpClientFactory"/> seals the client it builds — <c>CreateHttpClient</c>
/// is not virtual — so the interface is implemented directly and a private subclass supplies only the
/// handler, which IS an override point. That also makes the one thing this wrapper adds explicit: the
/// library's own retry loop is switched off (<c>NumTries = 1</c>) as it is in production, so one logical call
/// is one recorded request.</para>
internal sealed class ScriptedHttpClientFactory(ScriptedHandler handler) : Google.Apis.Http.IHttpClientFactory
{
    private readonly ScriptedFactory _factory = new(handler);

    public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args)
    {
        var client = _factory.CreateHttpClient(args);
        client.MessageHandler.NumTries = 1;
        return client;
    }

    private sealed class ScriptedFactory(ScriptedHandler handler) : HttpClientFactory
    {
        /// <summary>The scripted handler is shared by every client the library builds, so it is wrapped
        /// rather than handed over: disposing one <c>HttpClient</c> must not tear down the script the next
        /// one needs.</summary>
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => new SharedHandler(handler);
    }

    private sealed class SharedHandler(ScriptedHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing)
        {
            // Deliberately not disposing InnerHandler: the script outlives this client.
        }
    }
}

/// <summary>Canned responses, so a test says what Drive answered rather than how to build an
/// <see cref="HttpResponseMessage"/>.</summary>
internal static class Scripted
{
    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Bytes(byte[] payload, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(payload) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return response;
    }

    public static HttpResponseMessage Empty(HttpStatusCode status) => new(status) { Content = new StringContent("") };

    /// <summary>Drive's "resume incomplete" answer to a resumable chunk or a status probe: <c>308</c> with
    /// the committed range, or no <c>Range</c> header at all when it holds nothing yet. <c>Range</c> is a
    /// REQUEST header, so it only goes on a response unvalidated — which is exactly how Drive sends it.</summary>
    public static HttpResponseMessage Incomplete(long committedBytes)
    {
        var response = new HttpResponseMessage((HttpStatusCode)308) { Content = new StringContent("") };
        if (committedBytes > 0)
        {
            response.Headers.TryAddWithoutValidation("Range", $"bytes=0-{(committedBytes - 1).ToString(CultureInfo.InvariantCulture)}");
        }

        return response;
    }

    /// <summary>The answer to a resumable <c>initiate</c>: an empty 200 whose <c>Location</c> is the session
    /// URI every later chunk is PUT to.</summary>
    public static HttpResponseMessage Session(string sessionUri)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
        response.Headers.Location = new Uri(sessionUri);
        return response;
    }

    /// <summary>Drive's own error envelope.</summary>
    public static HttpResponseMessage Error(HttpStatusCode status, string? reason = null, string message = "the provider said no")
    {
        var errors = reason is null
            ? ""
            : $"\"errors\":[{{\"domain\":\"global\",\"reason\":\"{reason}\",\"message\":{Quote(message)}}}],";

        var body = $"{{\"error\":{{{errors}\"code\":{((int)status).ToString(CultureInfo.InvariantCulture)},\"message\":{Quote(message)}}}}}";
        return Json(body, status);
    }

    public static string Quote(string value) => System.Text.Json.JsonSerializer.Serialize(value);

    /// <summary>The boundary a <c>multipart/*</c> content type declares, or null when it declares none.</summary>
    public static string? Boundary(string? contentType)
    {
        const string Marker = "boundary=";

        if (contentType is null)
        {
            return null;
        }

        var at = contentType.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return null;
        }

        var value = contentType[(at + Marker.Length)..];
        var end = value.IndexOf(';', StringComparison.Ordinal);
        return (end < 0 ? value : value[..end]).Trim().Trim('"');
    }

    /// <summary>The value of one query parameter of a URI, un-escaped. Shared by the script's matchers —
    /// which see an <see cref="HttpRequestMessage"/> — and its assertions, which see a
    /// <see cref="RecordedRequest"/>, so both ask the question the same way.</summary>
    public static string? QueryValue(Uri uri, string name)
    {
        ArgumentNullException.ThrowIfNull(uri);

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = pair.IndexOf('=', StringComparison.Ordinal);
            var key = split < 0 ? pair : pair[..split];
            if (string.Equals(Uri.UnescapeDataString(key), name, StringComparison.Ordinal))
            {
                return split < 0 ? "" : Uri.UnescapeDataString(pair[(split + 1)..].Replace('+', ' '));
            }
        }

        return null;
    }
}
