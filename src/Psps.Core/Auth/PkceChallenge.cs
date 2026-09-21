using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Psps.Core.Auth;

/// <summary>PKCE (RFC 7636) for the two providers that register no client secret with a desktop application
/// (ADR-0022): a random <c>code_verifier</c> the flow keeps to itself, and the <c>code_challenge</c> derived
/// from it that travels in the consent URL instead. Stateless — every call is independent — so there is
/// nothing here to hold onto beyond the two strings a call returns.</summary>
public static class PkceChallenge
{
    /// <summary>A fresh (verifier, challenge) pair: the verifier is 32 random bytes, base64url-encoded (43
    /// characters, all of it the unreserved set RFC 7636 §4.1 requires); the challenge is the S256 method of
    /// §4.2 — base64url, no padding, of the verifier's SHA-256.</summary>
    public static (string Verifier, string Challenge) Create()
    {
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return (verifier, Challenge(verifier));
    }

    /// <summary>The S256 <c>code_challenge</c> for a given <paramref name="verifier"/> (RFC 7636 §4.2):
    /// <c>base64url(SHA-256(ASCII(verifier)))</c>, no padding. A pure function of the verifier, so the
    /// exchange can be re-derived from nothing but the verifier <see cref="Psps.Core.Services.OAuthStateStore"/>
    /// already holds — and so a hard-coded vector can check the encoding independently of
    /// <see cref="Create"/>'s randomness.</summary>
    public static string Challenge(string verifier)
    {
        ArgumentException.ThrowIfNullOrEmpty(verifier);

        return Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    }
}
