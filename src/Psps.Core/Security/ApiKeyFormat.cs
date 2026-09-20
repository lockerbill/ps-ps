using System.Security.Cryptography;
using System.Text;

namespace Psps.Core.Security;

/// <summary>API key tokens: "psps_&lt;8-char prefix&gt;_&lt;43-char base64url of 32 random bytes&gt;" (DS §9.2, FS §12.1).</summary>
public static class ApiKeyFormat
{
    /// <summary>The literal every API key token starts with. Public because one place outside this type has
    /// to recognise an API key WITHOUT parsing it: the anonymous <c>/s/{token}</c> route, where a Bearer
    /// value carrying this prefix is an operator's key attached by their tooling and not a share password
    /// (FS §10).</summary>
    public const string TokenPrefix = "psps_";
    private const int PrefixLength = 8;
    private const int SecretBytesLength = 32;
    private const int SecretEncodedLength = 43; // 32 bytes base64url, no padding
    private const string PrefixAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    public static (string Token, string Prefix, string Hash) Create()
    {
        var prefix = GeneratePrefix();
        var secret = Base64UrlEncode(RandomNumberGenerator.GetBytes(SecretBytesLength));
        var token = $"{TokenPrefix}{prefix}_{secret}";
        return (token, prefix, HashOf(token));
    }

    /// <summary>Validates shape only (does not verify the token is a live key). The base64url secret may
    /// itself contain '_' or '-', so the token is parsed by fixed field lengths, not by splitting on '_'.</summary>
    public static bool TryParse(string token, out string prefix)
    {
        prefix = "";

        if (string.IsNullOrEmpty(token) || !token.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var expectedLength = TokenPrefix.Length + PrefixLength + 1 /* '_' */ + SecretEncodedLength;

        if (token.Length != expectedLength || token[TokenPrefix.Length + PrefixLength] != '_')
        {
            return false;
        }

        var candidatePrefix = token.Substring(TokenPrefix.Length, PrefixLength);
        var secret = token[(TokenPrefix.Length + PrefixLength + 1)..];

        foreach (var ch in candidatePrefix)
        {
            if (!char.IsAsciiLetterOrDigit(ch))
            {
                return false;
            }
        }

        foreach (var ch in secret)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
            {
                return false;
            }
        }

        prefix = candidatePrefix;
        return true;
    }

    public static string HashOf(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    private static string GeneratePrefix()
    {
        Span<char> chars = stackalloc char[PrefixLength];
        for (var i = 0; i < PrefixLength; i++)
        {
            chars[i] = PrefixAlphabet[RandomNumberGenerator.GetInt32(PrefixAlphabet.Length)];
        }

        return new string(chars);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
