using Psps.Core.Security;

namespace Psps.Core.Tests.Fakes;

/// <summary>A hash a unit test can read: <c>"fake$" + password</c>. It exists so Core service tests are not
/// paying 64 MiB and three passes of Argon2id per password check — it is never registered in the server,
/// where <c>Argon2PasswordHasher</c> is the only implementation.</summary>
internal sealed class FakePasswordHasher : IPasswordHasher
{
    public string Hash(string password) => "fake$" + password;

    public bool Verify(string password, string hash) =>
        string.Equals(Hash(password), hash, StringComparison.Ordinal);
}
