using System.Net;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Ids;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps sync</c> end to end (FS §17): the local↔remote diff, the dedup link shortcut, and the
/// <c>--delete</c> / <c>--dry-run</c> switches. Each test uses its own top-level remote folder and its own
/// payloads — the factory (and therefore the index, with dedup on) is shared by the whole class.</summary>
public sealed class SyncTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;
    private string _workDir = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        _cli = new CliRunner(_factory);
        _workDir = Path.Combine(Path.GetTempPath(), "psps-tests", "sync-" + Ulid.NewString());
        Directory.CreateDirectory(_workDir);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        try
        {
            Directory.Delete(_workDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task An_initial_sync_uploads_the_tree_and_a_second_run_skips_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = NewLocalTree("first");
        WriteFile(local, "a/one.bin", TestData.RandomBytes(2048, seed: 41));
        WriteFile(local, "two.bin", TestData.RandomBytes(1024, seed: 42));

        var first = await _cli.RunAsync(ct, "sync", local, "ps:/sync-first");
        first.Exit.Should().Be(ExitCodes.Ok, first.Err);
        first.Out.Should().Contain("upload a/one.bin").And.Contain("upload two.bin");
        first.Out.Should().Contain("2 uploaded, 0 downloaded, 0 linked, 0 skipped, 0 deleted");

        using var raw = _factory.CreateClient();
        (await raw.GetBytesAsync("/sync-first/a/one.bin", ct)).Should().Equal(ReadFile(local, "a/one.bin"));

        var second = await _cli.RunAsync(ct, "sync", local, "ps:/sync-first");
        second.Exit.Should().Be(ExitCodes.Ok, second.Err);
        second.Out.Should().Contain("skip a/one.bin").And.Contain("skip two.bin");
        second.Out.Should().Contain("0 uploaded, 0 downloaded, 0 linked, 2 skipped, 0 deleted");
    }

    [Fact]
    public async Task Only_the_modified_file_is_uploaded_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = NewLocalTree("modified");
        WriteFile(local, "stable.bin", TestData.RandomBytes(512, seed: 43));
        WriteFile(local, "edited.bin", TestData.RandomBytes(512, seed: 44));

        (await _cli.RunAsync(ct, "sync", local, "ps:/sync-modified")).Exit.Should().Be(ExitCodes.Ok);

        var changed = TestData.RandomBytes(700, seed: 45);
        WriteFile(local, "edited.bin", changed);

        var result = await _cli.RunAsync(ct, "sync", local, "ps:/sync-modified");
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain("upload edited.bin").And.Contain("skip stable.bin");
        result.Out.Should().Contain("1 uploaded, 0 downloaded, 0 linked, 1 skipped, 0 deleted");

        using var raw = _factory.CreateClient();
        (await raw.GetBytesAsync("/sync-modified/edited.bin", ct)).Should().Equal(changed);
    }

    [Fact]
    public async Task Duplicate_content_is_linked_instead_of_uploaded_twice()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = NewLocalTree("dedup");
        var payload = TestData.RandomBytes(3072, seed: 46);
        WriteFile(local, "a-copy.bin", payload);
        WriteFile(local, "b-copy.bin", payload);

        var result = await _cli.RunAsync(ct, "sync", local, "ps:/sync-dedup");
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain("upload a-copy.bin").And.Contain("link b-copy.bin");
        result.Out.Should().Contain("1 uploaded, 0 downloaded, 1 linked, 0 skipped, 0 deleted");

        using var raw = _factory.CreateClient();
        (await raw.GetBytesAsync("/sync-dedup/b-copy.bin", ct)).Should().Equal(payload);
    }

    [Fact]
    public async Task Delete_removes_a_remote_file_that_is_gone_locally_and_warns_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = NewLocalTree("delete");
        WriteFile(local, "kept.bin", TestData.RandomBytes(256, seed: 47));
        WriteFile(local, "removed-a.bin", TestData.RandomBytes(256, seed: 48));
        WriteFile(local, "removed-b.bin", TestData.RandomBytes(256, seed: 49));

        (await _cli.RunAsync(ct, "sync", local, "ps:/sync-delete")).Exit.Should().Be(ExitCodes.Ok);

        File.Delete(Path.Combine(local, "removed-a.bin"));
        File.Delete(Path.Combine(local, "removed-b.bin"));

        var result = await _cli.RunAsync(ct, "sync", "--delete", local, "ps:/sync-delete");
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain("delete removed-a.bin").And.Contain("delete removed-b.bin");
        result.Out.Should().Contain("0 uploaded, 0 downloaded, 0 linked, 1 skipped, 2 deleted");

        // The M3 interim warning (constraints.md: no trash until M6) is printed once per run, not per file.
        CountOccurrences(result.Err, "warning: remote deletes are permanent until trash arrives").Should().Be(1);

        using var raw = _factory.CreateClient();
        using var stat = await raw.GetAsync(HttpExtensions.StatUri("/sync-delete/removed-a.bin"), ct);
        stat.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Dry_run_prints_the_plan_and_transfers_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = NewLocalTree("dry");
        WriteFile(local, "planned.bin", TestData.RandomBytes(128, seed: 50));

        var result = await _cli.RunAsync(ct, "sync", "--dry-run", local, "ps:/sync-dry");
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain("upload planned.bin");

        using var raw = _factory.CreateClient();
        using var stat = await raw.GetAsync(HttpExtensions.StatUri("/sync-dry/planned.bin"), ct);
        stat.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Remote_to_local_sync_round_trips_the_bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = NewLocalTree("round-source");
        var nested = TestData.RandomBytes(4096, seed: 51);
        var top = TestData.RandomBytes(600, seed: 52);
        WriteFile(source, "deep/nested.bin", nested);
        WriteFile(source, "top.bin", top);

        (await _cli.RunAsync(ct, "sync", source, "ps:/sync-round")).Exit.Should().Be(ExitCodes.Ok);

        var target = Path.Combine(_workDir, "round-target");
        Directory.CreateDirectory(target);

        var down = await _cli.RunAsync(ct, "sync", "ps:/sync-round", target);
        down.Exit.Should().Be(ExitCodes.Ok, down.Err);
        down.Out.Should().Contain("download deep/nested.bin").And.Contain("download top.bin");
        down.Out.Should().Contain("0 uploaded, 2 downloaded, 0 linked, 0 skipped, 0 deleted");

        (await File.ReadAllBytesAsync(Path.Combine(target, "deep", "nested.bin"), ct)).Should().Equal(nested);
        (await File.ReadAllBytesAsync(Path.Combine(target, "top.bin"), ct)).Should().Equal(top);

        // Downloads carry the remote mtime across, so a second pass has nothing left to do.
        var again = await _cli.RunAsync(ct, "sync", "ps:/sync-round", target);
        again.Out.Should().Contain("0 uploaded, 0 downloaded, 0 linked, 2 skipped, 0 deleted");
    }

    [Fact]
    public async Task Two_local_paths_are_a_usage_error()
    {
        var result = await _cli.RunAsync(TestContext.Current.CancellationToken, "sync", _workDir, _workDir);
        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("exactly one");
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = text.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return count;
    }

    private string NewLocalTree(string name)
    {
        var path = Path.Combine(_workDir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteFile(string root, string relativePath, byte[] bytes)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
    }

    private static byte[] ReadFile(string root, string relativePath) =>
        File.ReadAllBytes(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
}
