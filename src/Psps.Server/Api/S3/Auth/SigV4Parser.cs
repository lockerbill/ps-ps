using System.Globalization;

namespace Psps.Server.Api.S3.Auth;

/// <summary>The credential scope of a signed request: <c>&lt;access key id&gt;/&lt;yyyyMMdd&gt;/&lt;region&gt;/&lt;service&gt;/aws4_request</c>.</summary>
public sealed record SigV4Credential(string AccessKeyId, string Date, string Region, string Service);

/// <summary>What a request claims about its own signature, before anything is verified.</summary>
public sealed record SigV4Parsed(
    SigV4Credential Credential,
    IReadOnlyList<string> SignedHeaders,
    string Signature,
    bool IsPresigned,
    DateTimeOffset Timestamp,
    TimeSpan? Expires,
    string PayloadHash);

/// <summary>Reads the <c>Authorization</c> header form and the presigned query form of AWS Signature Version 4
/// (DS §9.3). Parsing only: no secret is touched and no signature is computed here.</summary>
public static class SigV4Parser
{
    public const string UnsignedPayload = "UNSIGNED-PAYLOAD";
    public const string StreamingSignedPayload = "STREAMING-AWS4-HMAC-SHA256-PAYLOAD";
    public const string StreamingSignedPayloadTrailer = "STREAMING-AWS4-HMAC-SHA256-PAYLOAD-TRAILER";
    public const string StreamingUnsignedPayloadTrailer = "STREAMING-UNSIGNED-PAYLOAD-TRAILER";
    public const string ContentSha256Header = "x-amz-content-sha256";

    /// <summary>The service every psps S3 signature must name.</summary>
    public const string RequiredService = "s3";

    /// <summary>Longest presigned lifetime S3 accepts, seven days.</summary>
    public static readonly TimeSpan MaxPresignExpiry = TimeSpan.FromSeconds(604800);

    private const string TimestampFormat = "yyyyMMdd'T'HHmmss'Z'";

    public static SigV4Result Parse(SigV4RequestView request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.HasQueryKey("X-Amz-Signature") || request.HasQueryKey("X-Amz-Algorithm"))
        {
            return ParsePresigned(request);
        }

