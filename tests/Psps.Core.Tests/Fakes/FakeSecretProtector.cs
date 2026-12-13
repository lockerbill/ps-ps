using Psps.Core.Abstractions.Security;
using Psps.Core.Security;

namespace Psps.Core.Tests.Fakes;

/// <summary>Wraps the real <see cref="AesGcmSecretProtector"/> with a freshly generated key per instance, so
/// tests exercise real encrypt/decrypt round-tripping without a shared fixture key.</summary>
public sealed class FakeSecretProtector : ISecretProtector
{
    private readonly AesGcmSecretProtector _inner = new(MasterKey.Generate());

    public string Protect(string plaintext) => _inner.Protect(plaintext);

    public string Unprotect(string protectedValue) => _inner.Unprotect(protectedValue);

    public bool IsProtected(string value) => _inner.IsProtected(value);
}
