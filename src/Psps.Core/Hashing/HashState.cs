using System.Buffers.Binary;

namespace Psps.Core.Hashing;

/// <summary>The resumable hashing state a multipart/resumable upload persists in <c>uploads.hash_state</c>
/// (DS §3.2, §6.2). Advanced only by <see cref="HashStateStream"/> as forwarded parts are read, and
/// round-tripped through <see cref="Export"/>/<see cref="Import"/> on every request since sessions have no
/// in-memory affinity. Not thread-safe: a single instance must not be used from more than one thread at a
/// time (the per-upload <c>SemaphoreSlim</c> in <c>UploadLocks</c> serialises access, DS §6.2).</summary>
public sealed class HashState
{
    private const byte Version = 0x01;

    public IncrementalSha256 Sha256 { get; }

    public IncrementalMd5 Md5 { get; }

    public long Bytes { get; set; }

    private HashState(IncrementalSha256 sha256, IncrementalMd5 md5, long bytes)
    {
        Sha256 = sha256;
        Md5 = md5;
        Bytes = bytes;
    }

    public static HashState New() => new(new IncrementalSha256(), new IncrementalMd5(), 0);

    /// <summary>Exports as: 0x01 version byte, 1-byte SHA-256 state length + the SHA-256 state, 1-byte MD5
    /// state length + the MD5 state, then the 8-byte (big-endian) <see cref="Bytes"/> count. At most
    /// 1 + 1 + 104 + 1 + 88 + 8 = 203 bytes, comfortably under the 256-byte budget.</summary>
    public byte[] Export()
    {
        var sha256State = Sha256.Export();
        var md5State = Md5.Export();

        if (sha256State.Length > byte.MaxValue || md5State.Length > byte.MaxValue)
        {
            throw new InvalidOperationException("Hash sub-state exceeds the exportable length.");
        }

        var result = new byte[1 + 1 + sha256State.Length + 1 + md5State.Length + 8];
        var span = result.AsSpan();
        span[0] = Version;
        var offset = 1;

        span[offset++] = (byte)sha256State.Length;
        sha256State.CopyTo(span[offset..]);
        offset += sha256State.Length;

        span[offset++] = (byte)md5State.Length;
        md5State.CopyTo(span[offset..]);
        offset += md5State.Length;

        BinaryPrimitives.WriteInt64BigEndian(span.Slice(offset, 8), Bytes);
        return result;
    }

    public static HashState Import(ReadOnlySpan<byte> state)
    {
        if (state.Length < 1)
        {
            throw new ArgumentException("Empty hash state.", nameof(state));
        }

        if (state[0] != Version)
        {
            throw new ArgumentException("Unsupported hash state version.", nameof(state));
        }

        var offset = 1;

        if (offset + 1 > state.Length)
        {
            throw new ArgumentException("Truncated hash state.", nameof(state));
        }

        var sha256Length = state[offset++];
        if (offset + sha256Length > state.Length)
        {
            throw new ArgumentException("Truncated hash state.", nameof(state));
        }

        var sha256 = IncrementalSha256.Import(state.Slice(offset, sha256Length));
        offset += sha256Length;

        if (offset + 1 > state.Length)
        {
            throw new ArgumentException("Truncated hash state.", nameof(state));
        }

        var md5Length = state[offset++];

        if (offset + md5Length + 8 != state.Length)
        {
            throw new ArgumentException("Truncated hash state.", nameof(state));
        }

        var md5 = IncrementalMd5.Import(state.Slice(offset, md5Length));
        offset += md5Length;

        var bytes = BinaryPrimitives.ReadInt64BigEndian(state.Slice(offset, 8));
        return new HashState(sha256, md5, bytes);
    }
}
