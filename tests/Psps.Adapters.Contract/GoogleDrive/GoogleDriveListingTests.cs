using System.Globalization;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>Listing (DS §7.3): a folder's children paged with <c>pageSize=1000</c> and a
/// <c>nextPageToken</c>, sorted ORDINAL in memory, duplicates collapsed to the oldest, and — when the caller
/// asked for it — each subfolder walked depth-first.</summary>
public sealed class GoogleDriveListingTests
{
    private const string RootId = GoogleDriveTestClient.RootFolderId;

    private static readonly DateTimeOffset Epoch = DateTimeOffset.Parse("2024-02-02T00:00:00Z", CultureInfo.InvariantCulture);

    /// <summary>Drive's <c>orderBy=name</c> is a locale-aware collation that puts <c>B</c> before <c>a</c>.
    /// Every other adapter and every caller in Core compares provider paths ordinally, and a listing that
    /// disagreed would make a rescan report phantom moves — so the sort is done here, not asked of
    /// Drive.</summary>
    [Fact]
    public async Task A_folder_of_twelve_hundred_children_is_paged_and_sorted_ordinal()
    {
        var files = new List<string>();
        for (var i = 0; i < 1198; i++)
        {
            files.Add(GoogleDriveTestClient.FileJson($"id-{i}", $"f{i.ToString("D4", CultureInfo.InvariantCulture)}", size: i));
        }

        files.Add(GoogleDriveTestClient.FileJson("id-upper", "Zeta", GoogleDriveLimits.FolderMime));
        files.Add(GoogleDriveTestClient.FileJson("id-lower", "alpha", GoogleDriveLimits.FolderMime));

        // Scrambled on the wire: nothing may depend on the order Drive happened to answer in.
        var shuffled = files.OrderBy(_ => Random.Shared.Next(), Comparer<int>.Default).ToList();

        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.ListChildrenOf(RootId), _ => Scripted.Json(GoogleDriveTestClient.FileListJson(shuffled.Take(1000), "page-2")));
        handler.On(GoogleDriveTestClient.ListChildrenOf(RootId), _ => Scripted.Json(GoogleDriveTestClient.FileListJson(shuffled.Skip(1000))));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        entries.Should().HaveCount(1200);
        entries.Select(e => e.Path.Name).Should().BeInAscendingOrder(StringComparer.Ordinal);
        entries[0].Path.Name.Should().Be("Zeta", "'Z' sorts before 'a' ordinally");
        entries[1].Path.Name.Should().Be("alpha");

        entries.Where(e => e.IsFolder).Select(e => e.Path.Name).Should().Equal("Zeta", "alpha");
        entries.Single(e => e.Path.Name == "f0007").Size.Should().Be(7);

