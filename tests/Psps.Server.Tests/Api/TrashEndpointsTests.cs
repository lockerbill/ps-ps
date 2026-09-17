using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary><c>/v1/trash</c> and <c>DELETE /v1/files?permanent=true</c> (task-4-brief.md steps 1–2; FS §7,
/// §13), driven through the real server over a LocalFs partition so the provider side of every claim
/// (the trash slot, the purged object) can be checked on disk.</summary>
public sealed class TrashEndpointsTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private string ProviderRoot => Path.Combine(_factory.PartitionDir("local-1"), "ps-ps");

    private static string TrashSlotDir(string providerRoot, string nodeId) =>
        Path.Combine(providerRoot, ".psps-trash", nodeId);

    private async Task<HttpClient> RwClientAsync() => _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Rw));

    private async Task<HttpClient> RoClientAsync() => _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Ro));

    private static async Task<JsonElement> ListTrashAsync(HttpClient client, string? query, CancellationToken ct)
    {
        using var response = await client.GetAsync("/v1/trash" + (query is null ? "" : "?" + query), ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.JsonAsync(ct);
    }

    /// <summary>The trash entries whose <c>originalPath</c> starts with <paramref name="prefix"/> — every test
    /// in this class shares one server, so nothing may assert on the whole trash.</summary>
    private static async Task<List<JsonElement>> EntriesUnderAsync(HttpClient client, string prefix, CancellationToken ct)
    {
        var json = await ListTrashAsync(client, $"pathPrefix={Uri.EscapeDataString(prefix)}&limit=100", ct);
        return [.. json.GetProperty("items").EnumerateArray()];
    }

    private static async Task PutAsync(HttpClient client, string path, byte[] payload, CancellationToken ct)
    {
        using var response = await client.PutContentAsync(path, payload, ct: ct);
        response.StatusCode.Should().BeOneOf(HttpStatusCode.Created, HttpStatusCode.OK);
    }

    [Fact]
    public async Task Deleting_a_file_puts_it_in_the_trash_and_takes_it_out_of_the_namespace()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();
        var payload = TestData.RandomBytes(64, seed: 601);
        await PutAsync(client, "/vol/trash-delete/a.txt", payload, ct);

        using var deleted = await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-delete/a.txt"), ct);
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/trash-delete/a.txt"), ct);
        stat.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var entries = await EntriesUnderAsync(client, "/vol/trash-delete/", ct);
        entries.Should().HaveCount(1);
        var entry = entries[0];
        entry.GetProperty("originalPath").GetString().Should().Be("/vol/trash-delete/a.txt");
        entry.GetProperty("name").GetString().Should().Be("a.txt");
        entry.GetProperty("reason").GetString().Should().Be("delete");
        entry.GetProperty("size").GetInt64().Should().Be(payload.Length);
        entry.GetProperty("sha256").GetString().Should().NotBeNullOrEmpty();
        entry.GetProperty("partition").GetProperty("name").GetString().Should().Be("local-1");
        entry.GetProperty("refCount").GetInt32().Should().Be(1);
        entry.GetProperty("holder").GetBoolean().Should().BeTrue();
        entry.GetProperty("trashedAt").ValueKind.Should().NotBe(JsonValueKind.Null);

        // FS §7: the object moved into the node's trash slot beside its sidecar; nothing was deleted.
        var slot = TrashSlotDir(ProviderRoot, entry.GetProperty("id").GetString()!);
        File.ReadAllBytes(Path.Combine(slot, "a.txt")).Should().Equal(payload);
        File.Exists(Path.Combine(slot, ".psps-meta.json")).Should().BeTrue();
    }

    [Fact]
    public async Task List_pages_with_a_cursor_and_filters_by_path_prefix()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();
        await PutAsync(client, "/vol/trash-page/a.txt", TestData.RandomBytes(32, seed: 602), ct);
        await PutAsync(client, "/vol/trash-page/b.txt", TestData.RandomBytes(32, seed: 603), ct);
        await PutAsync(client, "/vol/trash-other/c.txt", TestData.RandomBytes(32, seed: 604), ct);

        foreach (var path in new[] { "/vol/trash-page/a.txt", "/vol/trash-page/b.txt", "/vol/trash-other/c.txt" })
        {
            using var response = await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString(path), ct);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        var first = await ListTrashAsync(client, "pathPrefix=" + Uri.EscapeDataString("/vol/trash-page/") + "&limit=1", ct);
        first.GetProperty("items").GetArrayLength().Should().Be(1);
        var cursor = first.GetProperty("nextCursor").GetString();
        cursor.Should().NotBeNullOrEmpty();

        var second = await ListTrashAsync(
            client,
            "pathPrefix=" + Uri.EscapeDataString("/vol/trash-page/") + "&limit=1&cursor=" + Uri.EscapeDataString(cursor!),
            ct);
        second.GetProperty("items").GetArrayLength().Should().Be(1);

        var seen = new[]
        {
            first.GetProperty("items")[0].GetProperty("originalPath").GetString(),
            second.GetProperty("items")[0].GetProperty("originalPath").GetString(),
        };
        seen.Should().BeEquivalentTo(["/vol/trash-page/a.txt", "/vol/trash-page/b.txt"]);

        // The prefix filter excluded the third entry entirely.
        seen.Should().NotContain("/vol/trash-other/c.txt");
    }

    /// <summary>The <c>pathPrefix</c> filter is a FOLDER filter: <c>/vol/trash-sib</c> must not drag in
    /// <c>/vol/trash-sibling/</c>, which shares its text.</summary>
    [Fact]
    public async Task A_path_prefix_without_a_trailing_slash_still_means_that_folder()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();
        await PutAsync(client, "/vol/trash-sib/a.txt", TestData.RandomBytes(32, seed: 617), ct);
        await PutAsync(client, "/vol/trash-sibling/b.txt", TestData.RandomBytes(32, seed: 618), ct);
        using (await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-sib/a.txt"), ct)) { }
        using (await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-sibling/b.txt"), ct)) { }

        var json = await ListTrashAsync(client, "pathPrefix=" + Uri.EscapeDataString("/vol/trash-sib") + "&limit=100", ct);

        var paths = json.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("originalPath").GetString()).ToList();
        paths.Should().ContainSingle().Which.Should().Be("/vol/trash-sib/a.txt");
    }

    [Fact]
    public async Task An_invalid_cursor_is_a_validation_error()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();

        using var response = await client.GetAsync("/v1/trash?cursor=not-a-cursor", ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.JsonAsync(ct)).GetProperty("error").GetProperty("code").GetString().Should().Be("Validation");
    }

    [Fact]
    public async Task Restore_brings_the_file_back_and_removes_the_trash_entry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();
        var payload = TestData.RandomBytes(96, seed: 605);
        await PutAsync(client, "/vol/trash-restore/a.txt", payload, ct);
        using (await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-restore/a.txt"), ct)) { }

        var entry = (await EntriesUnderAsync(client, "/vol/trash-restore/", ct)).Single();
        var id = entry.GetProperty("id").GetString()!;

        using var restored = await client.PostAsJsonAsync($"/v1/trash/{id}/restore", new { }, ct);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        var node = await restored.JsonAsync(ct);
        node.GetProperty("path").GetString().Should().Be("/vol/trash-restore/a.txt");
        node.GetProperty("state").GetString().Should().Be("live");

        (await client.GetBytesAsync("/vol/trash-restore/a.txt", ct)).Should().Equal(payload);
        (await EntriesUnderAsync(client, "/vol/trash-restore/", ct)).Should().BeEmpty();

        // The object came back out of the slot, sidecar and all (the empty directory itself may linger —
        // LocalFs only removes directories on an explicit DeleteFolderIfEmptyAsync).
        var slot = TrashSlotDir(ProviderRoot, id);
        File.Exists(Path.Combine(slot, "a.txt")).Should().BeFalse();
        File.Exists(Path.Combine(slot, ".psps-meta.json")).Should().BeFalse();
        File.ReadAllBytes(Path.Combine(ProviderRoot, "vol", "trash-restore", "a.txt")).Should().Equal(payload);
    }

    [Fact]
    public async Task Restore_onto_an_occupied_path_conflicts_unless_overwrite_is_asked_for()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();
        var first = TestData.RandomBytes(48, seed: 606);
        var second = TestData.RandomBytes(48, seed: 607);
        await PutAsync(client, "/vol/trash-conflict/a.txt", first, ct);
        using (await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-conflict/a.txt"), ct)) { }
        await PutAsync(client, "/vol/trash-conflict/a.txt", second, ct);

        var id = (await EntriesUnderAsync(client, "/vol/trash-conflict/", ct)).Single().GetProperty("id").GetString()!;

        using var conflict = await client.PostAsJsonAsync($"/v1/trash/{id}/restore", new { }, ct);
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await conflict.JsonAsync(ct)).GetProperty("error").GetProperty("code").GetString().Should().Be("Conflict");

        using var overwritten = await client.PostAsJsonAsync($"/v1/trash/{id}/restore", new { overwrite = true }, ct);
        overwritten.StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.GetBytesAsync("/vol/trash-conflict/a.txt", ct)).Should().Equal(first);

        // The file that was in the way took the restored one's place in the trash.
        var entries = await EntriesUnderAsync(client, "/vol/trash-conflict/", ct);
        entries.Should().HaveCount(1);
        entries[0].GetProperty("reason").GetString().Should().Be("overwrite");
        entries[0].GetProperty("id").GetString().Should().NotBe(id);
    }

    [Fact]
    public async Task Restore_to_a_new_path_creates_the_missing_parent_folders()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();
        var payload = TestData.RandomBytes(72, seed: 608);
        await PutAsync(client, "/vol/trash-topath/a.txt", payload, ct);
        using (await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-topath/a.txt"), ct)) { }

        var id = (await EntriesUnderAsync(client, "/vol/trash-topath/", ct)).Single().GetProperty("id").GetString()!;

        using var restored = await client.PostAsJsonAsync($"/v1/trash/{id}/restore", new { toPath = "/vol/trash-topath/sub/b.txt" }, ct);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        (await restored.JsonAsync(ct)).GetProperty("path").GetString().Should().Be("/vol/trash-topath/sub/b.txt");

        (await client.GetBytesAsync("/vol/trash-topath/sub/b.txt", ct)).Should().Equal(payload);

        using var folder = await client.GetAsync(HttpExtensions.StatUri("/vol/trash-topath/sub"), ct);
        folder.StatusCode.Should().Be(HttpStatusCode.OK);
        (await folder.JsonAsync(ct)).GetProperty("kind").GetString().Should().Be("folder");
    }

    [Fact]
    public async Task Purging_one_entry_deletes_the_provider_object()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();
        await PutAsync(client, "/vol/trash-purge-one/a.txt", TestData.RandomBytes(128, seed: 609), ct);
        using (await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-purge-one/a.txt"), ct)) { }

        var id = (await EntriesUnderAsync(client, "/vol/trash-purge-one/", ct)).Single().GetProperty("id").GetString()!;
        var slot = TrashSlotDir(ProviderRoot, id);
        File.Exists(Path.Combine(slot, "a.txt")).Should().BeTrue();

        using var purged = await client.DeleteAsync($"/v1/trash/{id}", ct);
        purged.StatusCode.Should().Be(HttpStatusCode.NoContent);

        File.Exists(Path.Combine(slot, "a.txt")).Should().BeFalse();
        File.Exists(Path.Combine(slot, ".psps-meta.json")).Should().BeFalse();
        (await EntriesUnderAsync(client, "/vol/trash-purge-one/", ct)).Should().BeEmpty();

        // And the slot itself goes with them (FS §7): an empty `.psps-trash/<nodeId>/` per file ever deleted
        // is clutter in the provider's own UI, and removing an empty FOLDER is not an object delete.
        Directory.Exists(slot).Should().BeFalse();
        Directory.Exists(Path.Combine(ProviderRoot, ".psps-trash")).Should().BeTrue("only the slot is removed");
    }

    [Fact]
    public async Task Bulk_purge_reports_how_many_entries_went()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();
        await PutAsync(client, "/vol/trash-bulk/a.txt", TestData.RandomBytes(32, seed: 610), ct);
        await PutAsync(client, "/vol/trash-bulk/b.txt", TestData.RandomBytes(32, seed: 611), ct);
        using (await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-bulk/a.txt"), ct)) { }
        using (await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-bulk/b.txt"), ct)) { }

        (await EntriesUnderAsync(client, "/vol/trash-bulk/", ct)).Should().HaveCount(2);

        // The bulk purge is admin-only (FS §7, §13); the scope boundary itself is asserted in
        // Bulk_purge_needs_admin_while_purging_one_named_entry_stays_rw.
        using var admin = _factory.CreateClient();
        using var response = await admin.PostAsJsonAsync("/v1/trash/purge", new { olderThan = "PT0S" }, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.JsonAsync(ct)).GetProperty("purged").GetInt32().Should().BeGreaterThanOrEqualTo(2);

        (await EntriesUnderAsync(client, "/vol/trash-bulk/", ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Bulk_purge_keeps_entries_younger_than_the_window()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();
        await PutAsync(client, "/vol/trash-window/a.txt", TestData.RandomBytes(32, seed: 612), ct);
        using (await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-window/a.txt"), ct)) { }

        using var admin = _factory.CreateClient();
        using var response = await admin.PostAsJsonAsync("/v1/trash/purge", new { olderThan = "P30D" }, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.JsonAsync(ct)).GetProperty("purged").GetInt32().Should().Be(0);

        (await EntriesUnderAsync(client, "/vol/trash-window/", ct)).Should().HaveCount(1);
    }

    [Theory]
    [InlineData("30 days")]
    [InlineData("P")]
    [InlineData("-P1D")]
    [InlineData("")]
    // Well-formed ISO-8601 and far too big for a TimeSpan: XmlConvert overflows rather than refusing, which
    // used to surface as a 500.
    [InlineData("P1000000000D")]
    public async Task Bulk_purge_rejects_an_olderThan_that_is_not_a_positive_duration(string olderThan)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/trash/purge", new { olderThan }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.JsonAsync(ct)).GetProperty("error").GetProperty("code").GetString().Should().Be("Validation");
    }

    [Fact]
    public async Task An_unknown_trash_id_is_not_found()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();

        using var restore = await client.PostAsJsonAsync("/v1/trash/n_01NOPE/restore", new { }, ct);
        restore.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var purge = await client.DeleteAsync("/v1/trash/n_01NOPE", ct);
        purge.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Permanent_delete_needs_admin_and_leaves_nothing_in_the_trash()
    {
        var ct = TestContext.Current.CancellationToken;
        using var rw = await RwClientAsync();
        var payload = TestData.RandomBytes(64, seed: 613);
        await PutAsync(rw, "/vol/trash-permanent/a.txt", payload, ct);

        var uri = "/v1/files?path=" + Uri.EscapeDataString("/vol/trash-permanent/a.txt") + "&permanent=true";

        using var refused = await rw.DeleteAsync(uri, ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.JsonAsync(ct)).GetProperty("error").GetProperty("code").GetString().Should().Be("Forbidden");

        using var admin = _factory.CreateClient();
        using var gone = await admin.DeleteAsync(uri, ct);
        gone.StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await EntriesUnderAsync(rw, "/vol/trash-permanent/", ct)).Should().BeEmpty();
        File.Exists(Path.Combine(ProviderRoot, "vol", "trash-permanent", "a.txt")).Should().BeFalse();
    }

    /// <summary>I-2 over HTTP: a restore onto a partition that is not `active|readonly` is a 503
    /// `PartitionUnavailable`, refused before the destination is touched (FS §4.2).</summary>
    [Fact]
    public async Task Restoring_onto_a_disabled_partition_is_503()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();
        await PutAsync(client, "/vol/trash-disabled/a.txt", TestData.RandomBytes(48, seed: 617), ct);
        using (await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-disabled/a.txt"), ct)) { }
        var id = (await EntriesUnderAsync(client, "/vol/trash-disabled/", ct)).Single().GetProperty("id").GetString()!;

        using var admin = _factory.CreateClient();
        try
        {
            using var disabled = await admin.PatchAsJsonAsync(
                "/v1/partitions/local-1", new { state = "disabled" }, PspsJsonOptions.Web, ct);
            disabled.IsSuccessStatusCode.Should().BeTrue();

            using var refused = await client.PostAsJsonAsync($"/v1/trash/{id}/restore", new { }, ct);
            refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await refused.JsonAsync(ct)).GetProperty("error").GetProperty("code").GetString()
                .Should().Be("PartitionUnavailable");
        }
        finally
        {
            using var back = await admin.PatchAsJsonAsync(
                "/v1/partitions/local-1", new { state = "active" }, PspsJsonOptions.Web, ct);
            back.IsSuccessStatusCode.Should().BeTrue();
        }

        // Still in the trash, and restorable again now the partition is back.
        using var restored = await client.PostAsJsonAsync($"/v1/trash/{id}/restore", new { }, ct);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_read_only_key_may_list_the_trash_but_not_change_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var rw = await RwClientAsync();
        await PutAsync(rw, "/vol/trash-ro/a.txt", TestData.RandomBytes(32, seed: 614), ct);
        using (await rw.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-ro/a.txt"), ct)) { }
        var id = (await EntriesUnderAsync(rw, "/vol/trash-ro/", ct)).Single().GetProperty("id").GetString()!;

        using var ro = await RoClientAsync();

        using var list = await ro.GetAsync("/v1/trash?pathPrefix=" + Uri.EscapeDataString("/vol/trash-ro/"), ct);
        list.StatusCode.Should().Be(HttpStatusCode.OK);

        using var restore = await ro.PostAsJsonAsync($"/v1/trash/{id}/restore", new { }, ct);
        restore.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var purgeOne = await ro.DeleteAsync($"/v1/trash/{id}", ct);
        purgeOne.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var purge = await ro.PostAsJsonAsync("/v1/trash/purge", new { olderThan = "PT0S" }, ct);
        purge.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await EntriesUnderAsync(rw, "/vol/trash-ro/", ct)).Should().HaveCount(1);
    }

    /// <summary>I-3. The bulk purge destroys every entry older than a window, including ones the caller never
    /// named, so it is gated like `permanent=true` rather than like the `rw` delete that filled the trash.
    /// Purging ONE named entry stays `rw`: it is the exact mirror of that delete.</summary>
    [Fact]
    public async Task Bulk_purge_needs_admin_while_purging_one_named_entry_stays_rw()
    {
        var ct = TestContext.Current.CancellationToken;
        using var rw = await RwClientAsync();
        await PutAsync(rw, "/vol/trash-purge-scope/a.txt", TestData.RandomBytes(32, seed: 618), ct);
        await PutAsync(rw, "/vol/trash-purge-scope/b.txt", TestData.RandomBytes(32, seed: 619), ct);
        using (await rw.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-purge-scope/a.txt"), ct)) { }
        using (await rw.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString("/vol/trash-purge-scope/b.txt"), ct)) { }

        var entries = await EntriesUnderAsync(rw, "/vol/trash-purge-scope/", ct);
        entries.Should().HaveCount(2);

        using (var refused = await rw.PostAsJsonAsync("/v1/trash/purge", new { olderThan = "PT0S" }, ct))
        {
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await refused.JsonAsync(ct)).GetProperty("error").GetProperty("code").GetString().Should().Be("Forbidden");
        }

        (await EntriesUnderAsync(rw, "/vol/trash-purge-scope/", ct)).Should().HaveCount(2, "the refused purge destroyed nothing");

        var first = entries[0].GetProperty("id").GetString()!;
        using (var deletedOne = await rw.DeleteAsync($"/v1/trash/{first}", ct))
        {
            deletedOne.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using var admin = _factory.CreateClient();
        using (var purged = await admin.PostAsJsonAsync("/v1/trash/purge", new { olderThan = "PT0S" }, ct))
        {
            purged.StatusCode.Should().Be(HttpStatusCode.OK);
            (await purged.JsonAsync(ct)).GetProperty("purged").GetInt32().Should().BeGreaterThanOrEqualTo(1);
        }

        (await EntriesUnderAsync(rw, "/vol/trash-purge-scope/", ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_overwrite_puts_the_previous_content_in_the_trash()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await RwClientAsync();
        var first = TestData.RandomBytes(40, seed: 615);
        var second = TestData.RandomBytes(40, seed: 616);
        await PutAsync(client, "/vol/trash-overwrite/a.txt", first, ct);
        await PutAsync(client, "/vol/trash-overwrite/a.txt", second, ct);

        var entries = await EntriesUnderAsync(client, "/vol/trash-overwrite/", ct);
        entries.Should().HaveCount(1);
        entries[0].GetProperty("reason").GetString().Should().Be("overwrite");
        entries[0].GetProperty("originalPath").GetString().Should().Be("/vol/trash-overwrite/a.txt");

        (await client.GetBytesAsync("/vol/trash-overwrite/a.txt", ct)).Should().Equal(second);
    }
}
