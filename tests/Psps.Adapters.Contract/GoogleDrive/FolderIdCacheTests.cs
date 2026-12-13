using System.Net;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>The provider-path → folder-id cache (DS §7.3). Drive has no paths, so every level of
/// <c>a/b/c</c> costs a <c>files.list</c>; a partition that did not cache would spend most of its quota
/// walking folders, and one that did not serialise creation would let a burst of uploads create the same
/// folder many times over.</summary>
public sealed class FolderIdCacheTests
{
    private const string BaseFolderId = "fldr-my-drive";

    private static int Lists(ScriptedHandler handler) =>
        handler.RequestsMatching(GoogleDriveTestClient.WasList).Count;

    private static int Creates(ScriptedHandler handler) =>
        handler.RequestsMatching(GoogleDriveTestClient.WasCreate).Count;

    /// <summary>Three segments, three lookups — and then none at all. The partition root is resolved first
    /// and on its own, because it is a level like any other: <c>ps-ps</c> costs the fourth lookup that
    /// <c>a/b/c</c> does not.</summary>
    [Fact]
    public async Task Resolving_a_path_costs_one_lookup_per_level_and_then_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.WithFolder(BaseFolderId, GoogleDriveTestClient.RootName, "fldr-psps");
        handler.WithFolder("fldr-psps", "a", "fldr-a");
        handler.WithFolder("fldr-a", "b", "fldr-b");
        handler.WithFolder("fldr-b", "c", "fldr-c");

        var folders = GoogleDriveTestClient.Folders(handler, BaseFolderId);

        (await folders.ResolveAsync(ProviderPath.Root, createMissing: false, CancellationToken.None)).Should().Be("fldr-psps");
        Lists(handler).Should().Be(1, "the partition root is one level");

        (await folders.ResolveAsync(ProviderPath.Parse("a/b/c"), createMissing: false, CancellationToken.None))
            .Should().Be("fldr-c");
        Lists(handler).Should().Be(4, "three more levels, one files.list each");

