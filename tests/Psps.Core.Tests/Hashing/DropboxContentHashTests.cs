using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Hashing;

namespace Psps.Core.Tests.Hashing;

/// <summary>Dropbox's <c>content_hash</c> (DS §7.6): SHA-256 of the concatenated SHA-256 digests of the
/// file's 4 MiB blocks. The oracle here is <see cref="SHA256"/> itself, spelled out block by block the way
/// Dropbox's own published reference does — so what is under test is the block splitting and the incremental
/// state, not SHA-256.</summary>
public sealed class DropboxContentHashTests
{
    private const int BlockSize = 4 * 1024 * 1024;

    [Fact]
    public void A_message_shorter_than_one_block_is_the_hash_of_its_single_block_digest()
    {
        var data = Data(1000, seed: 1);

        Compute(data).Should().Be(Expected(data));
    }

    [Fact]
    public void Exactly_one_block_is_still_one_block()
    {
        var data = Data(BlockSize, seed: 2);

        Compute(data).Should().Be(Expected(data));
    }

    [Fact]
    public void One_byte_past_a_block_boundary_starts_a_second_block()
    {
        var data = Data(BlockSize + 1, seed: 3);

        var expected = Convert.ToHexStringLower(SHA256.HashData(
        [
            .. SHA256.HashData(data.AsSpan(0, BlockSize)),
            .. SHA256.HashData(data.AsSpan(BlockSize)),
        ]));

        Compute(data).Should().Be(expected);
    }

    /// <summary>An empty file has no blocks at all, so the outer hash is taken over nothing — which is what
    /// Dropbox's reference implementation does, and is NOT the same as hashing one empty block.</summary>
    [Fact]
    public void An_empty_message_hashes_the_empty_concatenation()
    {
        Compute([]).Should().Be(Convert.ToHexStringLower(SHA256.HashData([])));
        Compute([]).Should().NotBe(Convert.ToHexStringLower(SHA256.HashData(SHA256.HashData([]))));
    }

    [Fact]
    public void Three_blocks_fed_in_irregular_chunks_match_a_single_pass()
    {
        var data = Data((9 * 1024 * 1024) + 7, seed: 4);

        var hash = new DropboxContentHash();
        var offset = 0;
        var chunk = 1;
        while (offset < data.Length)
        {
            var take = Math.Min(chunk, data.Length - offset);
            hash.Append(data.AsSpan(offset, take));
            offset += take;

            // 1, 3, 9, 27 … so the appends cross both block boundaries at awkward offsets.
            chunk = Math.Min(chunk * 3, 5 * 1024 * 1024);
        }

        hash.FinishHex().Should().Be(Expected(data));
    }

    [Fact]
    public void Export_and_Import_at_a_non_boundary_offset_match_a_single_pass()
    {
        var data = Data((5 * 1024 * 1024) + 123, seed: 5);
        var split = BlockSize - 17;

        var first = new DropboxContentHash();
        first.Append(data.AsSpan(0, split));
        var resumed = DropboxContentHash.Import(first.Export());
        resumed.Append(data.AsSpan(split));

        resumed.FinishHex().Should().Be(Expected(data));
    }

    [Fact]
    public void Export_and_Import_exactly_on_a_block_boundary_match_a_single_pass()
    {
        var data = Data(2 * BlockSize, seed: 6);

        var first = new DropboxContentHash();
        first.Append(data.AsSpan(0, BlockSize));
        var resumed = DropboxContentHash.Import(first.Export());
        resumed.Append(data.AsSpan(BlockSize));

        resumed.FinishHex().Should().Be(Expected(data));
    }

    [Fact]
    public void A_finished_hash_refuses_further_appends()
    {
        var hash = new DropboxContentHash();
        hash.FinishHex();

        var append = () => hash.Append(new byte[] { 1 });

        append.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Import_refuses_a_state_that_is_not_one_of_ours()
    {
        var import = () => DropboxContentHash.Import(new byte[] { 0xFF, 0x00 });

        import.Should().Throw<ArgumentException>();
    }

    private static string Compute(byte[] data)
    {
        var hash = new DropboxContentHash();
        hash.Append(data);
        return hash.FinishHex();
    }

    /// <summary>Dropbox's published algorithm, spelled out: split into 4 MiB blocks, SHA-256 each one,
    /// concatenate the digests, SHA-256 that.</summary>
    private static string Expected(byte[] data)
    {
        var digests = new List<byte>();
        for (var offset = 0; offset < data.Length; offset += BlockSize)
        {
            digests.AddRange(SHA256.HashData(data.AsSpan(offset, Math.Min(BlockSize, data.Length - offset))));
        }

        return Convert.ToHexStringLower(SHA256.HashData(digests.ToArray()));
    }

    private static byte[] Data(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }
}
