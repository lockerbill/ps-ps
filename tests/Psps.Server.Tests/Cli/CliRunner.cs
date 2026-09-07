using Psps.Cli;
using Psps.Core.Ids;

namespace Psps.Server.Tests.Cli;

/// <summary>One CLI invocation's result.</summary>
internal sealed record CliRun(int Exit, string Out, string Err);

/// <summary>Drives <see cref="Program.RunAsync"/> in process against a real <see cref="PspsFactory"/> server,
/// like <c>CliTests.CliHarness</c> but with the two things M3 needs on top: an explicit
/// <see cref="ResumeStatePath"/> (so a test can inspect the resume-state file, and so two runs can share one)
/// and a <see cref="CancellationToken"/> per run (so a test can interrupt an upload the way Ctrl+C would).</summary>
internal sealed class CliRunner
{
    private readonly Func<string, string?, HttpClient> _httpClientFactory;
    private readonly string _profilesPath = Path.Combine(Path.GetTempPath(), "psps-tests", "cli-profiles-" + Ulid.NewString() + ".toml");

    public CliRunner(Func<string, string?, HttpClient> httpClientFactory, string? resumeStatePath = null)
    {
        _httpClientFactory = httpClientFactory;
        ResumeStatePath = resumeStatePath ?? Path.Combine(Path.GetTempPath(), "psps-tests", "cli-uploads-" + Ulid.NewString() + ".json");
    }

    public CliRunner(PspsFactory factory, string? resumeStatePath = null)
        : this((_, key) => factory.CreateClient(key), resumeStatePath)
    {
    }

    public string ResumeStatePath { get; }

    /// <summary>The process environment the CLI sees. Empty by default; a test that exercises an env-var
    /// fallback (<c>PSPS_S3_SECRET_KEY</c>) writes into it rather than touching the real process
    /// environment, which xUnit would share with every other test running in parallel.</summary>
    public Dictionary<string, string?> EnvironmentVariables { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<CliRun> RunAsync(params string[] args) => RunAsync(CancellationToken.None, args);

    public async Task<CliRun> RunAsync(CancellationToken ct, params string[] args)
    {
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        var stdout = new MemoryStream();

        var env = new CliEnvironment(
            outWriter,
            errWriter,
            _httpClientFactory,
            _profilesPath,
            ResumeStatePath,
            EnvironmentVariables,
            IsInteractive: false,
            () => stdout,
            TextReader.Null);

        var exit = await Program.RunAsync(["--server", "http://test", .. args], env, ct).ConfigureAwait(false);
        return new CliRun(exit, outWriter.ToString(), errWriter.ToString());
    }
}
