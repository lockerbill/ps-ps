using FluentAssertions;
using Psps.Core.Paths;
using Psps.Core.Services.S3Listing;

namespace Psps.Core.Tests.Services;

/// <summary>Covers <see cref="S3KeyLister"/>, the prefix/delimiter folding behind
/// `ListObjects`/`ListObjectsV2` (FS §14.1). The index is seeded through the real upload and folder paths so
/// the node/blob rows look exactly like a live install's.</summary>
public sealed class S3KeyListerTests : IAsyncLifetime
{
    private readonly ServiceTestHarness _harness = new();

    private S3KeyLister Lister => new(_harness.Index, _harness.Index);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _harness.AddPartition("p1");

        foreach (var path in (string[])
                 [
                     "/photos/2024/a.jpg",
                     "/photos/2024/b.jpg",
                     "/photos/2025-notes.txt",
                     "/photos/2025/c.jpg",
                     "/photos/2025/sub/d.jpg",
                     "/photos/README",
                 ])
        {
            await TestSupport.UploadAsync(_harness, path, "hello"u8.ToArray()).ConfigureAwait(false);
        }

        await _harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/photos/empty"), Ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        _harness.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task No_delimiter_with_folder_markers_interleaves_folders_in_key_order()
    {
        var result = await Lister.ListAsync(Request(includeFolderMarkers: true), Ct);

        result.Objects.Select(o => o.Key).Should().Equal(
            "2024/",
            "2024/a.jpg",
            "2024/b.jpg",
            "2025-notes.txt",
            "2025/",
            "2025/c.jpg",
            "2025/sub/",
            "2025/sub/d.jpg",
            "README",
            "empty/");
        result.CommonPrefixes.Should().BeEmpty();
        result.IsTruncated.Should().BeFalse();
        result.NextStartAfterKey.Should().BeNull();
    }

    [Fact]
    public async Task No_delimiter_without_folder_markers_lists_files_only()
    {
        var result = await Lister.ListAsync(Request(), Ct);

        result.Objects.Select(o => o.Key).Should().Equal(
            "2024/a.jpg", "2024/b.jpg", "2025-notes.txt", "2025/c.jpg", "2025/sub/d.jpg", "README");
        result.CommonPrefixes.Should().BeEmpty();
    }

    [Fact]
    public async Task Folder_markers_carry_no_blob_and_no_size()
    {
        var result = await Lister.ListAsync(Request(includeFolderMarkers: true), Ct);

        var marker = result.Objects.Single(o => o.Key == "empty/");
        marker.Blob.Should().BeNull();
        marker.Node.Size.Should().Be(0);
    }

    [Fact]
    public async Task File_entries_carry_their_blob_resolved_in_one_batch()
    {
        var before = _harness.Index.BlobGetByIdsCallCount;

        var result = await Lister.ListAsync(Request(), Ct);

        _harness.Index.BlobGetByIdsCallCount.Should().Be(before + 1);
        result.Objects.Should().OnlyContain(o => o.Blob != null);
        result.Objects.Should().OnlyContain(o => o.Blob!.Size == 5);
        result.Objects.Should().OnlyContain(o => o.Blob!.ETag.Length > 0);
    }

    [Fact]
    public async Task Delimiter_folds_every_folder_into_a_common_prefix()
    {
        var result = await Lister.ListAsync(Request(delimiter: "/"), Ct);

        result.Objects.Select(o => o.Key).Should().Equal("2025-notes.txt", "README");

        // An empty folder still shows up as a common prefix (FS §14.1).
        result.CommonPrefixes.Should().Equal("2024/", "2025/", "empty/");
        result.IsTruncated.Should().BeFalse();
    }

    [Fact]
    public async Task A_prefix_inside_a_folder_lists_that_folders_own_level()
    {
        var result = await Lister.ListAsync(Request(prefix: "2025/", delimiter: "/"), Ct);

        result.Objects.Select(o => o.Key).Should().Equal("2025/c.jpg");
        result.CommonPrefixes.Should().Equal("2025/sub/");
    }

    [Fact]
    public async Task A_partial_segment_prefix_folds_on_the_first_delimiter_after_it()
    {
        var result = await Lister.ListAsync(Request(prefix: "20", delimiter: "/"), Ct);

        result.Objects.Select(o => o.Key).Should().Equal("2025-notes.txt");
        result.CommonPrefixes.Should().Equal("2024/", "2025/");
    }

