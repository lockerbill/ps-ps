using FluentAssertions;
using Psps.Core.Paths;
using Psps.Core.Services.S3Listing;

namespace Psps.Core.Tests.Services;

/// <summary>The case where a folder's S3 key order and its node path order disagree: a folder marker's key is
/// the path plus '/', so a sibling whose name extends it with a character below '/' (0x2F) — here '-' (0x2D) —
/// sorts BEFORE it as a key and AFTER it as a path. Listing has to follow the key order, or the hyphenated
/// sibling is folded away and vanishes from the listing entirely.</summary>
public sealed class S3KeyListerOrderingTests : IAsyncLifetime
{
    private readonly ServiceTestHarness _harness = new();

    private S3KeyLister Lister => new(_harness.Index, _harness.Index);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _harness.AddPartition("p1");

        await TestSupport.UploadAsync(_harness, "/vol/data/inside.txt", "x"u8.ToArray()).ConfigureAwait(false);
        await TestSupport.UploadAsync(_harness, "/vol/data-2/also.txt", "x"u8.ToArray()).ConfigureAwait(false);
        await _harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/data-2/deep"), Ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        _harness.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_hyphenated_sibling_folder_is_listed_and_ordered_by_its_key()
    {
        var result = await Lister.ListAsync(new S3ListRequest("vol", "", "/", null, 1000, false), Ct);

        result.CommonPrefixes.Should().Equal("data-2/", "data/");
        result.Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task Folder_markers_of_hyphenated_siblings_stay_in_key_order()
    {
        var result = await Lister.ListAsync(new S3ListRequest("vol", "", null, null, 1000, true), Ct);

        result.Objects.Select(o => o.Key).Should().Equal(
            "data-2/",
            "data-2/also.txt",
            "data-2/deep/",
            "data/",
            "data/inside.txt");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Paging_over_the_disagreeing_order_still_covers_everything_once(int maxKeys)
    {
        var prefixes = new List<string>();
        string? start = null;

        for (var page = 0; page < 20; page++)
        {
            var result = await Lister.ListAsync(new S3ListRequest("vol", "", "/", start, maxKeys, false), Ct);
            prefixes.AddRange(result.CommonPrefixes);

            if (!result.IsTruncated)
            {
                prefixes.Should().Equal("data-2/", "data/");
                return;
            }

            start = result.NextStartAfterKey;
        }

        throw new InvalidOperationException("Paging did not terminate.");
    }
}
