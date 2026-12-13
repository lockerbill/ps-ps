using System.Buffers.Binary;
using System.Numerics;

namespace Psps.Core.Hashing;

/// <summary>Hand-written incremental MD5 (RFC 1321) whose internal state can be exported and re-imported
/// mid-message, for the same reason as <see cref="IncrementalSha256"/> (DS §6.2): per-part MD5s feed the S3
/// composite ETag, and the running MD5 over the whole upload is part of the resumable <c>hash_state</c>.
/// Little-endian word layout throughout, per the spec. Not thread-safe: a single instance must not be
/// used from more than one thread at a time.</summary>
public sealed class IncrementalMd5
{
    private const int BlockSize = 64;
    private const int DigestSize = 16;
    private const byte Version = 0x01;

    /// <summary>Version prefix + 4 words + 8-byte total length; the pending block (0..63 bytes) follows.</summary>
    private const int HeaderSize = 1 + (4 * 4) + 8;

    /// <summary>RFC 1321's sine-derived round constants, <c>T[i] = floor(abs(sin(i + 1)) * 2^32)</c>,
    /// hard-coded rather than computed from <see cref="Math.Sin(double)"/> at load time: that function is
    /// not guaranteed to be bit-identical across runtimes/CPUs, which would make this table (and every
    /// digest built from it) non-portable. <see cref="IncrementalMd5Tests"/> keeps a test that this table
    /// equals the sine formula, to document provenance without depending on it at run time.</summary>
    private static readonly uint[] K =
    [
        0xd76aa478, 0xe8c7b756, 0x242070db, 0xc1bdceee, 0xf57c0faf, 0x4787c62a, 0xa8304613, 0xfd469501,
        0x698098d8, 0x8b44f7af, 0xffff5bb1, 0x895cd7be, 0x6b901122, 0xfd987193, 0xa679438e, 0x49b40821,
        0xf61e2562, 0xc040b340, 0x265e5a51, 0xe9b6c7aa, 0xd62f105d, 0x02441453, 0xd8a1e681, 0xe7d3fbc8,
        0x21e1cde6, 0xc33707d6, 0xf4d50d87, 0x455a14ed, 0xa9e3e905, 0xfcefa3f8, 0x676f02d9, 0x8d2a4c8a,
        0xfffa3942, 0x8771f681, 0x6d9d6122, 0xfde5380c, 0xa4beea44, 0x4bdecfa9, 0xf6bb4b60, 0xbebfbc70,
        0x289b7ec6, 0xeaa127fa, 0xd4ef3085, 0x04881d05, 0xd9d4d039, 0xe6db99e5, 0x1fa27cf8, 0xc4ac5665,
        0xf4292244, 0x432aff97, 0xab9423a7, 0xfc93a039, 0x655b59c3, 0x8f0ccc92, 0xffeff47d, 0x85845dd1,
        0x6fa87e4f, 0xfe2ce6e0, 0xa3014314, 0x4e0811a1, 0xf7537e82, 0xbd3af235, 0x2ad7d2bb, 0xeb86d391,
    ];

    private static readonly int[] Shifts =
    [
        7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
        5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20,
        4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
        6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21,
    ];

    private static readonly uint[] InitialWords = [0x67452301, 0xefcdab89, 0x98badcfe, 0x10325476];

    private readonly uint[] _words;
    private readonly byte[] _buffer = new byte[BlockSize];
    private int _bufferLength;
    private ulong _totalLength;
    private bool _finished;

    public IncrementalMd5()
    {
        _words = (uint[])InitialWords.Clone();
    }

    private IncrementalMd5(uint[] words, byte[] buffer, int bufferLength, ulong totalLength, bool finished)
    {
        _words = words;
        buffer.CopyTo(_buffer, 0);
        _bufferLength = bufferLength;
        _totalLength = totalLength;
        _finished = finished;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (_finished)
        {
            throw new InvalidOperationException("The hash has already been finished.");
        }

        _totalLength += (ulong)data.Length;
        AppendCore(data);
    }

