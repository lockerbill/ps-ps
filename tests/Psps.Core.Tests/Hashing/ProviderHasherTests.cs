using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;

namespace Psps.Core.Tests.Hashing;

/// <summary>The scrub's one-pass hasher (DS §7.6, §8.7): given the kind a partition's provider speaks, it
/// computes that provider's hash over a stream and formats it the way the provider reports it — so a full
/// scrub can compare what it read with what <c>StatAsync</c> says, and refresh
/// <c>blobs.provider_hash</c>.</summary>
public sealed class ProviderHasherTests
{
    private static readonly byte[] Payload = [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 7))];

    [Fact]
    public void Md5_is_lower_case_hex()
    {
        Compute(ProviderHashKinds.Md5).Should().Be(Convert.ToHexStringLower(MD5.HashData(Payload)));
    }

    [Fact]
    public void Sha256_is_lower_case_hex()
    {
        Compute(ProviderHashKinds.Sha256).Should().Be(Convert.ToHexStringLower(SHA256.HashData(Payload)));
    }

    [Fact]
    public void QuickXor_is_base64()
    {
        var quickXor = new QuickXorHash();
        quickXor.Append(Payload);

        Compute(ProviderHashKinds.QuickXor).Should().Be(quickXor.FinishBase64());
    }

    [Fact]
    public void Dropbox_is_lower_case_hex()
    {
        var dropbox = new DropboxContentHash();
        dropbox.Append(Payload);

        Compute(ProviderHashKinds.Dropbox).Should().Be(dropbox.FinishHex());
    }

    /// <summary>An S3 composite ETag is the MD5 of the per-PART MD5s, so it depends on boundaries a reader of
    /// the finished object cannot see. Refusing loudly is the only honest answer: silently computing a plain
    /// MD5 instead would make every multipart object look corrupt.</summary>
    [Fact]
    public void A_composite_etag_cannot_be_computed_from_a_stream()
    {
        var build = () => new ProviderHasher(ProviderHashKinds.CompositeETag);

        build.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void An_unknown_kind_is_refused()
    {
        var build = () => new ProviderHasher("crc32c");

        build.Should().Throw<NotSupportedException>();
    }

    [Theory]
    [InlineData(AdapterCapabilities.ProviderMd5, ProviderHashKinds.Md5)]
    [InlineData(AdapterCapabilities.ProviderSha256, ProviderHashKinds.Sha256)]
    [InlineData(AdapterCapabilities.ProviderQuickXor, ProviderHashKinds.QuickXor)]
    [InlineData(AdapterCapabilities.ProviderDropboxHash, ProviderHashKinds.Dropbox)]
    public void ForCapabilities_names_the_hash_the_provider_speaks(AdapterCapabilities caps, string expected)
    {
        ProviderHashKinds.ForCapabilities(caps | AdapterCapabilities.RangeRead).Should().Be(expected);
    }

    [Fact]
    public void ForCapabilities_is_null_when_the_provider_exposes_no_hash()
    {
        ProviderHashKinds.ForCapabilities(AdapterCapabilities.ServerSideMove | AdapterCapabilities.RangeRead)
            .Should().BeNull();
    }

    [Fact]
    public void Appending_in_pieces_matches_one_shot()
    {
        var hasher = new ProviderHasher(ProviderHashKinds.QuickXor);
        hasher.Append(Payload.AsSpan(0, 999));
        hasher.Append(Payload.AsSpan(999));

        hasher.Finish().Should().Be(Compute(ProviderHashKinds.QuickXor));
    }

    private static string Compute(string kind)
    {
        var hasher = new ProviderHasher(kind);
        hasher.Append(Payload);
        return hasher.Finish();
    }
}
