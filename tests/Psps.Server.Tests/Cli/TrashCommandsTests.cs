using System.Text.Json;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Domain;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps trash list|restore|purge|delete</c> and <c>psps rm --permanent</c> (task-4-brief.md
/// steps 3–4; FS §7, §17), driven in process through <c>Program.RunAsync</c> against a real server.</summary>
public sealed class TrashCommandsTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<byte[]> UploadAsync(string path, int seed)
    {
        var payload = TestData.RandomBytes(64, seed: seed);
        using var client = _factory.CreateClient();
        using var response = await client.PutContentAsync(path, payload, ct: Ct);
        response.IsSuccessStatusCode.Should().BeTrue();
        return payload;
    }

    private async Task<string> TrashAsync(string path, int seed)
    {
        await UploadAsync(path, seed);
        var removed = await _cli.RunAsync(Ct, "rm", "ps:" + path);
        removed.Exit.Should().Be(ExitCodes.Ok, removed.Err);
        return await IdOfAsync(path);
    }

    /// <summary>The trash id of the single entry whose <c>originalPath</c> is <paramref name="path"/>, read
    /// back through the CLI's own JSON output.</summary>
    private async Task<string> IdOfAsync(string path)
    {
        var listed = await _cli.RunAsync(Ct, "--json", "trash", "list", "--limit", "100");
        listed.Exit.Should().Be(ExitCodes.Ok, listed.Err);

        var items = JsonDocument.Parse(listed.Out).RootElement.GetProperty("items");
        return items.EnumerateArray()
            .Single(e => e.GetProperty("originalPath").GetString() == path)
            .GetProperty("id")
            .GetString()!;
    }

    [Fact]
    public async Task Trash_list_reports_an_empty_trash()
    {
        var run = await _cli.RunAsync(Ct, "trash", "list");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("trash is empty");
    }

    [Fact]
    public async Task Trash_list_prints_a_row_per_entry()
    {
        var id = await TrashAsync("/vol/cli-trash/a.txt", seed: 701);

        var run = await _cli.RunAsync(Ct, "trash", "list", "--path-prefix", "/vol/cli-trash");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain(id);
        run.Out.Should().Contain("/vol/cli-trash/a.txt");
        run.Out.Should().Contain("delete");
        run.Out.Should().Contain("64");
    }

    [Fact]
    public async Task Trash_list_json_is_the_raw_page()
    {
        var id = await TrashAsync("/vol/cli-trash-json/a.txt", seed: 702);

        var run = await _cli.RunAsync(Ct, "--json", "trash", "list", "--path-prefix", "/vol/cli-trash-json");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        var items = JsonDocument.Parse(run.Out).RootElement.GetProperty("items");
        items.GetArrayLength().Should().Be(1);
        items[0].GetProperty("id").GetString().Should().Be(id);
        items[0].GetProperty("reason").GetString().Should().Be("delete");
    }

    [Fact]
    public async Task Trash_restore_puts_the_file_back()
    {
        var payload = await UploadAsync("/vol/cli-restore/a.txt", seed: 703);
        (await _cli.RunAsync(Ct, "rm", "ps:/vol/cli-restore/a.txt")).Exit.Should().Be(ExitCodes.Ok);
        var id = await IdOfAsync("/vol/cli-restore/a.txt");

        var run = await _cli.RunAsync(Ct, "trash", "restore", id);

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("/vol/cli-restore/a.txt");

        using var client = _factory.CreateClient();
        (await client.GetBytesAsync("/vol/cli-restore/a.txt", Ct)).Should().Equal(payload);
    }

    [Fact]
    public async Task Trash_restore_honours_to_and_overwrite()
    {
        var first = await UploadAsync("/vol/cli-restore-to/a.txt", seed: 704);
        (await _cli.RunAsync(Ct, "rm", "ps:/vol/cli-restore-to/a.txt")).Exit.Should().Be(ExitCodes.Ok);
        var id = await IdOfAsync("/vol/cli-restore-to/a.txt");

        var moved = await _cli.RunAsync(Ct, "trash", "restore", id, "--to", "ps:/vol/cli-restore-to/sub/b.txt");
        moved.Exit.Should().Be(ExitCodes.Ok, moved.Err);

        using var client = _factory.CreateClient();
        (await client.GetBytesAsync("/vol/cli-restore-to/sub/b.txt", Ct)).Should().Equal(first);

        // Now trash it again and restore it OVER a live file at the same path.
        (await _cli.RunAsync(Ct, "rm", "ps:/vol/cli-restore-to/sub/b.txt")).Exit.Should().Be(ExitCodes.Ok);
        var second = await UploadAsync("/vol/cli-restore-to/sub/b.txt", seed: 705);
        var againId = await IdOfAsync("/vol/cli-restore-to/sub/b.txt");

        var refused = await _cli.RunAsync(Ct, "trash", "restore", againId);
        refused.Exit.Should().Be(ExitCodes.Conflict);
        refused.Err.Should().Contain("Conflict");

        var forced = await _cli.RunAsync(Ct, "trash", "restore", againId, "--overwrite");
        forced.Exit.Should().Be(ExitCodes.Ok, forced.Err);
        (await client.GetBytesAsync("/vol/cli-restore-to/sub/b.txt", Ct)).Should().Equal(first);
        second.Should().NotEqual(first);
    }

    [Fact]
    public async Task Trash_delete_purges_one_entry()
    {
        var id = await TrashAsync("/vol/cli-purge-one/a.txt", seed: 706);

        var run = await _cli.RunAsync(Ct, "trash", "delete", id);

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain(id);

        var listed = await _cli.RunAsync(Ct, "--json", "trash", "list", "--path-prefix", "/vol/cli-purge-one");
        JsonDocument.Parse(listed.Out).RootElement.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Trash_delete_of_an_unknown_id_exits_not_found()
    {
        var run = await _cli.RunAsync(Ct, "trash", "delete", "n_01NOPE");

        run.Exit.Should().Be(ExitCodes.NotFound);
        run.Err.Should().Contain("NotFound");
    }

    [Fact]
    public async Task Trash_purge_needs_an_explicit_window()
    {
        await TrashAsync("/vol/cli-purge-guard/a.txt", seed: 707);

        var run = await _cli.RunAsync(Ct, "trash", "purge");

        run.Exit.Should().Be(ExitCodes.Usage);
        run.Err.Should().Contain("--older-than");
        run.Err.Should().Contain("--all");

        // Nothing was purged.
        var listed = await _cli.RunAsync(Ct, "--json", "trash", "list", "--path-prefix", "/vol/cli-purge-guard");
        JsonDocument.Parse(listed.Out).RootElement.GetProperty("items").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Trash_purge_all_empties_the_trash()
    {
        await TrashAsync("/vol/cli-purge-all/a.txt", seed: 708);

        var run = await _cli.RunAsync(Ct, "trash", "purge", "--all");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("purged");

        var listed = await _cli.RunAsync(Ct, "--json", "trash", "list", "--limit", "100");
        JsonDocument.Parse(listed.Out).RootElement.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Trash_purge_older_than_keeps_fresh_entries()
    {
        await TrashAsync("/vol/cli-purge-window/a.txt", seed: 709);

        var run = await _cli.RunAsync(Ct, "trash", "purge", "--older-than", "P30D");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("0");

        var listed = await _cli.RunAsync(Ct, "--json", "trash", "list", "--path-prefix", "/vol/cli-purge-window");
        JsonDocument.Parse(listed.Out).RootElement.GetProperty("items").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Trash_purge_rejects_a_window_that_is_not_a_duration()
    {
        var run = await _cli.RunAsync(Ct, "trash", "purge", "--older-than", "30 days");

        run.Exit.Should().Be(ExitCodes.Usage);
        run.Err.Should().Contain("Validation");
    }

    /// <summary>FS §7: <c>--permanent</c> skips the trash and needs <c>admin</c>; an <c>rw</c> key gets the
    /// API's 403 back as a non-zero exit with the server's message.</summary>
    [Fact]
    public async Task Rm_permanent_with_a_read_write_key_surfaces_the_servers_refusal()
    {
        await UploadAsync("/vol/cli-permanent/a.txt", seed: 710);
        var rw = await _factory.CreateKeyAsync(ApiScope.Rw);

        var refused = await _cli.RunAsync(Ct, "--key", rw, "rm", "--permanent", "ps:/vol/cli-permanent/a.txt");

        refused.Exit.Should().Be(ExitCodes.Auth);
        refused.Err.Should().Contain("Forbidden");

        // And as admin it goes, without leaving a trash entry behind.
        var removed = await _cli.RunAsync(Ct, "rm", "--permanent", "ps:/vol/cli-permanent/a.txt");
        removed.Exit.Should().Be(ExitCodes.Ok, removed.Err);

        var listed = await _cli.RunAsync(Ct, "--json", "trash", "list", "--path-prefix", "/vol/cli-permanent");
        JsonDocument.Parse(listed.Out).RootElement.GetProperty("items").GetArrayLength().Should().Be(0);
    }
}