        var authorization = request.Header("authorization");
        return string.IsNullOrWhiteSpace(authorization)
            ? Fail(SigV4Failure.MissingAuth, "Missing authentication credentials.")
            : ParseHeader(request, authorization);
    }

    private static SigV4Result ParseHeader(SigV4RequestView request, string authorization)
    {
        var space = authorization.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0)
        {
            return Fail(SigV4Failure.MalformedAuth, "Authorization header is malformed.");
        }

        if (!authorization.AsSpan(0, space).Equals(SigV4Signer.Algorithm, StringComparison.Ordinal))
        {
            return Fail(SigV4Failure.UnsupportedAlgorithm, "Unsupported signature algorithm.");
        }

        string? credentialValue = null;
        string? signedHeadersValue = null;
        string? signatureValue = null;

        foreach (var part in authorization[(space + 1)..].Split(','))
        {
            var element = part.Trim();
            if (element.Length == 0)
            {
                continue;
            }

            var equals = element.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                return Fail(SigV4Failure.MalformedAuth, "Authorization header is malformed.");
            }

            var name = element[..equals];
            var value = element[(equals + 1)..];

            if (name.Equals("Credential", StringComparison.OrdinalIgnoreCase))
            {
                credentialValue = value;
            }
            else if (name.Equals("SignedHeaders", StringComparison.OrdinalIgnoreCase))
            {
                signedHeadersValue = value;
            }
            else if (name.Equals("Signature", StringComparison.OrdinalIgnoreCase))
            {
                signatureValue = value;
            }
        }

        if (credentialValue is null || signedHeadersValue is null || signatureValue is null)
        {
            return Fail(SigV4Failure.MalformedAuth, "Authorization header is missing a required element.");
        }

        if (ParseCredential(credentialValue, out var credential, out var credentialFailure) is false)
        {
            return credentialFailure;
        }

        if (ParseSignedHeaders(signedHeadersValue, out var signedHeaders, out var headersFailure) is false)
        {
            return headersFailure;
        }

        if (!IsHexSignature(signatureValue))
        {
            return Fail(SigV4Failure.MalformedAuth, "Signature is not a 64 character hex string.");
        }

        if (!TryReadTimestamp(request, out var timestamp))
        {
            return Fail(SigV4Failure.MalformedAuth, "Missing or malformed date: x-amz-date.");
        }

        var payloadHash = request.Header(ContentSha256Header);
        if (string.IsNullOrEmpty(payloadHash))
        {
            return Fail(
                SigV4Failure.MalformedAuth,
                "Missing required header for this request: x-amz-content-sha256");
        }

        return new SigV4Result(
            SigV4Failure.None,
            new SigV4Parsed(
                credential, signedHeaders, signatureValue.ToLowerInvariant(), IsPresigned: false, timestamp,
                Expires: null, payloadHash),
            CanonicalRequest: null,
            StringToSign: null);
    }

    private static SigV4Result ParsePresigned(SigV4RequestView request)
    {
        var algorithm = request.QueryValue("X-Amz-Algorithm");
        if (algorithm is null)
        {
            return Fail(SigV4Failure.MalformedAuth, "Query-string authentication is missing X-Amz-Algorithm.");
        }

        if (!string.Equals(algorithm, SigV4Signer.Algorithm, StringComparison.Ordinal))
        {
            return Fail(SigV4Failure.UnsupportedAlgorithm, "Unsupported signature algorithm.");
        }

        var credentialValue = request.QueryValue("X-Amz-Credential");
        var dateValue = request.QueryValue("X-Amz-Date");
        var expiresValue = request.QueryValue("X-Amz-Expires");
        var signedHeadersValue = request.QueryValue("X-Amz-SignedHeaders");
        var signatureValue = request.QueryValue("X-Amz-Signature");

        if (credentialValue is null || dateValue is null || expiresValue is null ||
            signedHeadersValue is null || signatureValue is null)
        {
            return Fail(SigV4Failure.MalformedAuth, "Query-string authentication is missing a required parameter.");
        }

        if (ParseCredential(credentialValue, out var credential, out var credentialFailure) is false)
        {
            return credentialFailure;
        }

        if (ParseSignedHeaders(signedHeadersValue, out var signedHeaders, out var headersFailure) is false)
        {
            return headersFailure;
        }

        if (!IsHexSignature(signatureValue))
        {
            return Fail(SigV4Failure.MalformedAuth, "Signature is not a 64 character hex string.");
        }

        if (!TryParseTimestamp(dateValue, out var timestamp))
        {
            return Fail(SigV4Failure.MalformedAuth, "X-Amz-Date is not an ISO 8601 basic timestamp.");
        }

        if (!int.TryParse(expiresValue, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds < 1 || seconds > MaxPresignExpiry.TotalSeconds)
        {
            return Fail(
                SigV4Failure.MalformedAuth,
                "X-Amz-Expires must be a number of seconds between 1 and 604800.");
        }

        // A presigned request carries no body hash of its own unless the signer chose to sign the header.
        var payloadHash = signedHeaders.Contains(ContentSha256Header, StringComparer.Ordinal)
            ? request.Header(ContentSha256Header) ?? UnsignedPayload
            : UnsignedPayload;

        return new SigV4Result(
            SigV4Failure.None,
            new SigV4Parsed(
                credential, signedHeaders, signatureValue.ToLowerInvariant(), IsPresigned: true, timestamp,
                TimeSpan.FromSeconds(seconds), payloadHash),
            CanonicalRequest: null,
            StringToSign: null);
    }

    private static bool ParseCredential(string value, out SigV4Credential credential, out SigV4Result failure)
    {
        credential = null!;
        var parts = value.Split('/');

        if (parts.Length != 5 || !string.Equals(parts[4], SigV4Signer.Terminator, StringComparison.Ordinal))
        {
            failure = Fail(SigV4Failure.MalformedAuth, "Credential scope is malformed.");
            return false;
        }

        if (parts[0].Length == 0 || parts[2].Length == 0 ||
            parts[1].Length != 8 || !parts[1].All(char.IsAsciiDigit))
        {
            failure = Fail(SigV4Failure.MalformedAuth, "Credential scope is malformed.");
            return false;
        }

        if (!string.Equals(parts[3], RequiredService, StringComparison.Ordinal))
        {
            failure = Fail(SigV4Failure.InvalidService, "Credential should be scoped to correct service: \"s3\".");
            return false;
        }

        credential = new SigV4Credential(parts[0], parts[1], parts[2], parts[3]);
        failure = null!;
        return true;
    }

    private static bool ParseSignedHeaders(string value, out IReadOnlyList<string> signedHeaders, out SigV4Result failure)
    {
        var names = value
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static name => name.ToLowerInvariant())
            .ToArray();

        if (names.Length == 0 || !names.Contains("host", StringComparer.Ordinal))
        {
            signedHeaders = [];
            failure = Fail(SigV4Failure.MalformedAuth, "SignedHeaders must include the host header.");
            return false;
        }

        signedHeaders = names;
        failure = null!;
        return true;
    }

    private static bool TryReadTimestamp(SigV4RequestView request, out DateTimeOffset timestamp)
    {
        var amzDate = request.Header("x-amz-date");
        if (!string.IsNullOrEmpty(amzDate))
        {
            return TryParseTimestamp(amzDate, out timestamp);
        }

        var date = request.Header("date");
        if (!string.IsNullOrEmpty(date) &&
            DateTimeOffset.TryParse(
                date, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out timestamp))
        {
            return true;
        }

        timestamp = default;
        return false;
    }

    private static bool TryParseTimestamp(string value, out DateTimeOffset timestamp) =>
        DateTimeOffset.TryParseExact(
            value, TimestampFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out timestamp);

    private static bool IsHexSignature(string value) =>
        value.Length == 64 && value.All(char.IsAsciiHexDigit);

    private static SigV4Result Fail(SigV4Failure failure, string message) =>
        new(failure, null, null, null) { Message = message };
}
