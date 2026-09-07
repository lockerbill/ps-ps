using System.Security.Cryptography;

namespace Psps.Core.Security;

/// <summary>S3 credential material (FS §12.2): an access key id of "PSPS" + 16 uppercase alphanumerics and a
/// 40-character secret access key, both drawn from <see cref="RandomNumberGenerator"/>. The shapes mirror what
/// AWS SDKs and rclone expect, so a psps credential drops into any S3 client's config unchanged.</summary>
public static class S3CredentialFormat
{
    public const string AccessKeyIdPrefix = "PSPS";
    public const int AccessKeyIdRandomLength = 16;
    public const int SecretLength = 40;

    private const string AccessKeyIdAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private const string SecretAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    public static string NewAccessKeyId() =>
        AccessKeyIdPrefix + RandomString(AccessKeyIdAlphabet, AccessKeyIdRandomLength);

    public static string NewSecret() => RandomString(SecretAlphabet, SecretLength);

    /// <summary>Validates shape only (does not verify the id names a live credential). Used to reject
    /// obviously-not-ours access key ids before touching the index on a SigV4 path.</summary>
    public static bool IsWellFormedAccessKeyId(string? accessKeyId)
    {
        if (accessKeyId is null ||
            accessKeyId.Length != AccessKeyIdPrefix.Length + AccessKeyIdRandomLength ||
            !accessKeyId.StartsWith(AccessKeyIdPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in accessKeyId.AsSpan(AccessKeyIdPrefix.Length))
        {
            if (!char.IsAsciiDigit(ch) && !char.IsAsciiLetterUpper(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static string RandomString(string alphabet, int length)
    {
        Span<char> chars = stackalloc char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        return new string(chars);
    }
}
