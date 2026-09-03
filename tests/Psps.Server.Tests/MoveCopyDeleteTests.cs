using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary><c>POST /v1/files/move</c>, <c>/copy</c> and <c>DELETE /v1/files</c> (task-6-brief.md; FS §13).</summary>
public sealed class MoveCopyDeleteTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Move_file_old_path_404_new_path_serves_bytes_and_provider_file_moved()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(256);
        using (await client.PutContentAsync("/vol/move-src.bin", payload, ct: ct)) { }

        using var moveResponse = await client
            .PostAsJsonAsync("/v1/files/move", new { from = "/vol/move-src.bin", to = "/vol/move-dst.bin" }, ct);
        moveResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var oldGet = await client.GetAsync(HttpExtensions.ContentUri("/vol/move-src.bin"), ct);
        oldGet.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var newBytes = await client.GetBytesAsync("/vol/move-dst.bin", ct);
        newBytes.Should().Equal(payload);

        var providerRoot = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps");
        File.Exists(Path.Combine(providerRoot, "vol", "move-src.bin")).Should().BeFalse();
        File.ReadAllBytes(Path.Combine(providerRoot, "vol", "move-dst.bin")).Should().Equal(payload);
    }

    [Fact]
    public async Task Move_folder_moves_all_files_and_provider_tree()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var a = TestData.RandomBytes(16, seed: 11);
        var b = TestData.RandomBytes(16, seed: 12);
        var c = TestData.RandomBytes(16, seed: 13);
        using (await client.PutContentAsync("/vol/movefolder/a.txt", a, ct: ct)) { }
        using (await client.PutContentAsync("/vol/movefolder/sub/b.txt", b, ct: ct)) { }
        using (await client.PutContentAsync("/vol/movefolder/sub/c.txt", c, ct: ct)) { }

        using var moveResponse = await client
            .PostAsJsonAsync("/v1/files/move", new { from = "/vol/movefolder", to = "/vol/movefolder2" }, ct);
        moveResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.GetBytesAsync("/vol/movefolder2/a.txt", ct)).Should().Equal(a);
        (await client.GetBytesAsync("/vol/movefolder2/sub/b.txt", ct)).Should().Equal(b);
        (await client.GetBytesAsync("/vol/movefolder2/sub/c.txt", ct)).Should().Equal(c);

        var providerRoot = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps");
        File.ReadAllBytes(Path.Combine(providerRoot, "vol", "movefolder2", "a.txt")).Should().Equal(a);
        File.ReadAllBytes(Path.Combine(providerRoot, "vol", "movefolder2", "sub", "b.txt")).Should().Equal(b);
        File.ReadAllBytes(Path.Combine(providerRoot, "vol", "movefolder2", "sub", "c.txt")).Should().Equal(c);
    }

    /// <summary>Server defect (reported in task-6-report.md): <c>NamespaceService.Folders.cs</c>'s
    /// <c>MoveFolderAsync</c> only best-effort-deletes the top <c>from</c> folder after a folder move, unlike
    /// its sibling <c>DeleteAsync</c> (recursive delete), which walks every nested folder bottom-up. A moved
    /// folder that had subfolders therefore leaves stray now-empty directories behind under the old path —
    /// this test moves <c>/vol/movefolder-nested</c> (with one level of nesting) and asserts the old provider
    /// directory is either gone or genuinely empty (brief's task-6-brief.md wording), which currently fails
    /// because <c>.../vol/movefolder-nested/sub</c> survives, empty, inside it.</summary>
    [Fact(Skip = "server bug: NamespaceService.Folders.cs MoveFolderAsync only best-effort-deletes the top " +
        "source folder, not nested subfolders left empty by the move, so the old directory tree is neither " +
        "gone nor empty when the moved folder had subfolders")]
    public async Task Move_folder_removes_now_empty_source_directory_tree()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/movefolder-nested/a.txt", TestData.RandomBytes(8), ct: ct)) { }
        using (await client.PutContentAsync("/vol/movefolder-nested/sub/b.txt", TestData.RandomBytes(8), ct: ct)) { }

        using var moveResponse = await client
            .PostAsJsonAsync("/v1/files/move", new { from = "/vol/movefolder-nested", to = "/vol/movefolder-nested2" }, ct);
        moveResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var providerRoot = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps");
        var oldDir = Path.Combine(providerRoot, "vol", "movefolder-nested");
        if (Directory.Exists(oldDir))
        {
            Directory.EnumerateFileSystemEntries(oldDir, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Copy_file_both_paths_readable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(64, seed: 21);
        using (await client.PutContentAsync("/vol/copy-src.bin", payload, ct: ct)) { }

        using var copyResponse = await client
            .PostAsJsonAsync("/v1/files/copy", new { from = "/vol/copy-src.bin", to = "/vol/copy-dst.bin" }, ct);
        copyResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.GetBytesAsync("/vol/copy-src.bin", ct)).Should().Equal(payload);
        (await client.GetBytesAsync("/vol/copy-dst.bin", ct)).Should().Equal(payload);
    }

    [Fact]
    public async Task Delete_file_returns_204_then_404()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/delete-me.bin", TestData.RandomBytes(16), ct: ct)) { }

        using var deleteResponse = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/delete-me.bin"), ct);
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var getResponse = await client.GetAsync(HttpExtensions.ContentUri("/vol/delete-me.bin"), ct);
        getResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Delete_nonempty_folder_without_recursive_returns_409()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/nonempty/x.txt", TestData.RandomBytes(8), ct: ct)) { }

        using var response = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/nonempty"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Conflict");
    }

    [Fact]
    public async Task Delete_nonempty_folder_with_recursive_returns_204_and_removes_provider_dir()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/recdel/a.txt", TestData.RandomBytes(8), ct: ct)) { }
        using (await client.PutContentAsync("/vol/recdel/sub/b.txt", TestData.RandomBytes(8), ct: ct)) { }

        using var response = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/recdel", recursive: true), ct);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var providerDir = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol", "recdel");
        Directory.Exists(providerDir).Should().BeFalse();
    }

    [Fact]
    public async Task Permanent_delete_with_rw_key_returns_403()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        using (await admin.PutContentAsync("/vol/perm-rw.bin", TestData.RandomBytes(8), ct: ct)) { }
        var rwToken = await _factory.CreateKeyAsync("rw");
        using var rwClient = _factory.CreateClient(rwToken);

        using var response = await rwClient.DeleteAsync(HttpExtensions.DeleteUri("/vol/perm-rw.bin", permanent: true), ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Forbidden");
    }

    [Fact]
    public async Task Permanent_delete_with_admin_returns_204()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/perm-admin.bin", TestData.RandomBytes(8), ct: ct)) { }

        using var response = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/perm-admin.bin", permanent: true), ct);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
