using System.Buffers.Binary;
using System.Numerics;

namespace Psps.Core.Hashing;

/// <summary>Hand-written incremental SHA-256 (RFC 6234) whose internal state can be exported and re-imported
/// mid-message. <see cref="System.Security.Cryptography.IncrementalHash"/> cannot do this, and it is required
/// so a resumable upload's hash can be persisted with <c>uploads.hash_state</c> and continued after a
/// restart (DS §6.2). Big-endian word layout throughout, per the spec. Not thread-safe: a single instance
/// must not be used from more than one thread at a time.</summary>
public sealed class IncrementalSha256
{
    private const int BlockSize = 64;
    private const int DigestSize = 32;
    private const byte Version = 0x01;

    /// <summary>Version prefix + 8 h-words + 8-byte total length; the pending block (0..63 bytes) follows.</summary>
    private const int HeaderSize = 1 + (8 * 4) + 8;

    private static readonly uint[] K =
    [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
    ];

    private static readonly uint[] InitialH =
    [
        0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19,
    ];

    private readonly uint[] _h;
    private readonly byte[] _buffer = new byte[BlockSize];
    private int _bufferLength;
    private ulong _totalLength;
    private bool _finished;

    public IncrementalSha256()
    {
        _h = (uint[])InitialH.Clone();
    }

    private IncrementalSha256(uint[] h, byte[] buffer, int bufferLength, ulong totalLength, bool finished)
    {
        _h = h;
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

    /// <summary>Exports the state as: <see cref="Version"/> byte, 8 h-words (big-endian), the 8-byte total byte count
    /// (big-endian), then the 0..63 pending block bytes. At most 41 + 63 = 104 bytes.</summary>
    public byte[] Export()
    {
        var result = new byte[HeaderSize + _bufferLength];
        var span = result.AsSpan();
        span[0] = Version;
        var offset = 1;
        for (var i = 0; i < 8; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), _h[i]);
            offset += 4;
        }

        BinaryPrimitives.WriteUInt64BigEndian(span.Slice(offset, 8), _totalLength);
        offset += 8;
        _buffer.AsSpan(0, _bufferLength).CopyTo(span[offset..]);
        return result;
    }

    public static IncrementalSha256 Import(ReadOnlySpan<byte> state)
    {
        if (state.Length < HeaderSize || state.Length > HeaderSize + BlockSize - 1)
        {
            throw new ArgumentException("Invalid SHA-256 state length.", nameof(state));
        }

        if (state[0] != Version)
        {
            throw new ArgumentException("Unsupported SHA-256 state version.", nameof(state));
        }

        var h = new uint[8];
        var offset = 1;
        for (var i = 0; i < 8; i++)
        {
            h[i] = BinaryPrimitives.ReadUInt32BigEndian(state.Slice(offset, 4));
            offset += 4;
        }

        var totalLength = BinaryPrimitives.ReadUInt64BigEndian(state.Slice(offset, 8));
        offset += 8;
        var pending = state[offset..];
        var buffer = new byte[BlockSize];
        pending.CopyTo(buffer);
        return new IncrementalSha256(h, buffer, pending.Length, totalLength, finished: false);
    }

    /// <summary>Pads and processes the final block(s), returns the 32-byte digest, and leaves the instance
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
        BinaryPrimitives.WriteUInt64BigEndian(lengthBytes, bitLength);
        AppendCore(lengthBytes);

        var digest = new byte[DigestSize];
        for (var i = 0; i < 8; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(digest.AsSpan(i * 4, 4), _h[i]);
        }

        _finished = true;
        return digest;
    }

    public IncrementalSha256 Clone() => new((uint[])_h.Clone(), _buffer, _bufferLength, _totalLength, _finished);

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
        Span<uint> w = stackalloc uint[64];
        for (var i = 0; i < 16; i++)
        {
            w[i] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i * 4, 4));
        }

        for (var i = 16; i < 64; i++)
        {
            var s0 = BitOperations.RotateRight(w[i - 15], 7) ^ BitOperations.RotateRight(w[i - 15], 18) ^ (w[i - 15] >> 3);
            var s1 = BitOperations.RotateRight(w[i - 2], 17) ^ BitOperations.RotateRight(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }

        var a = _h[0];
        var b = _h[1];
        var c = _h[2];
        var d = _h[3];
        var e = _h[4];
        var f = _h[5];
        var g = _h[6];
        var hh = _h[7];

        for (var i = 0; i < 64; i++)
        {
            var s1 = BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25);
            var ch = (e & f) ^ (~e & g);
            var temp1 = hh + s1 + ch + K[i] + w[i];
            var s0 = BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22);
            var maj = (a & b) ^ (a & c) ^ (b & c);
            var temp2 = s0 + maj;

            hh = g;
            g = f;
            f = e;
            e = d + temp1;
            d = c;
            c = b;
            b = a;
            a = temp1 + temp2;
        }

        _h[0] += a;
        _h[1] += b;
        _h[2] += c;
        _h[3] += d;
        _h[4] += e;
        _h[5] += f;
        _h[6] += g;
        _h[7] += hh;
    }
}
