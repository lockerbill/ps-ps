namespace Psps.Core.Security;

/// <summary>Password hashing for share links (DS §8.5). The real implementation is Argon2id and lives in
/// <c>Psps.Server</c>: Core depends on no hashing package, only on this contract.</summary>
public interface IPasswordHasher
{
    /// <summary>Hashes <paramref name="password"/> with a fresh salt. The result carries the algorithm and
    /// its parameters, so a later parameter change still verifies hashes written today.</summary>
    string Hash(string password);

    /// <summary>Constant-time check of <paramref name="password"/> against <paramref name="hash"/>. False —
    /// never an exception — for a hash this implementation cannot read.</summary>
    bool Verify(string password, string hash);
}
