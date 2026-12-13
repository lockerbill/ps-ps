using System.Security.Cryptography;

namespace Psps.Core.Ids;

/// <summary>
/// Generates 26-character Crockford base32 ULIDs (https://github.com/ulid/spec): a 48-bit
/// millisecond timestamp followed by 80 bits of randomness. Values are monotonic within a
/// millisecond so a tight generation loop still sorts correctly.
/// </summary>
public static class Ulid
{
    private const string CrockfordAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int EncodedLength = 26;

    // Lock-free monotonic state: a CAS loop over an immutable (timestamp, random) pair.
    private static State? _last;

    public static string NewString()
    {
        var timestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        while (true)
        {
            var previous = Volatile.Read(ref _last);
            UInt128 random;
            var effectiveTimestamp = timestampMs;

            if (previous is not null && previous.TimestampMs == effectiveTimestamp)
            {
                random = previous.Random + 1;
                if (random == UInt128.Zero)
                {
                    // 80-bit randomness overflowed (astronomically unlikely): spill into the next millisecond.
                    effectiveTimestamp++;
                    random = NextRandom80();
                }
            }
            else if (previous is not null && previous.TimestampMs > effectiveTimestamp)
            {
                // Clock moved backwards: keep monotonicity by staying on the last timestamp.
                effectiveTimestamp = previous.TimestampMs;
                random = previous.Random + 1;
            }
            else
            {
                random = NextRandom80();
            }

            var next = new State(effectiveTimestamp, random);
            if (Interlocked.CompareExchange(ref _last, next, previous) == previous)
            {
                return Encode(effectiveTimestamp, random);
            }
        }
    }

    private static UInt128 NextRandom80()
    {
        Span<byte> bytes = stackalloc byte[10];
        RandomNumberGenerator.Fill(bytes);

        UInt128 value = 0;
        foreach (var b in bytes)
        {
            value = (value << 8) | b;
        }

        return value;
    }

    private static string Encode(long timestampMs, UInt128 random)
    {
        var value = ((UInt128)(ulong)timestampMs << 80) | random;
        Span<char> chars = stackalloc char[EncodedLength];
        for (var i = EncodedLength - 1; i >= 0; i--)
        {
            chars[i] = CrockfordAlphabet[(int)(value & 0x1F)];
            value >>= 5;
        }

        return new string(chars);
    }

    private sealed record State(long TimestampMs, UInt128 Random);
}
