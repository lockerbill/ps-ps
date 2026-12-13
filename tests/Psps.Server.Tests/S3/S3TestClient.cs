using System.Diagnostics;
using System.Globalization;
using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Psps.Server.Api.S3.Auth;

namespace Psps.Server.Tests.S3;

/// <summary>An <see cref="AmazonS3Client"/> pointed at a <see cref="PspsFactory"/>'s server, so the S3
/// surface is exercised by the same SDK a user would reach for rather than by hand-built requests.
///
/// <para>On a <c>TestServer</c> factory there is no socket to connect to, so the SDK is routed through
/// <see cref="PspsFactory.CreateHandler"/> via an <see cref="HttpClientFactory"/> of our own — the one seam
/// the SDK offers for supplying the <see cref="HttpMessageHandler"/> it sends on. In practice the S3 test
/// classes use a <em>Kestrel</em> factory (<c>UseKestrel = true</c>): the SDK builds its request URI with
/// <c>UriCreationOptions.DangerousDisablePathAndQueryCanonicalization</c> so that it controls the encoding
/// of a key itself, and <c>TestServer</c>'s client handler cannot read the path off such a URI
/// (<c>PathString.FromUriComponent</c> throws). A real listener is also the only way to exercise the raw
/// request target the signature is computed over (DS §9.3), so it is the right harness regardless.</para></summary>
public static class S3TestClient
{
    /// <summary>SHA-256 of the empty payload, the <c>x-amz-content-sha256</c> of every bodyless request.</summary>
    public const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    /// <summary>Builds a client signing with <paramref name="accessKeyId"/>/<paramref name="secret"/>.
    /// <paramref name="trailers"/> false (default) pins <c>WHEN_REQUIRED</c> checksums, which is what the
    /// bucket and object tasks assert against; true leaves the SDK defaults in place, so it sends
    /// <c>STREAMING-UNSIGNED-PAYLOAD-TRAILER</c> with a CRC-32 trailer and the aws-chunked decoder is
    /// exercised end to end.</summary>
    public static AmazonS3Client Create(PspsFactory factory, string accessKeyId, string secret, bool trailers = false)
    {
        ArgumentNullException.ThrowIfNull(factory);

        var config = new AmazonS3Config
        {
            ServiceURL = factory.BaseAddress,
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            UseHttp = true,
            MaxErrorRetry = 0,
        };

        if (!trailers)
        {
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }

        config.HttpClientFactory = new FactoryHttpClientFactory(factory);

        return new AmazonS3Client(new BasicAWSCredentials(accessKeyId, secret), config);
    }

    /// <summary>How many times <see cref="RetryOnSlowDownAsync{T}"/> sends one request at most.</summary>
    public const int SlowDownTries = 5;

    /// <summary>Sends <paramref name="request"/> again when, and only when, it answered <c>503 SlowDown</c>
    /// — S3's "retry this" (ADR-0035: an index write that waited out the busy timeout) — up to
    /// <see cref="SlowDownTries"/> times with a short backoff. Every other answer, a <c>500</c> above all,
    /// reaches the caller on the first try, which is why the clients here keep <c>MaxErrorRetry = 0</c>
    /// rather than letting the SDK retry every 5xx. <paramref name="accept"/>, when given, sees each
    /// SlowDown and how long that attempt took, and can refuse to retry it (the SlowDown then propagates).</summary>
    public static async Task<T> RetryOnSlowDownAsync<T>(
        Func<Task<T>> request,
        CancellationToken ct,
        Func<AmazonS3Exception, TimeSpan, bool>? accept = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        for (var attempt = 1; ; attempt++)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                return await request().ConfigureAwait(false);
            }
            catch (AmazonS3Exception ex) when (
                ex.StatusCode == HttpStatusCode.ServiceUnavailable &&
                string.Equals(ex.ErrorCode, "SlowDown", StringComparison.Ordinal) &&
                attempt < SlowDownTries &&
                (accept?.Invoke(ex, Stopwatch.GetElapsedTime(started)) ?? true))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>A hand-signed request, for the cases the SDK cannot express: a raw <c>HEAD /{bucket}</c>, a
    /// deliberately wrong signature, an unknown access key id. <paramref name="target"/> is the raw request
    /// target (<c>/photos?location</c>), signed exactly as written — the canonical URI is the path verbatim
    /// (DS §9.3).</summary>
    public static HttpRequestMessage Signed(
        PspsFactory factory,
        HttpMethod method,
        string target,
        string accessKeyId,
        string secret,
        DateTimeOffset? now = null,
        string payloadHash = EmptySha256,
        string? forcedSignature = null,
        string? hostOverride = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(target);

        // A virtual-hosted request reaches the listener over its IP but signs (and sends) the bucket's own
        // name in Host, so the two can differ.
        var host = hostOverride ?? Host(factory);

        var timestamp = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var amzDate = timestamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var credential = new SigV4Credential(accessKeyId, amzDate[..8], "us-east-1", "s3");

        var (path, query) = SplitTarget(target);
        var canonicalRequest = SigV4Signer.CanonicalRequest(
            method.Method,
            path,
            SigV4Canonical.CanonicalQuery(query),
            $"host:{host}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{amzDate}\n",
            "host;x-amz-content-sha256;x-amz-date",
            payloadHash);

        var stringToSign = SigV4Signer.StringToSign(amzDate, SigV4Signer.Scope(credential), canonicalRequest);
        var signature = forcedSignature ?? SigV4Signer.Sign(secret, credential, stringToSign);

        var request = new HttpRequestMessage(method, target);
        if (hostOverride is not null)
        {
            request.Headers.Host = hostOverride;
        }

        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        request.Headers.TryAddWithoutValidation(
            "Authorization",
            $"{SigV4Signer.Algorithm} Credential={accessKeyId}/{SigV4Signer.Scope(credential)}, " +
            "SignedHeaders=host;x-amz-content-sha256;x-amz-date, " +
            $"Signature={signature}");
        return request;
    }

