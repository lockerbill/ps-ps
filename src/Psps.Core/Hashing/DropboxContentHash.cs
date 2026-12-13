using System.Buffers.Binary;

namespace Psps.Core.Hashing;

/// <summary>Dropbox's <c>content_hash</c> (DS §7.6): split the message into 4 MiB blocks, SHA-256 each block,
/// concatenate those digests, and SHA-256 the concatenation. A file shorter than one block still has one
/// block; an EMPTY file has none at all, so its hash is SHA-256 of nothing — which is what Dropbox's own
/// reference implementation produces and what its API returns for a zero-byte file.
///
/// <para>Built on <see cref="IncrementalSha256"/> rather than <c>System.Security.Cryptography</c> so the
/// whole thing can be exported mid-block and resumed (DS §6.2): the scrub hashes a multi-gigabyte object as
/// it streams past and must never hold a block in memory. Not thread-safe: a single instance must not be
/// used from more than one thread at a time.</para></summary>
public sealed class DropboxContentHash
{
    public const int BlockSize = 4 * 1024 * 1024;

    private const byte Version = 0x01;

    /// <summary>The digests of the blocks already closed, folded in as they were closed — never a list of
    /// digests, which would grow with the file.</summary>
    private readonly IncrementalSha256 _outer;

    private IncrementalSha256 _block;
    private int _blockBytes;
    private bool _finished;

    public DropboxContentHash()
        : this(new IncrementalSha256(), new IncrementalSha256(), 0)
    {
    }

    private DropboxContentHash(IncrementalSha256 outer, IncrementalSha256 block, int blockBytes)
    {
        _outer = outer;
        _block = block;
        _blockBytes = blockBytes;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (_finished)
        {
            throw new InvalidOperationException("The hash has already been finished.");
        }

        while (!data.IsEmpty)
        {
            var take = Math.Min(BlockSize - _blockBytes, data.Length);
            _block.Append(data[..take]);
            _blockBytes += take;
            data = data[take..];

            if (_blockBytes == BlockSize)
            {
                CloseBlock();
            }
        }
    }

    /// <summary>The hash as Dropbox reports it: lower-case hex of the outer SHA-256.</summary>
    public string FinishHex()
    {
        if (_finished)
        {
            throw new InvalidOperationException("The hash has already been finished.");
        }

        // A partial block at the end is a block. Zero bytes is NOT: an empty file has no blocks.
        if (_blockBytes > 0)
        {
            CloseBlock();
        }

        _finished = true;
        return Convert.ToHexStringLower(_outer.Finish());
    }

    /// <summary>Exports as: <see cref="Version"/>, 1-byte outer-state length + the outer state, 1-byte
    /// block-state length + the block state, then the 4-byte (big-endian) count of bytes in the open
    /// block.</summary>
    public byte[] Export()
    {
        var outerState = _outer.Export();
        var blockState = _block.Export();

        if (outerState.Length > byte.MaxValue || blockState.Length > byte.MaxValue)
        {
            throw new InvalidOperationException("Hash sub-state exceeds the exportable length.");
        }

        var result = new byte[1 + 1 + outerState.Length + 1 + blockState.Length + 4];
        var span = result.AsSpan();
        span[0] = Version;
        var offset = 1;

        span[offset++] = (byte)outerState.Length;
        outerState.CopyTo(span[offset..]);
        offset += outerState.Length;

        span[offset++] = (byte)blockState.Length;
        blockState.CopyTo(span[offset..]);
        offset += blockState.Length;

        BinaryPrimitives.WriteInt32BigEndian(span.Slice(offset, 4), _blockBytes);
        return result;
    }

    public static DropboxContentHash Import(ReadOnlySpan<byte> state)
    {
        if (state.Length < 1 || state[0] != Version)
        {
            throw new ArgumentException("Unsupported Dropbox content hash state.", nameof(state));
        }

        var offset = 1;
        var outer = ReadSubState(state, ref offset);
        var block = ReadSubState(state, ref offset);

        if (offset + 4 != state.Length)
        {
            throw new ArgumentException("Truncated Dropbox content hash state.", nameof(state));
        }

        var blockBytes = BinaryPrimitives.ReadInt32BigEndian(state.Slice(offset, 4));
        if (blockBytes is < 0 or >= BlockSize)
        {
            throw new ArgumentException("Invalid Dropbox content hash block offset.", nameof(state));
        }

        return new DropboxContentHash(outer, block, blockBytes);
    }

    private static IncrementalSha256 ReadSubState(ReadOnlySpan<byte> state, ref int offset)
    {
        if (offset + 1 > state.Length)
        {
            throw new ArgumentException("Truncated Dropbox content hash state.", nameof(state));
        }

        var length = state[offset++];
        if (offset + length > state.Length)
        {
            throw new ArgumentException("Truncated Dropbox content hash state.", nameof(state));
        }

        var sub = IncrementalSha256.Import(state.Slice(offset, length));
        offset += length;
        return sub;
    }

    private void CloseBlock()
    {
        _outer.Append(_block.Finish());
        _block = new IncrementalSha256();
        _blockBytes = 0;
    }
}
