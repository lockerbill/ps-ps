using FluentAssertions;
using Psps.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps scrub</c>, <c>psps integrity list</c> and <c>psps status --integrity</c> (FS §17). A
/// scrub is always a job, so the command waits for it by default and reports the counts the SERVER
/// published — never a number the client made up.</summary>
public sealed class ScrubCommandTests : IAsyncLifetime
{
    private const string Corrupted = "/vol/c2.bin";

    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        _cli = new CliRunner(_factory);

        using var client = _factory.CreateClient();
        for (var i = 0; i < 5; i++)
        {
            using var response = await client.PutContentAsync(
                $"/vol/c{i}.bin", TestData.RandomBytes(2048, seed: 500 + i), ct: TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
        }

        // One byte flipped on disk, same length: only a full scrub can see it.
        var file = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol", "c2.bin");
        var bytes = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
        bytes[1000] ^= 0xFF;
        await File.WriteAllBytesAsync(file, bytes, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Scrub_waits_for_the_job_and_prints_what_it_found()
    {
        var run = await _cli.RunAsync(Ct, "scrub", "--level", "full");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().Be("checked 5, ok 4, hash-mismatch 1");
    }

    [Fact]
    public async Task Integrity_list_shows_the_damaged_file_by_path()
    {
        (await _cli.RunAsync(Ct, "scrub", "--level", "full")).Exit.Should().Be(ExitCodes.Ok);

        var run = await _cli.RunAsync(Ct, "integrity", "list");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("STATUS").And.Contain("PARTITION").And.Contain("SHA256").And.Contain("PATHS");
        run.Out.Should().Contain("hash-mismatch").And.Contain("local-1").And.Contain(Corrupted);
    }

    [Fact]
    public async Task Status_with_integrity_prints_the_counts_line()
    {
        (await _cli.RunAsync(Ct, "scrub", "--level", "full")).Exit.Should().Be(ExitCodes.Ok);

        var run = await _cli.RunAsync(Ct, "status", "--integrity");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("integrity: ok 4, missing 0, size-mismatch 0, hash-mismatch 1, unverifiable 0");
    }

    [Fact]
    public async Task No_wait_prints_the_job_id_and_returns_at_once()
    {
        var run = await _cli.RunAsync(Ct, "scrub", "--no-wait");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().StartWith("job j_");
    }

    [Fact]
    public async Task A_level_nobody_implements_is_a_usage_error_before_any_request()
    {
        var run = await _cli.RunAsync(Ct, "scrub", "--level", "deep");

        run.Exit.Should().Be(ExitCodes.Usage);
        run.Err.Should().Contain("deep");
    }
}
