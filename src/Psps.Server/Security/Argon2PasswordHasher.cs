using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using Psps.Core.Security;

namespace Psps.Server.Security;

/// <summary>Argon2id share-link passwords (DS §8.5): 64 MiB, 3 passes, 1 lane, a fresh 16-byte salt and a
/// 32-byte tag, written as the standard PHC string
/// <c>$argon2id$v=19$m=65536,t=3,p=1$&lt;salt&gt;$&lt;hash&gt;</c>.
///
/// <para><see cref="Verify"/> re-derives with the parameters embedded in the stored string rather than the
/// constants below, so raising the cost later keeps every password written before the change working: the
/// new cost applies to the next hash of it, not to the check.</para></summary>
public sealed class Argon2PasswordHasher : IPasswordHasher
{
    private const int MemoryKib = 65536;
    private const int Iterations = 3;
    private const int Parallelism = 1;
    private const int SaltLength = 16;
    private const int HashLength = 32;

    /// <summary>Argon2 version 1.3, the only one Konscious implements and the only one this reads.</summary>
    private const string VersionField = "v=19";

    // Bounds on what a stored string may ask this process to allocate, so a corrupted or hand-edited row
    // cannot turn a password check into a gigabyte of work.
    private const int MaxMemoryKib = 1 << 20; // 1 GiB
    private const int MaxIterations = 16;
    private const int MaxParallelism = 16;
    private const int MinSaltLength = 8;
    private const int MaxHashLength = 128;

    public string Hash(string password)
    {
        ArgumentNullException.ThrowIfNull(password);

        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var hash = Derive(password, salt, MemoryKib, Iterations, Parallelism, HashLength);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"$argon2id${VersionField}$m={MemoryKib},t={Iterations},p={Parallelism}${Encode(salt)}${Encode(hash)}");
    }

    public bool Verify(string password, string hash)
    {
        if (password is null || !TryParse(hash, out var parameters))
        {
            return false;
        }

        var candidate = Derive(
            password,
            parameters.Salt,
            parameters.MemoryKib,
            parameters.Iterations,
            parameters.Parallelism,
            parameters.Hash.Length);

        return CryptographicOperations.FixedTimeEquals(candidate, parameters.Hash);
    }

    private static byte[] Derive(string password, byte[] salt, int memoryKib, int iterations, int parallelism, int length)
    {
        using var argon2 = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            MemorySize = memoryKib,
            Iterations = iterations,
            DegreeOfParallelism = parallelism,
        };

        return argon2.GetBytes(length);
    }

    /// <summary>Reads <c>$argon2id$v=19$m=&lt;n&gt;,t=&lt;n&gt;,p=&lt;n&gt;$&lt;salt&gt;$&lt;hash&gt;</c>.
    /// Anything else — another variant, another version, a field out of range, base64 that does not
    /// decode — is a hash this implementation cannot read, and the caller is told "no", never thrown at.</summary>
    private static bool TryParse(string value, out (byte[] Salt, byte[] Hash, int MemoryKib, int Iterations, int Parallelism) parameters)
    {
        parameters = default;

        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var parts = value.Split('$');
        if (parts.Length != 6 ||
            parts[0].Length != 0 ||
            !string.Equals(parts[1], "argon2id", StringComparison.Ordinal) ||
            !string.Equals(parts[2], VersionField, StringComparison.Ordinal))
        {
            return false;
        }

        var costs = parts[3].Split(',');
        if (costs.Length != 3 ||
            !TryReadCost(costs[0], "m=", 8, MaxMemoryKib, out var memoryKib) ||
            !TryReadCost(costs[1], "t=", 1, MaxIterations, out var iterations) ||
            !TryReadCost(costs[2], "p=", 1, MaxParallelism, out var parallelism) ||
            memoryKib < 8 * parallelism)
        {
            return false;
        }

        if (!TryDecode(parts[4], out var salt) || salt.Length < MinSaltLength ||
            !TryDecode(parts[5], out var hash) || hash.Length is < 4 or > MaxHashLength)
        {
            return false;
        }

        parameters = (salt, hash, memoryKib, iterations, parallelism);
        return true;
    }

    private static bool TryReadCost(string field, string name, int min, int max, out int value)
    {
        value = 0;
        return field.StartsWith(name, StringComparison.Ordinal)
            && int.TryParse(field[name.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value >= min
            && value <= max;
    }

    /// <summary>PHC base64: the standard alphabet with the padding left off.</summary>
    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=');

    private static bool TryDecode(string value, out byte[] bytes)
    {
        bytes = [];

        var padded = (value.Length % 4) switch
        {
            0 => value,
            2 => value + "==",
            3 => value + "=",
            _ => null,
        };

        if (padded is null)
        {
            return false;
        }

        var buffer = new byte[padded.Length / 4 * 3];
        if (!Convert.TryFromBase64String(padded, buffer, out var written))
        {
            return false;
        }

        bytes = buffer[..written];
        return true;
    }
}
