using System.Security.Cryptography;
using System.Text;
using Psps.Core.Abstractions.Security;

namespace Psps.Core.Security;

/// <summary>AES-256-GCM secret protector (DS §9.1). Output is "enc:v1:&lt;base64(nonce||ct||tag)&gt;".</summary>
public sealed class AesGcmSecretProtector : ISecretProtector
{
    private const string Prefix = "enc:v1:";
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;

    private readonly byte[] _key;

    public AesGcmSecretProtector(MasterKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _key = key.Key.ToArray();
    }

    public string Protect(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var ciphertext = new byte[plaintextBytes.Length];
        var tag = new byte[TagSizeBytes];

        using (var aesGcm = new AesGcm(_key, TagSizeBytes))
        {
            aesGcm.Encrypt(nonce, plaintextBytes, ciphertext, tag);
        }

        var payload = new byte[nonce.Length + ciphertext.Length + tag.Length];
        nonce.CopyTo(payload, 0);
        ciphertext.CopyTo(payload, nonce.Length);
        tag.CopyTo(payload, nonce.Length + ciphertext.Length);

        return Prefix + Convert.ToBase64String(payload);
    }

    public string Unprotect(string protectedValue)
    {
        ArgumentNullException.ThrowIfNull(protectedValue);
        if (!IsProtected(protectedValue))
        {
            throw new FormatException("Value does not have the 'enc:v1:' protected-secret prefix.");
        }

        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(protectedValue[Prefix.Length..]);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Protected secret payload is not valid base64.", ex);
        }

        if (payload.Length < NonceSizeBytes + TagSizeBytes)
        {
            throw new CryptographicException("Protected secret payload is too short.");
        }

        var nonce = payload.AsSpan(0, NonceSizeBytes);
        var ciphertext = payload.AsSpan(NonceSizeBytes, payload.Length - NonceSizeBytes - TagSizeBytes);
        var tag = payload.AsSpan(payload.Length - TagSizeBytes, TagSizeBytes);
        var plaintext = new byte[ciphertext.Length];

        using (var aesGcm = new AesGcm(_key, TagSizeBytes))
        {
            // Throws CryptographicException (or a subtype) when the tag doesn't verify: tamper detected.
            aesGcm.Decrypt(nonce, ciphertext, tag, plaintext);
        }

        return Encoding.UTF8.GetString(plaintext);
    }

    public bool IsProtected(string value) =>
        value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);
}