    /// <summary>Exports the state as: <see cref="Version"/> byte, 4 words (little-endian), the 8-byte total byte count
    /// (big-endian), then the 0..63 pending block bytes. At most 25 + 63 = 88 bytes.</summary>
    public byte[] Export()
    {
        var result = new byte[HeaderSize + _bufferLength];
        var span = result.AsSpan();
        span[0] = Version;
        var offset = 1;
        for (var i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), _words[i]);
            offset += 4;
        }

        BinaryPrimitives.WriteUInt64BigEndian(span.Slice(offset, 8), _totalLength);
        offset += 8;
        _buffer.AsSpan(0, _bufferLength).CopyTo(span[offset..]);
        return result;
    }

    public static IncrementalMd5 Import(ReadOnlySpan<byte> state)
    {
        if (state.Length < HeaderSize || state.Length > HeaderSize + BlockSize - 1)
        {
            throw new ArgumentException("Invalid MD5 state length.", nameof(state));
        }

        if (state[0] != Version)
        {
            throw new ArgumentException("Unsupported MD5 state version.", nameof(state));
        }

        var words = new uint[4];
        var offset = 1;
        for (var i = 0; i < 4; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(state.Slice(offset, 4));
            offset += 4;
        }

        var totalLength = BinaryPrimitives.ReadUInt64BigEndian(state.Slice(offset, 8));
        offset += 8;
        var pending = state[offset..];
        var buffer = new byte[BlockSize];
        pending.CopyTo(buffer);
        return new IncrementalMd5(words, buffer, pending.Length, totalLength, finished: false);
    }

    /// <summary>Pads and processes the final block(s), returns the 16-byte digest, and leaves the instance
    /// unusable for further <see cref="Append"/> calls.</summary>
    public byte[] Finish()
    {
        if (_finished)
        {
            throw new InvalidOperationException("The hash has already been finished.");
        }

        var bitLength = _totalLength * 8;

        Span<byte> pad = stackalloc byte[BlockSize];
        pad.Clear();
        pad[0] = 0x80;
        var padLength = _bufferLength < 56 ? 56 - _bufferLength : (BlockSize + 56) - _bufferLength;
        AppendCore(pad[..padLength]);

        Span<byte> lengthBytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(lengthBytes, bitLength);
        AppendCore(lengthBytes);

        var digest = new byte[DigestSize];
        for (var i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(digest.AsSpan(i * 4, 4), _words[i]);
        }

        _finished = true;
        return digest;
    }

    public IncrementalMd5 Clone() => new((uint[])_words.Clone(), _buffer, _bufferLength, _totalLength, _finished);

    /// <summary>Feeds bytes into the block buffer/compression pipeline without touching <see cref="_totalLength"/>
    /// (used both by <see cref="Append"/>, which has already accounted for the length, and by <see cref="Finish"/>'s
    /// padding, which must never count towards it).</summary>
    private void AppendCore(ReadOnlySpan<byte> data)
    {
        var offset = 0;

        if (_bufferLength > 0)
        {
            var need = BlockSize - _bufferLength;
            var take = Math.Min(need, data.Length);
            data[..take].CopyTo(_buffer.AsSpan(_bufferLength));
            _bufferLength += take;
            offset = take;

            if (_bufferLength == BlockSize)
            {
                ProcessBlock(_buffer);
                _bufferLength = 0;
            }
        }

        while (data.Length - offset >= BlockSize)
        {
            ProcessBlock(data.Slice(offset, BlockSize));
            offset += BlockSize;
        }

        var remaining = data.Length - offset;
        if (remaining > 0)
        {
            data[offset..].CopyTo(_buffer.AsSpan(_bufferLength));
            _bufferLength += remaining;
        }
    }

    private void ProcessBlock(ReadOnlySpan<byte> block)
    {
        Span<uint> m = stackalloc uint[16];
        for (var i = 0; i < 16; i++)
        {
            m[i] = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(i * 4, 4));
        }

        var a = _words[0];
        var b = _words[1];
        var c = _words[2];
        var d = _words[3];

        for (var i = 0; i < 64; i++)
        {
            uint f;
            int g;

            if (i < 16)
            {
                f = (b & c) | (~b & d);
                g = i;
            }
            else if (i < 32)
            {
                f = (d & b) | (~d & c);
                g = ((5 * i) + 1) % 16;
            }
            else if (i < 48)
            {
                f = b ^ c ^ d;
                g = ((3 * i) + 5) % 16;
            }
            else
            {
                f = c ^ (b | ~d);
                g = (7 * i) % 16;
            }

            f += a + K[i] + m[g];
            a = d;
            d = c;
            c = b;
            b += BitOperations.RotateLeft(f, Shifts[i]);
        }

        _words[0] += a;
        _words[1] += b;
        _words[2] += c;
        _words[3] += d;
    }
}
