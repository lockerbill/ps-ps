using System.Security.Cryptography;
using System.Text;

namespace Psps.Server.Api.S3.Auth;

/// <summary>Assembles the SigV4 canonical request, the string to sign and the final signature (DS §9.3).
/// The service is a parameter here so the AWS test-suite vectors (service "service") can be reproduced; the
/// verifier is the layer that insists on <c>s3</c>.</summary>
public static class SigV4Signer
{
    public const string Algorithm = "AWS4-HMAC-SHA256";
    public const string Terminator = "aws4_request";

    /// <summary>The credential scope, <c>yyyyMMdd/region/service/aws4_request</c>.</summary>
    public static string Scope(SigV4Credential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        return $"{credential.Date}/{credential.Region}/{credential.Service}/{Terminator}";
    }

    public static string CanonicalRequest(
        string method,
        string canonicalUri,
        string canonicalQuery,
        string canonicalHeaders,
        string signedHeaders,
        string payloadHash) =>
        string.Concat(
            method, "\n", canonicalUri, "\n", canonicalQuery, "\n", canonicalHeaders, "\n", signedHeaders, "\n",
            payloadHash);

    public static string StringToSign(string timestamp, string scope, string canonicalRequest) =>
        string.Concat(
            Algorithm, "\n", timestamp, "\n", scope, "\n",
            SigV4Canonical.Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest)));

    public static string Sign(string secret, SigV4Credential credential, string stringToSign)
    {
        ArgumentNullException.ThrowIfNull(credential);
        return SignWithKey(
            SigV4Canonical.SigningKey(secret, credential.Date, credential.Region, credential.Service),
            stringToSign);
    }

    /// <summary>Signs with an already derived signing key — what the chunked decoder needs, since it signs
    /// many chunks under one key.</summary>
    public static string SignWithKey(byte[] signingKey, string stringToSign) =>
        SigV4Canonical.Hex(HMACSHA256.HashData(signingKey, Encoding.UTF8.GetBytes(stringToSign)));
}