    /// <summary>A presigned URL for <paramref name="target"/>, valid for <paramref name="expires"/> seconds
    /// from <paramref name="now"/> (which may be in the past, to produce an expired one).</summary>
    public static string Presigned(
        PspsFactory factory,
        HttpMethod method,
        string target,
        string accessKeyId,
        string secret,
        int expires = 60,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(target);

        var host = Host(factory);

        var timestamp = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var amzDate = timestamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var credential = new SigV4Credential(accessKeyId, amzDate[..8], "us-east-1", "s3");

        var (path, query) = SplitTarget(target);
        var signed = new List<KeyValuePair<string, string?>>(query)
        {
            new("X-Amz-Algorithm", SigV4Signer.Algorithm),
            new("X-Amz-Credential", $"{accessKeyId}/{SigV4Signer.Scope(credential)}"),
            new("X-Amz-Date", amzDate),
            new("X-Amz-Expires", expires.ToString(CultureInfo.InvariantCulture)),
            new("X-Amz-SignedHeaders", "host"),
        };

        var canonicalRequest = SigV4Signer.CanonicalRequest(
            method.Method,
            path,
            SigV4Canonical.CanonicalQuery(signed),
            $"host:{host}\n",
            "host",
            SigV4Parser.UnsignedPayload);

        var stringToSign = SigV4Signer.StringToSign(amzDate, SigV4Signer.Scope(credential), canonicalRequest);
        var signature = SigV4Signer.Sign(secret, credential, stringToSign);

        var rendered = string.Join(
            '&',
            signed.Select(p =>
                $"{SigV4Canonical.EncodeQueryValue(p.Key)}={SigV4Canonical.EncodeQueryValue(p.Value ?? "")}"));

        return $"{path}?{rendered}&X-Amz-Signature={signature}";
    }

    /// <summary>The <c>Host</c> header the client will send, port included — which is what SigV4 signs, and
    /// on a Kestrel factory is an ephemeral port rather than a fixed name.</summary>
    private static string Host(PspsFactory factory) => new Uri(factory.BaseAddress).Authority;

    /// <summary>Splits a raw request target into its path and its decoded query pairs — the shape
    /// <see cref="SigV4Canonical.CanonicalQuery"/> expects, since it encodes once itself.</summary>
    private static (string Path, List<KeyValuePair<string, string?>> Query) SplitTarget(string target)
    {
        var mark = target.IndexOf('?', StringComparison.Ordinal);
        if (mark < 0)
        {
            return (target, []);
        }

        var pairs = new List<KeyValuePair<string, string?>>();
        foreach (var element in target[(mark + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = element.IndexOf('=', StringComparison.Ordinal);
            pairs.Add(equals < 0
                ? new KeyValuePair<string, string?>(Uri.UnescapeDataString(element), "")
                : new KeyValuePair<string, string?>(
                    Uri.UnescapeDataString(element[..equals]),
                    Uri.UnescapeDataString(element[(equals + 1)..])));
        }

        return (target[..mark], pairs);
    }

    /// <summary>Hands the SDK an <see cref="HttpClient"/> over the factory's handler. Both factory kinds
    /// mint a FRESH handler per call (a <c>HttpClientHandler</c> for Kestrel, a <c>TestServer</c>
    /// <c>ClientHandler</c> otherwise) and hand ownership to the caller, so the client disposes it: a
    /// Kestrel handler otherwise leaks its connection pool for the rest of the test run.</summary>
    private sealed class FactoryHttpClientFactory(PspsFactory factory) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) =>
            new(factory.CreateHandler(), disposeHandler: true);
    }
}
