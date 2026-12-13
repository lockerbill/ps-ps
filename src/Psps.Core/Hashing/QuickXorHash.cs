using System.Buffers.Binary;

namespace Psps.Core.Hashing;

/// <summary>Microsoft's QuickXorHash (DS §7.6) — the only checksum OneDrive/Graph reports for a file, so a
/// scrub that compares <c>blobs.provider_hash</c> against what <c>StatAsync</c> returns has to compute it
/// exactly as Microsoft does.
///
/// <para><b>The algorithm.</b> A 160-bit accumulator is treated as a ring of bits. The message's byte at
/// index <c>i</c> is XORed into the ring at bit offset <c>(11 * i) mod 160</c> — eight bits wide, wrapping
/// round the end of the ring — which is the "shift 11 per byte" of the published description. When the
/// message is over, the 64-bit little-endian byte COUNT is XORed into the last eight bytes of the 20-byte
/// result. Nothing else happens: there are no rounds and no non-linearity, which is why it is quick and why
/// it is a transport checksum rather than a security hash.</para>
///
/// <para>Written as an explicit ring rather than as a transcription of Microsoft's reference loop (which
/// strides the input by 160 and is therefore awkward to feed incrementally): the two agree on all 70
/// published vectors, at every append size, and this one resumes from an exported state. Not thread-safe: a
/// single instance must not be used from more than one thread at a time.</para></summary>
public sealed class QuickXorHash
{
    /// <summary>160 bits = 20 bytes, so the ring wraps on a byte boundary and a byte XORed at the very end
    /// continues at index 0 with no special case.</summary>
    private const int DigestSize = 20;

    private const int WidthInBits = DigestSize * 8;

    private const int Shift = 11;

    private const byte Version = 0x01;

    /// <summary>Version byte + the 20 cells + the 1-byte ring offset (0..159) + the 8-byte message length.</summary>
    private const int StateSize = 1 + DigestSize + 1 + 8;

    private readonly byte[] _cells;
    private int _offset;
    private long _length;
    private bool _finished;

    public QuickXorHash()
    {
        _cells = new byte[DigestSize];
    }

    private QuickXorHash(byte[] cells, int offset, long length)
    {
        _cells = cells;
        _offset = offset;
        _length = length;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (_finished)
        {
            throw new InvalidOperationException("The hash has already been finished.");
        }

        var cells = _cells;
        var offset = _offset;

        foreach (var value in data)
        {
            var index = offset >> 3;
            var bit = offset & 7;

            cells[index] ^= (byte)(value << bit);
            if (bit != 0)
            {
                // The high bits spill into the next cell, and past the last cell into the first: the ring is
                // 160 bits and a byte straddling bit 159 continues at bit 0.
                cells[index + 1 == DigestSize ? 0 : index + 1] ^= (byte)(value >> (8 - bit));
            }

            offset += Shift;
            if (offset >= WidthInBits)
            {
                offset -= WidthInBits;
            }
        }

        _offset = offset;
        _length += data.Length;
    }

    /// <summary>The 20-byte digest. Leaves the instance unusable for further <see cref="Append"/> calls.</summary>
    public byte[] Finish()
    {
        if (_finished)
        {
            throw new InvalidOperationException("The hash has already been finished.");
        }

        var digest = new byte[DigestSize];
        _cells.CopyTo(digest, 0);

        // Microsoft's final step: the message length, little-endian, XORed into the last eight bytes.
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(length, _length);
        for (var i = 0; i < length.Length; i++)
        {
            digest[DigestSize - length.Length + i] ^= length[i];
        }

        _finished = true;
        return digest;
    }

    /// <summary>The digest as OneDrive reports it: standard base64 of the 20 bytes.</summary>
    public string FinishBase64() => Convert.ToBase64String(Finish());

    /// <summary>Exports as: <see cref="Version"/>, the 20 ring cells, the ring offset, and the 8-byte
    /// (big-endian) message length — 30 bytes, fixed.</summary>
    public byte[] Export()
    {
        var state = new byte[StateSize];
        state[0] = Version;
        _cells.CopyTo(state, 1);
        state[1 + DigestSize] = (byte)_offset;
        BinaryPrimitives.WriteInt64BigEndian(state.AsSpan(2 + DigestSize, 8), _length);
        return state;
    }

    public static QuickXorHash Import(ReadOnlySpan<byte> state)
    {
        if (state.Length != StateSize)
        {
            throw new ArgumentException("Invalid QuickXorHash state length.", nameof(state));
        }

        if (state[0] != Version)
        {
            throw new ArgumentException("Unsupported QuickXorHash state version.", nameof(state));
        }

        var offset = state[1 + DigestSize];
        if (offset >= WidthInBits)
        {
            throw new ArgumentException("Invalid QuickXorHash ring offset.", nameof(state));
        }

        var cells = state.Slice(1, DigestSize).ToArray();
        var length = BinaryPrimitives.ReadInt64BigEndian(state.Slice(2 + DigestSize, 8));
        return new QuickXorHash(cells, offset, length);
    }
}
