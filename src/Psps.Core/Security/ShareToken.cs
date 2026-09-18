using System.Security.Cryptography;
using System.Text;

namespace Psps.Core.Security;

/// <summary>Share link tokens: 32 random bytes as 43 base64url characters, stored only as their SHA-256
/// (DS §8.5, §9.1). The same secret encoding as <see cref="ApiKeyFormat"/>, without the key's lookup prefix —
/// a share is found by the hash of the whole token.</summary>
public static class ShareToken
{
    private const int SecretBytesLength = 32;
    private const int TokenLength = 43; // 32 bytes base64url, no padding

    public static (string Token, string Hash) Create()
    {
        var token = Base64UrlEncode(RandomNumberGenerator.GetBytes(SecretBytesLength));
        return (token, HashOf(token));
    }

    public static string HashOf(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    /// <summary>Shape only, so a garbage path never costs a query. A token of the right shape still has to
    /// be looked up before it means anything.</summary>
    public static bool LooksValid(string token)
    {
        if (token is null || token.Length != TokenLength)
        {
            return false;
        }

        foreach (var ch in token)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
