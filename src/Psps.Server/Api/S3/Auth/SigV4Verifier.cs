using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Psps.Core.Services;
using Psps.Core.Time;

namespace Psps.Server.Api.S3.Auth;

/// <summary>Why a signed request was refused. <see cref="None"/> means the signature verified.</summary>
public enum SigV4Failure
{
    None,
    MissingAuth,
    MalformedAuth,
    UnsupportedAlgorithm,
    InvalidAccessKeyId,
    SignatureDoesNotMatch,
    RequestTimeTooSkewed,
    ExpiredPresign,
    InvalidService,
}

/// <summary>The outcome of verification. <see cref="CanonicalRequest"/> and <see cref="StringToSign"/> are
/// filled in once there is enough information to compute them, so a <c>SignatureDoesNotMatch</c> can be
/// reported back to the client the way S3 does.</summary>
public sealed record SigV4Result(
    SigV4Failure Failure,
    SigV4Parsed? Parsed,
    string? CanonicalRequest,
    string? StringToSign)
{
    /// <summary>Human-readable detail for the S3 error body; never contains the secret.</summary>
    public string? Message { get; init; }

    /// <summary>Who signed the request, set only when <see cref="Failure"/> is
    /// <see cref="SigV4Failure.None"/>, so the caller can authorise the operation without a second lookup.
    /// A projection, not the credential row: the encrypted secret never leaves the service.</summary>
    public S3Principal? Principal { get; init; }

    /// <summary>The SigV4 signing key for this request's credential scope, set only on success. It is what
    /// an <c>aws-chunked</c> body's per-chunk signatures are verified with, so the router can decode a
    /// streaming payload without looking the credential up (and decrypting the secret) a second time. Derived
    /// from the secret but not reversible to it, and never rendered into a response or a log.</summary>
    public byte[]? SigningKey { get; init; }
}

/// <summary>Verifies AWS Signature Version 4 in both the <c>Authorization</c> header form and the presigned
/// query form (DS §9.3). Any region is accepted, the service must be <c>s3</c>, header-form requests must be
/// within 15 minutes of our clock, and presigned requests must still be inside <c>X-Amz-Expires</c>.</summary>
public sealed class SigV4Verifier(S3CredentialService credentials, IClock clock)
{
    /// <summary>Largest difference between our clock and <c>x-amz-date</c> we will accept.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(15);

    private const string TimestampFormat = "yyyyMMdd'T'HHmmss'Z'";

    public async Task<SigV4Result> VerifyAsync(SigV4RequestView request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var parsed = SigV4Parser.Parse(request);
        if (parsed.Failure != SigV4Failure.None)
        {
            return parsed;
        }

        var claim = parsed.Parsed!;
        var now = clock.UtcNow;

        if (claim.IsPresigned)
        {
            if (now > claim.Timestamp + claim.Expires!.Value)
            {
                return new SigV4Result(SigV4Failure.ExpiredPresign, claim, null, null)
                {
                    Message = "Request has expired",
                };
            }
        }
        else if ((now - claim.Timestamp).Duration() > MaxClockSkew)
        {
            return new SigV4Result(SigV4Failure.RequestTimeTooSkewed, claim, null, null)
            {
                Message = "The difference between the request time and the current time is too large.",
            };
        }

        var found = await credentials.LookupAsync(claim.Credential.AccessKeyId, ct).ConfigureAwait(false);
        if (found is null)
        {
            return new SigV4Result(SigV4Failure.InvalidAccessKeyId, claim, null, null)
            {
                Message = "The AWS access key id you provided does not exist in our records.",
            };
        }

        // The canonical URI is the path exactly as the client sent it — whatever the client encoded is what
        // the client signed, so re-encoding it here could only ever break a signature that was correct.
        var canonicalRequest = SigV4Signer.CanonicalRequest(
            request.Method.ToUpperInvariant(),
            request.RawPath,
            SigV4Canonical.CanonicalQuery(request.Query, claim.IsPresigned ? "X-Amz-Signature" : null),
            SigV4Canonical.CanonicalHeaders(claim.SignedHeaders, request.Header),
            string.Join(';', claim.SignedHeaders),
            claim.PayloadHash);

        var stringToSign = SigV4Signer.StringToSign(
            claim.Timestamp.ToString(TimestampFormat, CultureInfo.InvariantCulture),
            SigV4Signer.Scope(claim.Credential),
            canonicalRequest);

        var signingKey = SigV4Canonical.SigningKey(
            found.Value.Secret, claim.Credential.Date, claim.Credential.Region, claim.Credential.Service);
        var expected = SigV4Signer.SignWithKey(signingKey, stringToSign);

        if (!HexEquals(expected, claim.Signature))
        {
            return new SigV4Result(SigV4Failure.SignatureDoesNotMatch, claim, canonicalRequest, stringToSign)
            {
                Message = "The request signature we calculated does not match the signature you provided. " +
                          "Check your key and signing method.",
            };
        }

        return new SigV4Result(SigV4Failure.None, claim, canonicalRequest, stringToSign)
        {
            Principal = new S3Principal(
                found.Value.Credential.Id,
                found.Value.Credential.Name,
                found.Value.Credential.Scope,
                found.Value.Credential.AccessKeyId),
            SigningKey = signingKey,
        };
    }

    /// <summary>Constant-time comparison of two lowercase hex signatures.</summary>
    private static bool HexEquals(string expected, string provided) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(provided.ToLowerInvariant()));
}
