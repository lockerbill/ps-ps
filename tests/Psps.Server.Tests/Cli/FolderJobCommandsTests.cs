using System.Text;
using System.Text.Json;
using FluentAssertions;
using Psps.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps mv</c>, <c>cp -r</c> and <c>rm -r</c> over a FOLDER (task-5-brief.md step 5; FS §3.3,
/// §17): the server answers <c>202</c> with a job, so the command waits for it and only then reports what it
/// did — <c>mv</c> still means "when this returns, it has moved". <c>--no-wait</c> is the opt out: it prints
/// the job id and leaves it to <c>psps jobs watch</c>.</summary>
public sealed class FolderJobCommandsTests : IAsyncLifetime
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

    [Fact]
    public async Task Rm_r_waits_for_the_folder_delete_job_and_names_it()
    {
        await SeedAsync("/vol/rmbig", ["a.txt", "sub/b.txt"]);

        var run = await _cli.RunAsync(Ct, "rm", "-r", "ps:/vol/rmbig");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().MatchEquivalentOf("*removed /vol/rmbig (job j_*)*");

        // "Waits" means the work is really done by the time the process would have exited.
        (await StatKindAsync("/vol/rmbig")).Should().BeNull();
        (await TrashedPathsAsync("/vol/rmbig")).Should().BeEquivalentTo(["/vol/rmbig/a.txt", "/vol/rmbig/sub/b.txt"]);
    }

    [Fact]
    public async Task Rm_r_with_no_wait_prints_the_job_id_and_returns_at_once()
    {
        await SeedAsync("/vol/rmnowait", ["a.txt"]);

        var run = await _cli.RunAsync(Ct, "rm", "-r", "--no-wait", "ps:/vol/rmnowait");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().StartWith("job j_");
        run.Out.Should().NotContain("removed");

        // The job id it printed is a real one, and following it reaches the same end.
        var jobId = run.Out.Trim()["job ".Length..];
        var watched = await _cli.RunAsync(Ct, "jobs", "watch", jobId);
        watched.Exit.Should().Be(ExitCodes.Ok, watched.Err);
    }

    [Fact]
    public async Task Rm_of_a_single_file_still_reports_immediately_and_mentions_no_job()
    {
        await SeedAsync("/vol/rmone", ["a.txt"]);

        var run = await _cli.RunAsync(Ct, "rm", "ps:/vol/rmone/a.txt");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().Be("removed /vol/rmone/a.txt");
    }

    [Fact]
    public async Task Mv_of_a_folder_waits_for_the_job_and_the_bytes_are_readable_at_the_new_path()
    {
        await SeedAsync("/vol/mvsrc", ["a.txt", "sub/b.txt"]);

        var run = await _cli.RunAsync(Ct, "mv", "ps:/vol/mvsrc", "ps:/vol/mvdst");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().MatchEquivalentOf("*moved to /vol/mvdst (job j_*)*");

        (await BytesAsync("/vol/mvdst/sub/b.txt")).Should().Be(Payload("/vol/mvsrc/sub/b.txt"));
        (await StatKindAsync("/vol/mvsrc")).Should().BeNull();
    }

    [Fact]
    public async Task Mv_with_no_wait_prints_the_job_id()
    {
        await SeedAsync("/vol/mvnowait", ["a.txt"]);

        var run = await _cli.RunAsync(Ct, "mv", "--no-wait", "ps:/vol/mvnowait", "ps:/vol/mvnowait2");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().StartWith("job j_");
    }

    /// <summary>Remote-to-remote is a copy the SERVER does (FS §3.3): no bytes cross the wire, and the
    /// command's job is to wait for the one request it made.</summary>
    [Fact]
    public async Task Cp_r_between_two_remote_paths_waits_for_the_folder_copy_job()
    {
        await SeedAsync("/vol/cpsrc", ["a.txt", "sub/b.txt"]);

        var run = await _cli.RunAsync(Ct, "cp", "-r", "ps:/vol/cpsrc", "ps:/vol/cpdst");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().MatchEquivalentOf("*copied /vol/cpsrc to /vol/cpdst (job j_*)*");

        (await BytesAsync("/vol/cpdst/sub/b.txt")).Should().Be(Payload("/vol/cpsrc/sub/b.txt"));
        (await StatKindAsync("/vol/cpsrc/sub/b.txt")).Should().Be("file", "a copy leaves the source alone");
    }

    [Fact]
    public async Task Cp_r_with_no_wait_prints_the_job_id()
    {
        await SeedAsync("/vol/cpnowait", ["a.txt"]);

        var run = await _cli.RunAsync(Ct, "cp", "-r", "--no-wait", "ps:/vol/cpnowait", "ps:/vol/cpnowait2");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().StartWith("job j_");
    }

    /// <summary>FS §7: <c>sync --delete</c> removes what the source no longer has, and — like every other
    /// delete that is not <c>--permanent</c> — it removes it to the TRASH, so a mis-aimed sync is
    /// recoverable. Nothing warns about it, because nothing is lost.</summary>
    [Fact]
    public async Task Sync_delete_puts_the_extra_remote_files_in_the_trash()
    {
        var localRoot = Path.Combine(Path.GetTempPath(), "psps-tests", "sync-delete-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(localRoot);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(localRoot, "keep.txt"), "keep", Ct);
            await SeedAsync("/vol/syncroot", ["keep.txt", "extra.txt"]);

            var run = await _cli.RunAsync(Ct, "sync", localRoot, "ps:/vol/syncroot", "--delete");

            run.Exit.Should().Be(ExitCodes.Ok, run.Err);
            run.Out.Should().Contain("delete").And.NotContainEquivalentOf("warn");
            (await StatKindAsync("/vol/syncroot/extra.txt")).Should().BeNull();
            (await TrashedPathsAsync("/vol/syncroot/extra.txt")).Should().ContainSingle();
        }
        finally
        {
            Directory.Delete(localRoot, recursive: true);
        }
    }

    // ---- helpers ----

    private static string Payload(string path) => $"content of {path}";

    private async Task SeedAsync(string root, string[] relativePaths)
    {
        using var client = _factory.CreateClient();
        foreach (var relative in relativePaths)
        {
            var path = $"{root}/{relative}";
            using var response = await client.PutContentAsync(path, Encoding.UTF8.GetBytes(Payload(path)), ct: Ct);
            response.IsSuccessStatusCode.Should().BeTrue();
        }
    }

    private async Task<string> BytesAsync(string path)
    {
        using var client = _factory.CreateClient();
        return Encoding.UTF8.GetString(await client.GetBytesAsync(path, Ct));
    }

    private async Task<string?> StatKindAsync(string path)
    {
        var run = await _cli.RunAsync(Ct, "--json", "stat", "ps:" + path);
        return run.Exit == ExitCodes.Ok
            ? JsonDocument.Parse(run.Out).RootElement.GetProperty("kind").GetString()
            : null;
    }

    private async Task<List<string>> TrashedPathsAsync(string pathPrefix)
    {
        var run = await _cli.RunAsync(Ct, "--json", "trash", "list", "--limit", "1000");
        run.Exit.Should().Be(ExitCodes.Ok, run.Err);

        return [.. JsonDocument.Parse(run.Out).RootElement.GetProperty("items").EnumerateArray()
            .Select(e => e.GetProperty("originalPath").GetString()!)
            .Where(p => p == pathPrefix || p.StartsWith(pathPrefix + "/", StringComparison.Ordinal))];
    }
}
