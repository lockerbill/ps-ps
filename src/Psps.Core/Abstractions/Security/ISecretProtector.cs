namespace Psps.Core.Abstractions.Security;

/// <summary>AES-256-GCM secret protection (DS §9.1). Protected values look like "enc:v1:&lt;base64(nonce||ct||tag)&gt;".</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);

    string Unprotect(string protectedValue);

    bool IsProtected(string value);
}
