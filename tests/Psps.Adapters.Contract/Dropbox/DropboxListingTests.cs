using System.Globalization;
using System.Net;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>Listing (DS §7.5): <c>files/list_folder</c> + <c>files/list_folder/continue</c>, sorted ordinal
/// in memory per folder, the provider's own spelling kept, and — for a recursive listing — Dropbox's OWN
/// recursion, re-rooted onto the partition and put back into the depth-first order every other adapter
/// yields.</summary>
public sealed class DropboxListingTests
{
    [Fact]
    public async Task A_folder_of_2500_entries_over_two_pages_is_listed_sorted_with_folders_flagged()
    {
        // Deliberately out of order, and spelled with capitals Dropbox keeps.
        var names = Enumerable.Range(0, 2500).Select(i => $"F{(2499 - i).ToString("D4", CultureInfo.InvariantCulture)}.bin").ToList();
        var first = names.Take(2000).Select(Entry);
        var second = names.Skip(2000).Select(Entry).Append(DropboxTestClient.FolderJson("id:SUB", "Sub", "/ps-ps/docs/Sub"));

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/list_folder", "path", "/ps-ps/docs"),
            _ => Scripted.Json(DropboxTestClient.ListJson(first, cursor: "C1", hasMore: true)));
        handler.On(
            DropboxTestClient.IsRpc("files/list_folder/continue", "cursor", "C1"),
            _ => Scripted.Json(DropboxTestClient.ListJson(second, cursor: "C2", hasMore: false)));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Parse("docs"), recursive: false, CancellationToken.None).ToListAsync();

        entries.Should().HaveCount(2501);
        entries.Select(e => e.Path.Name).Should().BeInAscendingOrder(StringComparer.Ordinal);
        entries.Should().ContainSingle(e => e.IsFolder).Which.Path.Value.Should().Be("docs/Sub");
        entries.First(e => !e.IsFolder).Path.Value.Should().Be("docs/F0000.bin", "the provider's spelling under the caller's folder");
        entries.First(e => !e.IsFolder).ProviderHashKind.Should().Be("dropbox");

        var list = handler.RequestsMatching(DropboxTestClient.WasRpc("files/list_folder")).Should().ContainSingle().Which.Body();
        list.GetProperty("recursive").GetBoolean().Should().BeFalse();
        list.GetProperty("limit").GetInt32().Should().Be(2000);
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/list_folder/continue")).Should().ContainSingle();
    }

    [Fact]
    public async Task The_providers_spelling_is_kept_and_normalised_to_nfc()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/list_folder"),
            _ => Scripted.Json(DropboxTestClient.ListJson([
                DropboxTestClient.FileJson("id:1", "Report.TXT", 1, "/ps-ps/Report.TXT"),
                DropboxTestClient.FileJson("id:2", "Café.txt", 1, "/ps-ps/Café.txt"),
            ])));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        entries.Select(e => e.Path.Value).Should().Equal("Café.txt", "Report.TXT");
    }

    /// <summary>Recursion is Dropbox's own (<c>recursive: true</c>, one flat stream of every descendant),
    /// but the result is re-rooted onto the partition and put back into depth-first, per-folder ordinal
    /// order — what every other adapter yields and what rescan expects. The listed folder itself, which a
    /// recursive listing includes, is not an entry of its own contents.</summary>
    [Fact]
    public async Task A_recursive_listing_uses_dropboxs_recursion_and_re_roots_the_paths()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/list_folder", "path", "/ps-ps/docs"),
            _ => Scripted.Json(DropboxTestClient.ListJson(
                [
                    DropboxTestClient.FolderJson("id:DOCS", "docs", "/ps-ps/docs"),
                    DropboxTestClient.FileJson("id:Z", "z.txt", 1, "/ps-ps/docs/b/z.txt"),
                    DropboxTestClient.FileJson("id:A", "a.txt", 1, "/ps-ps/docs/a.txt"),
                ],
                cursor: "C1",
                hasMore: true)));
        handler.On(
            DropboxTestClient.IsRpc("files/list_folder/continue", "cursor", "C1"),
            _ => Scripted.Json(DropboxTestClient.ListJson(
                [
                    DropboxTestClient.FolderJson("id:B", "b", "/ps-ps/docs/b"),
                    DropboxTestClient.FolderJson("id:C", "C", "/ps-ps/docs/C"),
                    DropboxTestClient.FileJson("id:Y", "y.txt", 1, "/ps-ps/docs/b/y.txt"),
                ])));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Parse("docs"), recursive: true, CancellationToken.None).ToListAsync();

        entries.Select(e => e.Path.Value).Should().Equal(
            "docs/C",
            "docs/a.txt",
            "docs/b",
            "docs/b/y.txt",
            "docs/b/z.txt");
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/list_folder")).Single().Body()
            .GetProperty("recursive").GetBoolean().Should().BeTrue();
    }

    /// <summary>Only the LAST component of <c>path_display</c> is promised the stored casing. An ancestor
    /// spelled differently in a descendant's <c>path_display</c> must not fork the tree: the ancestor's own
    /// entry is what says how it is spelled.</summary>
    [Fact]
    public async Task A_recursive_listing_takes_each_ancestors_spelling_from_its_own_entry()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/list_folder"),
            _ => Scripted.Json(DropboxTestClient.ListJson(
            [
                DropboxTestClient.FolderJson("id:D", "Docs", "/ps-ps/Docs"),
                DropboxTestClient.FileJson("id:1", "Report.txt", 1, "/ps-ps/docs/Report.txt"),
            ])));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: true, CancellationToken.None).ToListAsync();

        entries.Select(e => e.Path.Value).Should().Equal("Docs", "Docs/Report.txt");
    }

    [Fact]
    public async Task A_recursive_listing_of_the_partition_root_re_roots_under_it()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/list_folder", "path", "/ps-ps"),
            _ => Scripted.Json(DropboxTestClient.ListJson(
            [
                DropboxTestClient.FolderJson("id:R", "ps-ps", "/ps-ps"),
                DropboxTestClient.FileJson("id:1", "top.txt", 1, "/ps-ps/top.txt"),
                DropboxTestClient.FolderJson("id:D", "d", "/ps-ps/d"),
                DropboxTestClient.FileJson("id:2", "deep.txt", 1, "/ps-ps/d/deep.txt"),
            ])));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: true, CancellationToken.None).ToListAsync();

        entries.Select(e => e.Path.Value).Should().Equal("d", "d/deep.txt", "top.txt");
    }

    [Fact]
    public async Task Deleted_tombstones_are_not_listed()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/list_folder"),
            _ => Scripted.Json(DropboxTestClient.ListJson(
            [
                "{\".tag\":\"deleted\",\"name\":\"gone.txt\",\"path_display\":\"/ps-ps/gone.txt\",\"path_lower\":\"/ps-ps/gone.txt\"}",
                DropboxTestClient.FileJson("id:1", "here.txt", 1),
            ])));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        entries.Select(e => e.Path.Value).Should().Equal("here.txt");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_folder_yields_nothing(bool recursive)
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/list_folder"), _ => DropboxTestClient.Conflict("path/not_found"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Parse("nowhere"), recursive, CancellationToken.None).ToListAsync();

        entries.Should().BeEmpty();
    }

    [Fact]
    public async Task An_empty_folder_yields_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/list_folder"), _ => Scripted.Json(DropboxTestClient.ListJson([])));

        await using var adapter = DropboxTestClient.Adapter(handler);

        (await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync()).Should().BeEmpty();
    }

    /// <summary>A cursor that expired between pages is a failure the caller hears about, not a silently
    /// truncated listing: a rescan reading a short listing would think the missing files were deleted.</summary>
    [Fact]
    public async Task A_cursor_that_expires_mid_listing_fails_rather_than_truncating()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/list_folder"),
            _ => Scripted.Json(DropboxTestClient.ListJson([DropboxTestClient.FileJson("id:1", "a", 1)], cursor: "C1", hasMore: true)));
        handler.On(DropboxTestClient.IsRpc("files/list_folder/continue"), _ => DropboxTestClient.Conflict("reset"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        await act.Should().ThrowAsync<StorageException>();
    }

    [Fact]
    public async Task A_listing_that_never_ends_is_refused_rather_than_spun_on()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/list_folder"), _ => Scripted.Json(DropboxTestClient.ListJson([], cursor: "C", hasMore: true)));
        handler.Always(DropboxTestClient.IsRpc("files/list_folder/continue"), _ => Scripted.Json(DropboxTestClient.ListJson([], cursor: "C", hasMore: true)));

        await using var adapter = DropboxTestClient.Adapter(handler, limits: DropboxLimits.Default with { MaxListPages = 4 });

        var act = async () => await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        await act.Should().ThrowAsync<StorageException>().WithMessage("*did not end*");
        handler.ApiRequests().Should().HaveCount(4);
    }

    [Fact]
    public async Task A_page_that_says_has_more_but_names_no_cursor_is_a_failure()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/list_folder"),
            _ => Scripted.Json("{\"entries\":[],\"has_more\":true}"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        await act.Should().ThrowAsync<StorageException>();
    }

    [Fact]
    public async Task A_listing_failure_other_than_not_found_surfaces()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/list_folder"), _ => DropboxTestClient.DropboxError(HttpStatusCode.Unauthorized, "invalid_access_token"));
        handler.On(DropboxTestClient.IsRpc("files/list_folder"), _ => DropboxTestClient.DropboxError(HttpStatusCode.Unauthorized, "invalid_access_token"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        await act.Should().ThrowAsync<StorageAuthException>();
    }

    private static string Entry(string name) =>
        DropboxTestClient.FileJson("id:" + name, name, 10, "/ps-ps/docs/" + name, contentHash: "h");
}
