using System.Net;
using FluentAssertions;
using Psps.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps partition rescan</c>, <c>psps index rescan</c> and <c>psps index rebuild</c> (FS §11,
/// §17). A rescan is always a job, so each command waits for it and prints the counts the SERVER published —
/// never a number the client made up.
///
/// <para><c>rebuild</c> is <c>rescan</c> plus the sentence that matters most after a total loss: what a walk
/// of the providers cannot bring back. A user who is not told is a user who thinks their API keys and share
/// links are coming.</para></summary>
public sealed class RescanCommandsTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Partition_rescan_waits_for_the_job_and_prints_what_it_found()
    {
        Drop("vol/one.bin", 8101);
        Drop("vol/two.bin", 8102);
        Drop("vol/nested/three.bin", 8103);

        var run = await _cli.RunAsync(Ct, "partition", "rescan", "local-1");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().Be("imported 3, missing 0, mismatched 0, conflicts 0, stale temporaries 0, trash rebuilt 0");
    }

    [Fact]
    public async Task Partition_rescan_can_adopt_missing_objects_as_deleted()
    {
        using var client = _factory.CreateClient();
        using (var put = await client.PutContentAsync("/vol/gone.bin", TestData.RandomBytes(512, seed: 8110), ct: Ct))
        {
            put.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        File.Delete(Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol", "gone.bin"));

        var run = await _cli.RunAsync(Ct, "partition", "rescan", "local-1", "--adopt-missing-as-deleted");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().Be("imported 0, missing 1, mismatched 0, conflicts 0, stale temporaries 0, trash rebuilt 0");

        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/gone.bin"), Ct);
        stat.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Partition_rescan_with_no_wait_prints_the_job_id()
    {
        var run = await _cli.RunAsync(Ct, "partition", "rescan", "local-1", "--no-wait");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().StartWith("job j_");
    }

    [Fact]
    public async Task Index_rescan_reports_one_line_per_partition()
    {
        await _factory.AddLocalFsPartitionAsync("local-2");
        Drop("vol/one.bin", 8120);

        var run = await _cli.RunAsync(Ct, "index", "rescan");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("local-1: imported 1, missing 0, mismatched 0, conflicts 0, stale temporaries 0, trash rebuilt 0");
        run.Out.Should().Contain("local-2: imported 0, missing 0, mismatched 0, conflicts 0, stale temporaries 0, trash rebuilt 0");
    }

    [Fact]
    public async Task Index_rebuild_rescans_everything_and_says_what_cannot_come_back()
    {
        Drop("vol/one.bin", 8130);

        var run = await _cli.RunAsync(Ct, "index", "rebuild");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("local-1: imported 1, missing 0, mismatched 0, conflicts 0, stale temporaries 0, trash rebuilt 0");
        run.Out.Should().Contain("not recovered: empty folders, dedup references, share links, API keys, rules");
    }

    private void Drop(string relativePath, int seed)
    {
        var file = Path.Combine(
            _factory.PartitionDir("local-1"), "ps-ps", relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, TestData.RandomBytes(512, seed));
    }
}
