using System.Globalization;
using System.Net;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>Listing a folder (DS §7.4): <c>children</c> paged by <c>@odata.nextLink</c>, sorted ordinal in
/// memory, and — when the caller asks — walked depth-first.</summary>
public sealed class OneDriveListingTests
{
    /// <summary>450 children over three pages. The sort is the adapter's own, not Graph's: every other
    /// adapter and every caller in Core compares provider paths with <see cref="StringComparer.Ordinal"/>,
    /// and a listing that disagreed with them would make a rescan report phantom moves.</summary>
    [Fact]
    public async Task A_folder_of_450_children_arrives_over_three_pages_in_ordinal_order()
    {
        const string SecondPage = "https://graph.microsoft.com/v1.0/me/drive/root:/ps-ps:/children?$skiptoken=2";
        const string ThirdPage = "https://graph.microsoft.com/v1.0/me/drive/root:/ps-ps:/children?$skiptoken=3";

        var names = Enumerable.Range(0, 450).Select(i => $"f{i.ToString("D3", CultureInfo.InvariantCulture)}.bin").ToList();

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson(Items(names.Take(200)), SecondPage)));
        handler.On(
            request => request.RequestUri?.ToString() == SecondPage,
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson(Items(names.Skip(200).Take(200)), ThirdPage)));
        handler.On(
            request => request.RequestUri?.ToString() == ThirdPage,
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson(Items(names.Skip(400)))));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        entries.Should().HaveCount(450);
        entries.Select(e => e.Path.Value).Should().BeInAscendingOrder(StringComparer.Ordinal);
        entries.Select(e => e.Path.Value).Should().BeEquivalentTo(names);
        handler.GraphRequests().Should().HaveCount(3);
    }

    /// <summary><c>$select</c> is not cosmetic on Graph: the default <c>driveItem</c> is dozens of
    /// properties, and asking for them costs latency on every listing page.</summary>
    [Fact]
    public async Task A_listing_asks_for_the_minimal_field_set()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson([])));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        var request = handler.GraphRequests().Should().ContainSingle().Which;
        request.QueryValue("$top").Should().Be("200");
        request.QueryValue("$select").Should().Be("id,name,size,lastModifiedDateTime,fileSystemInfo,file,folder,eTag");
    }

    /// <summary>Folders are flagged, and the name that reaches the path is the PROVIDER's (DS §5),
    /// NFC-normalised (ADR-0015).</summary>
    [Fact]
    public async Task Entries_carry_the_providers_spelling_and_the_folder_flag()
    {
        const string Decomposed = "café";
        const string Composed = "café";

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson(
            [
                OneDriveTestClient.ItemJson("f1", "ReadMe.txt", size: 12),
                OneDriveTestClient.ItemJson("d1", Decomposed, folder: true),
            ])));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        entries.Should().HaveCount(2);
        entries.Single(e => e.IsFolder).Path.Value.Should().Be(Composed);
        var file = entries.Single(e => !e.IsFolder);
        file.Path.Value.Should().Be("ReadMe.txt");
        file.Size.Should().Be(12);
    }

    /// <summary>Recursion is depth-first, and every entry carries its full provider path — a caller
    /// comparing a listing against the index has nothing else to match on.</summary>
    [Fact]
    public async Task A_recursive_listing_walks_depth_first_with_full_paths()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson(
            [
                OneDriveTestClient.ItemJson("d1", "alpha", folder: true),
                OneDriveTestClient.ItemJson("f1", "zeta.txt", size: 1),
            ])));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/alpha:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson(
            [
                OneDriveTestClient.ItemJson("d2", "beta", folder: true),
                OneDriveTestClient.ItemJson("f2", "a.txt", size: 1),
            ])));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/alpha/beta:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson([OneDriveTestClient.ItemJson("f3", "deep.txt", size: 1)])));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: true, CancellationToken.None).ToListAsync();

        entries.Select(e => e.Path.Value).Should().Equal(
            "alpha",
            "alpha/a.txt",
            "alpha/beta",
            "alpha/beta/deep.txt",
            "zeta.txt");
    }

    [Fact]
    public async Task A_non_recursive_listing_does_not_descend()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson([OneDriveTestClient.ItemJson("d1", "alpha", folder: true)])));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: false, CancellationToken.None).ToListAsync();

        entries.Should().ContainSingle();
        handler.GraphRequests().Should().ContainSingle();
    }

    [Fact]
    public async Task An_empty_folder_yields_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/empty:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson([])));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Parse("empty"), recursive: true, CancellationToken.None).ToListAsync();

        entries.Should().BeEmpty();
    }

    /// <summary>Nothing has ever been written under a folder that does not exist, so a listing of it is
    /// empty rather than a failure — the same answer LocalFs and S3 give.</summary>
    [Fact]
    public async Task A_missing_folder_yields_nothing_rather_than_throwing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/never:/children"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Parse("never"), recursive: true, CancellationToken.None).ToListAsync();

        entries.Should().BeEmpty();
    }

    /// <summary>A subfolder that vanishes mid-walk does not fail the whole listing either: a rescan running
    /// beside a delete is ordinary.</summary>
    [Fact]
    public async Task A_subfolder_that_vanishes_mid_walk_is_skipped()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson([OneDriveTestClient.ItemJson("d1", "alpha", folder: true)])));
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/alpha:/children"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var entries = await adapter.ListAsync(ProviderPath.Root, recursive: true, CancellationToken.None).ToListAsync();

        entries.Select(e => e.Path.Value).Should().Equal("alpha");
    }

    private static IEnumerable<string> Items(IEnumerable<string> names) =>
        names.Select(name => OneDriveTestClient.ItemJson($"id-{name}", name, size: 1));
}