        (await folders.ResolveAsync(ProviderPath.Parse("a/b/c"), createMissing: false, CancellationToken.None))
            .Should().Be("fldr-c");
        Lists(handler).Should().Be(4, "the second resolution is answered from memory");
    }

    [Fact]
    public async Task A_missing_folder_resolves_to_null_when_it_may_not_be_created()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.WithFolder(BaseFolderId, GoogleDriveTestClient.RootName, "fldr-psps");
        handler.NoFolder("fldr-psps", "a", times: int.MaxValue);

        var folders = GoogleDriveTestClient.Folders(handler, BaseFolderId);

        (await folders.ResolveAsync(ProviderPath.Parse("a/b"), createMissing: false, CancellationToken.None)).Should().BeNull();
        Creates(handler).Should().Be(0);
    }

    /// <summary>The race the per-path lock exists for. Drive happily creates sixteen folders with the same
    /// name in the same parent; the adapter would then pick the oldest and fifteen uploads would be holding
    /// orphans.</summary>
    [Fact]
    public async Task Sixteen_racing_resolutions_of_one_missing_folder_create_it_once()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.WithFolder(BaseFolderId, GoogleDriveTestClient.RootName, "fldr-psps");
        handler.NoFolder("fldr-psps", "new", times: int.MaxValue);
        handler.Always(GoogleDriveTestClient.IsCreate, _ => Scripted.Json(GoogleDriveTestClient.FileJson("fldr-new", "new", GoogleDriveLimits.FolderMime)));

        var folders = GoogleDriveTestClient.Folders(handler, BaseFolderId);
        var path = ProviderPath.Parse("new");

        var ids = await Task.WhenAll(Enumerable.Range(0, 16).Select(async _ =>
            await folders.ResolveAsync(path, createMissing: true, CancellationToken.None)));

        ids.Should().AllBe("fldr-new");
        Creates(handler).Should().Be(1, "the per-path lock serialises creation");
    }

    /// <summary>Drive allows two folders with the same name in one parent. ps-ps' tree does not, so "the
    /// folder at this path" has to be defined: the oldest <c>createdTime</c> wins and the rest are left
    /// alone for a rescan to report (FS §7 — rescan never deletes).</summary>
    [Fact]
    public async Task Duplicate_folders_resolve_to_the_oldest()
    {
        var oldest = DateTimeOffset.Parse("2024-01-01T00:00:00Z", null);

        var handler = new ScriptedHandler().WithToken();
        handler.WithFolder(BaseFolderId, GoogleDriveTestClient.RootName, "fldr-psps");
        handler.On(
            GoogleDriveTestClient.ListNamedIn("fldr-psps", "b"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
            [
                GoogleDriveTestClient.FileJson("fldr-b-newest", "b", GoogleDriveLimits.FolderMime, created: oldest.AddDays(9)),
                GoogleDriveTestClient.FileJson("fldr-b-oldest", "b", GoogleDriveLimits.FolderMime, created: oldest),
                GoogleDriveTestClient.FileJson("fldr-b-middle", "b", GoogleDriveLimits.FolderMime, created: oldest.AddDays(3)),
            ])));

        var folders = GoogleDriveTestClient.Folders(handler, BaseFolderId);

        (await folders.ResolveAsync(ProviderPath.Parse("b"), createMissing: true, CancellationToken.None))
            .Should().Be("fldr-b-oldest");
        Creates(handler).Should().Be(0, "one of the duplicates already is the folder");
    }

    /// <summary>A cached id goes stale when something outside ps-ps deletes the folder. The first 404 drops
    /// the subtree and the resolution is retried once from whatever is still alive above it; a second 404 is
    /// a real one.</summary>
    [Fact]
    public async Task A_cached_id_that_answers_404_is_evicted_and_resolved_again_once()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.WithFolder(BaseFolderId, GoogleDriveTestClient.RootName, "fldr-psps", times: int.MaxValue);
        handler.WithFolder("fldr-psps", "a", "fldr-a-gone");
        handler.WithFolder("fldr-a-gone", "b", "fldr-b");

        var folders = GoogleDriveTestClient.Folders(handler, BaseFolderId);
        (await folders.ResolveAsync(ProviderPath.Parse("a/b"), createMissing: false, CancellationToken.None)).Should().Be("fldr-b");

        // "a" has been deleted behind our back: the cached id no longer answers.
        handler.On(GoogleDriveTestClient.ListNamedIn("fldr-a-gone", "c"), _ => Scripted.Error(HttpStatusCode.NotFound, "notFound"));
        handler.WithFolder("fldr-psps", "a", "fldr-a-fresh");
        handler.WithFolder("fldr-a-fresh", "c", "fldr-c");

        (await folders.ResolveAsync(ProviderPath.Parse("a/c"), createMissing: false, CancellationToken.None))
            .Should().Be("fldr-c", "the stale subtree is dropped and resolved again from the live parent");
    }

    [Fact]
    public async Task A_second_404_after_the_retry_surfaces()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.WithFolder(BaseFolderId, GoogleDriveTestClient.RootName, "fldr-psps", times: int.MaxValue);
        handler.WithFolder("fldr-psps", "a", "fldr-a", times: int.MaxValue);
        handler.Always(GoogleDriveTestClient.ListNamedIn("fldr-a", "c"), _ => Scripted.Error(HttpStatusCode.NotFound, "notFound"));

        var folders = GoogleDriveTestClient.Folders(handler, BaseFolderId);
        (await folders.ResolveAsync(ProviderPath.Parse("a"), createMissing: false, CancellationToken.None)).Should().Be("fldr-a");

        var act = async () => await folders.ResolveAsync(ProviderPath.Parse("a/c"), createMissing: false, CancellationToken.None);

        await act.Should().ThrowAsync<StorageNotFoundException>();
    }

    /// <summary>After a move or a delete the ids are still valid Drive ids, but they no longer answer to
    /// these paths — so the subtree goes, not just the entry.</summary>
    [Fact]
    public async Task Invalidate_drops_the_prefix_and_everything_under_it()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.WithFolder(BaseFolderId, GoogleDriveTestClient.RootName, "fldr-psps", times: int.MaxValue);
        handler.WithFolder("fldr-psps", "a", "fldr-a", times: int.MaxValue);
        handler.WithFolder("fldr-a", "b", "fldr-b", times: int.MaxValue);
        handler.WithFolder("fldr-psps", "z", "fldr-z", times: int.MaxValue);

        var folders = GoogleDriveTestClient.Folders(handler, BaseFolderId);
        await folders.ResolveAsync(ProviderPath.Parse("a/b"), createMissing: false, CancellationToken.None);
        await folders.ResolveAsync(ProviderPath.Parse("z"), createMissing: false, CancellationToken.None);
        var before = Lists(handler);

        folders.Invalidate(ProviderPath.Parse("a"));

        await folders.ResolveAsync(ProviderPath.Parse("z"), createMissing: false, CancellationToken.None);
        Lists(handler).Should().Be(before, "a sibling of the invalidated prefix is untouched");

        await folders.ResolveAsync(ProviderPath.Parse("a/b"), createMissing: false, CancellationToken.None);
        Lists(handler).Should().Be(before + 2, "both the prefix and the folder under it are looked up again");
    }

    /// <summary>The lookup that finds one child, whatever kind it is — what <c>StatAsync</c> runs. The same
    /// oldest-wins rule applies, and the query never sees trashed items.</summary>
    [Fact]
    public async Task FindChild_returns_the_oldest_match_and_excludes_trashed_items()
    {
        var oldest = DateTimeOffset.Parse("2024-05-05T00:00:00Z", null);

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            GoogleDriveTestClient.ListNamedIn("fldr-psps", "file.bin"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
            [
                GoogleDriveTestClient.FileJson("file-new", "file.bin", size: 2, created: oldest.AddHours(1)),
                GoogleDriveTestClient.FileJson("file-old", "file.bin", size: 1, created: oldest),
            ])));

        var folders = GoogleDriveTestClient.Folders(handler, BaseFolderId);

        var found = await folders.FindChildAsync("fldr-psps", "file.bin", CancellationToken.None);

        found.Should().NotBeNull();
        found!.Id.Should().Be("file-old");

        var query = handler.RequestsMatching(GoogleDriveTestClient.WasList).Should().ContainSingle().Which;
        query.QueryValue("q").Should().Be("'fldr-psps' in parents and name = 'file.bin' and trashed = false");
    }

    /// <summary>Drive's query language quotes names in single quotes with backslash escapes. A name with a
    /// quote in it is perfectly legal in ps-ps, and an unescaped one would either break the query or — worse
    /// — change what it matched.</summary>
    [Fact]
    public async Task A_name_with_a_quote_in_it_is_escaped_in_the_query()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(GoogleDriveTestClient.IsList, _ => Scripted.Json(GoogleDriveTestClient.FileListJson([])));

        var folders = GoogleDriveTestClient.Folders(handler, BaseFolderId);

        await folders.FindChildAsync("fldr-psps", "it's \\ here", CancellationToken.None);

        handler.RequestsMatching(GoogleDriveTestClient.WasList).Should().ContainSingle().Which
            .QueryValue("q").Should().Be(@"'fldr-psps' in parents and name = 'it\'s \\ here' and trashed = false");
    }
}
