using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Psps.Server.Api.S3.Auth;

/// <summary>Accumulates one S3 checksum over a body as it streams past. Disposable because the SHA variants
/// hold an <see cref="IncrementalHash"/>.</summary>
public interface IS3ChecksumHasher : IDisposable
{
    void Append(ReadOnlySpan<byte> data);

    /// <summary>The digest in the base64 form S3 puts in <c>x-amz-checksum-*</c>.</summary>
    string ToBase64();
}

/// <summary>The checksum algorithms S3 accepts in an <c>x-amz-checksum-*</c> header or aws-chunked trailer:
/// CRC-32 (reflected polynomial 0xEDB88320), CRC-32C (0x82F63B78), SHA-1 and SHA-256. The CRCs are
/// table-driven and incremental so a body is never buffered to checksum it (DS §9.3).</summary>
public static class S3Checksums
{
    public const string Crc32Header = "x-amz-checksum-crc32";
    public const string Crc32CHeader = "x-amz-checksum-crc32c";
    public const string Sha1Header = "x-amz-checksum-sha1";
    public const string Sha256Header = "x-amz-checksum-sha256";

    private static readonly uint[] Crc32Table = BuildTable(0xEDB88320u);
    private static readonly uint[] Crc32CTable = BuildTable(0x82F63B78u);

    public static uint Crc32(ReadOnlySpan<byte> data) => Finish(Update(Crc32Table, 0xFFFFFFFFu, data));

    public static uint Crc32C(ReadOnlySpan<byte> data) => Finish(Update(Crc32CTable, 0xFFFFFFFFu, data));

    public static bool IsChecksumHeader(string name) =>
        name is Crc32Header or Crc32CHeader or Sha1Header or Sha256Header;

    /// <summary>A hasher for the named trailer, or null when the name is not one of the four checksum
    /// trailers psps verifies (an unknown algorithm is recorded but not checked).</summary>
    public static IS3ChecksumHasher? CreateHasher(string headerName) =>
        headerName?.ToLowerInvariant() switch
        {
            Crc32Header => new CrcHasher(Crc32Table),
            Crc32CHeader => new CrcHasher(Crc32CTable),
            Sha1Header => new IncrementalHasher(HashAlgorithmName.SHA1),
            Sha256Header => new IncrementalHasher(HashAlgorithmName.SHA256),
            _ => null,
        };

    private static uint[] BuildTable(uint polynomial)
    {
        var table = new uint[256];
        for (var i = 0u; i < 256u; i++)
        {
            var entry = i;
            for (var bit = 0; bit < 8; bit++)
            {
                entry = (entry & 1) != 0 ? (entry >> 1) ^ polynomial : entry >> 1;
            }

            table[i] = entry;
        }

        return table;
    }

    private static uint Update(uint[] table, uint state, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            state = table[(state ^ b) & 0xFF] ^ (state >> 8);
        }

        return state;
    }

    private static uint Finish(uint state) => state ^ 0xFFFFFFFFu;

    private sealed class CrcHasher(uint[] table) : IS3ChecksumHasher
    {
        private uint _state = 0xFFFFFFFFu;

        public void Append(ReadOnlySpan<byte> data) => _state = Update(table, _state, data);

        public string ToBase64()
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, Finish(_state));
            return Convert.ToBase64String(bytes);
        }

        public void Dispose()
        {
            // Nothing to release; the interface is disposable for the SHA variants.
        }
    }

    private sealed class IncrementalHasher(HashAlgorithmName algorithm) : IS3ChecksumHasher
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(algorithm);

        public void Append(ReadOnlySpan<byte> data) => _hash.AppendData(data);

        public string ToBase64() => Convert.ToBase64String(_hash.GetCurrentHash());

        public void Dispose() => _hash.Dispose();
    }
}