        var pages = ChildListings(handler);
        pages.Should().HaveCount(2);
        pages[0].QueryValue("pageToken").Should().BeNull("the first page asks for no token");
        pages[1].QueryValue("pageToken").Should().Be("page-2", "the second page continues where the first stopped");
    }

    /// <summary>The listing asks for exactly the fields an <see cref="ObjectInfo"/> is built from. On Drive
    /// that is not cosmetic: the default response for a file is dozens of properties including permissions
    /// and thumbnail links, and asking for them costs latency on every page.</summary>
    [Fact]
    public async Task The_listing_query_is_minimal_and_excludes_trashed_items()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.ListChildrenOf(RootId), _ => Scripted.Json(GoogleDriveTestClient.FileListJson([])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        (await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync()).Should().BeEmpty();

        var request = ChildListings(handler).Should().ContainSingle().Which;

        request.QueryValue("q").Should().Be($"'{RootId}' in parents and trashed = false");
        request.QueryValue("fields").Should()
            .Be("nextPageToken,files(id,name,mimeType,size,modifiedTime,md5Checksum,sha256Checksum,createdTime)");
        request.QueryValue("pageSize").Should().Be("1000");
        request.QueryValue("orderBy").Should().Be("createdTime");
    }

    /// <summary>Drive allows two children of one folder to share a name; ps-ps' tree does not. The oldest is
    /// the entry and the rest are silently skipped — NOT deleted: the list of code paths allowed to delete a
    /// provider object is closed (FS §7), and a rescan is where a duplicate is reported as an import
    /// conflict.</summary>
    [Fact]
    public async Task Duplicate_names_collapse_to_the_oldest()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.ListChildrenOf(RootId), _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
        [
            GoogleDriveTestClient.FileJson("id-newer", "dup.bin", size: 20, created: Epoch.AddDays(2)),
            GoogleDriveTestClient.FileJson("id-oldest", "dup.bin", size: 10, created: Epoch),
            GoogleDriveTestClient.FileJson("id-middle", "dup.bin", size: 15, created: Epoch.AddDays(1)),
        ])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        var only = entries.Should().ContainSingle().Which;
        only.Size.Should().Be(10);
        GoogleDriveRefs.FromRef(only.Ref).Should().Be("id-oldest");

        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Should().BeEmpty("listing never deletes anything");
    }

    /// <summary>Depth-first, with the full provider path on every entry: a folder is yielded and then
    /// immediately walked, so a caller streaming the result sees a subtree in one piece.</summary>
    [Fact]
    public async Task A_recursive_listing_walks_subfolders_depth_first_with_full_paths()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.ListChildrenOf(RootId), _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
        [
            GoogleDriveTestClient.FileJson("id-sub", "sub", GoogleDriveLimits.FolderMime),
            GoogleDriveTestClient.FileJson("id-a", "a.txt", size: 1),
            GoogleDriveTestClient.FileJson("id-z", "z.txt", size: 3),
        ])));
        handler.On(GoogleDriveTestClient.ListChildrenOf("id-sub"), _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
        [
            GoogleDriveTestClient.FileJson("id-deep", "deep", GoogleDriveLimits.FolderMime),
            GoogleDriveTestClient.FileJson("id-b", "b.txt", size: 2),
        ])));
        handler.On(GoogleDriveTestClient.ListChildrenOf("id-deep"), _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
        [
            GoogleDriveTestClient.FileJson("id-c", "c.txt", size: 4),
        ])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: true, CancellationToken.None).ToListAsync();

        entries.Select(e => e.Path.Value).Should()
            .Equal("a.txt", "sub", "sub/b.txt", "sub/deep", "sub/deep/c.txt", "z.txt");
        entries.Where(e => e.IsFolder).Select(e => e.Path.Value).Should().Equal("sub", "sub/deep");
    }

    [Fact]
    public async Task A_non_recursive_listing_never_looks_inside_a_subfolder()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.ListChildrenOf(RootId), _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
        [
            GoogleDriveTestClient.FileJson("id-sub", "sub", GoogleDriveLimits.FolderMime),
            GoogleDriveTestClient.FileJson("id-a", "a.txt", size: 1),
        ])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        entries.Select(e => e.Path.Value).Should().Equal("a.txt", "sub");
        handler.RequestsMatching(r => GoogleDriveTestClient.WasList(r) && r.QueryValue("q")!.Contains("'id-sub'", StringComparison.Ordinal))
            .Should().BeEmpty();
    }

    /// <summary>Nothing has ever been written under this prefix: an empty listing, not a failure. Core lists
    /// folders it has only just created in the index all the time.</summary>
    [Fact]
    public async Task Listing_a_folder_that_does_not_exist_yields_nothing()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.Always(GoogleDriveTestClient.ListNamedIn(RootId, "nope"), _ => Scripted.Json(GoogleDriveTestClient.FileListJson([])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Parse("nope"), recursive: true, CancellationToken.None).ToListAsync();

        entries.Should().BeEmpty();
        handler.RequestsMatching(GoogleDriveTestClient.WasCreate).Should().BeEmpty("a listing never creates a folder");
    }

    /// <summary>The "everything in this folder" listings, as opposed to the by-name lookups the folder cache
    /// makes on the way in.</summary>
    private static IReadOnlyList<RecordedRequest> ChildListings(ScriptedHandler handler) =>
        handler.RequestsMatching(request =>
            GoogleDriveTestClient.WasList(request)
            && request.QueryValue("q") is { } query
            && query.EndsWith("in parents and trashed = false", StringComparison.Ordinal));
}

internal static class AsyncEnumerableExtensions
{
    public static async Task<List<T>> ToListAsync<T>(this IAsyncEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var items = new List<T>();
        await foreach (var item in source.ConfigureAwait(false))
        {
            items.Add(item);
        }

        return items;
    }
}
