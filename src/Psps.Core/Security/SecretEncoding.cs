using System.Security.Cryptography;
using System.Text;

namespace Psps.Core.Security;

/// <summary>The base64url-of-32-random-bytes secret encoding and its SHA-256 lookup hash, shared by every
/// bearer secret ps-ps mints — <see cref="ShareToken"/> and <see cref="ApiKeyFormat"/> — so the two
/// implementations cannot drift apart one character at a time (DS §9.1, §9.2).</summary>
internal static class SecretEncoding
{
    public static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string HashOf(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
    }
}