    [Fact]
    public async Task Truncation_reports_the_last_emitted_key_and_paging_covers_everything_once()
    {
        var request = Request(delimiter: "/", maxKeys: 2);

        var first = await Lister.ListAsync(request, Ct);

        first.CommonPrefixes.Should().Equal("2024/");
        first.Objects.Select(o => o.Key).Should().Equal("2025-notes.txt");
        first.IsTruncated.Should().BeTrue();
        first.NextStartAfterKey.Should().Be("2025-notes.txt");

        var second = await Lister.ListAsync(request with { StartAfterKey = first.NextStartAfterKey }, Ct);

        second.CommonPrefixes.Should().Equal("2025/");
        second.Objects.Select(o => o.Key).Should().Equal("README");
        second.IsTruncated.Should().BeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_paged_walk_equals_the_unpaged_listing(int maxKeys)
    {
        var unpaged = await Lister.ListAsync(Request(delimiter: "/"), Ct);

        var walked = await WalkAsync(Request(delimiter: "/", maxKeys: maxKeys));

        walked.Objects.Should().Equal(unpaged.Objects.Select(o => o.Key));
        walked.Prefixes.Should().Equal(unpaged.CommonPrefixes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_paged_walk_with_folder_markers_equals_the_unpaged_listing(int maxKeys)
    {
        var unpaged = await Lister.ListAsync(Request(includeFolderMarkers: true), Ct);

        var walked = await WalkAsync(Request(includeFolderMarkers: true, maxKeys: maxKeys));

        walked.Objects.Should().Equal(unpaged.Objects.Select(o => o.Key));
        walked.Prefixes.Should().BeEmpty();
    }

    [Fact]
    public async Task Start_after_a_common_prefix_skips_the_whole_folded_subtree()
    {
        var result = await Lister.ListAsync(Request(delimiter: "/", startAfterKey: "2025/"), Ct);

        result.Objects.Select(o => o.Key).Should().Equal("README");
        result.CommonPrefixes.Should().Equal("empty/");
    }

    [Fact]
    public async Task A_non_slash_delimiter_folds_on_key_text_only()
    {
        var result = await Lister.ListAsync(Request(delimiter: "-"), Ct);

        result.CommonPrefixes.Should().Equal("2025-");
        result.Objects.Select(o => o.Key).Should().Equal(
            "2024/a.jpg", "2024/b.jpg", "2025/c.jpg", "2025/sub/d.jpg", "README");
    }

    [Fact]
    public async Task A_max_keys_of_zero_lists_nothing_and_is_not_truncated()
    {
        var result = await Lister.ListAsync(Request(maxKeys: 0), Ct);

        result.Objects.Should().BeEmpty();
        result.CommonPrefixes.Should().BeEmpty();
        result.IsTruncated.Should().BeFalse();
    }

    [Fact]
    public async Task A_prefix_that_matches_nothing_lists_nothing()
    {
        var result = await Lister.ListAsync(Request(prefix: "zzz", delimiter: "/"), Ct);

        result.Objects.Should().BeEmpty();
        result.CommonPrefixes.Should().BeEmpty();
        result.IsTruncated.Should().BeFalse();
    }

    [Fact]
    public async Task An_unknown_bucket_lists_nothing()
    {
        var result = await Lister.ListAsync(Request() with { Bucket = "missing" }, Ct);

        result.Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task A_folded_subtree_costs_one_restart_not_one_query_per_row()
    {
        var before = _harness.Index.RangeQueryCount;

        await Lister.ListAsync(Request(delimiter: "/"), Ct);

        // Two streams (files, folders), one initial fetch plus one restart per emitted common prefix, and a
        // final empty probe on each: well under one query per underlying row.
        (_harness.Index.RangeQueryCount - before).Should().BeLessThan(12);
    }

    [Theory]
    [InlineData("a/", "a0")]
    [InlineData("a", "b")]
    [InlineData("é", "ê")]
    [InlineData("2025-", "2025.")]
    [InlineData("\ud7ff", "\ue000")] // the surrogate block holds no scalar value, so it is stepped over
    public void NextPrefix_increments_the_last_rune(string input, string expected) =>
        S3KeyLister.NextPrefix(input).Should().Be(expected);

    [Theory]
    [InlineData("\U0010FFFF")]
    [InlineData("")]
    public void NextPrefix_is_null_when_nothing_can_follow(string input) =>
        S3KeyLister.NextPrefix(input).Should().BeNull();

    private static S3ListRequest Request(
        string prefix = "",
        string? delimiter = null,
        string? startAfterKey = null,
        int maxKeys = 1000,
        bool includeFolderMarkers = false) =>
        new("photos", prefix, delimiter, startAfterKey, maxKeys, includeFolderMarkers);

    private async Task<(List<string> Objects, List<string> Prefixes)> WalkAsync(S3ListRequest request)
    {
        var objects = new List<string>();
        var prefixes = new List<string>();
        var start = request.StartAfterKey;

        for (var page = 0; page < 100; page++)
        {
            var result = await Lister.ListAsync(request with { StartAfterKey = start }, Ct);
            objects.AddRange(result.Objects.Select(o => o.Key));
            prefixes.AddRange(result.CommonPrefixes);

            if (!result.IsTruncated)
            {
                return (objects, prefixes);
            }

            result.NextStartAfterKey.Should().NotBeNull();
            start = result.NextStartAfterKey;
        }

        throw new InvalidOperationException("Paging did not terminate.");
    }
}
