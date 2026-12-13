using System.Text;
using Psps.Cli;
using Psps.Core.Abstractions.Storage;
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
    private LiveWriter _out = new();
    private LiveWriter _err = new();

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

    /// <summary>Replaces the adapter factories the one command that runs an adapter in-process —
    /// <c>psps index restore</c> (FS §11) — builds with. Null (the default) leaves the CLI's real LocalFs and
    /// S3 factories in place; a test that asserts what provider CREDENTIALS on the command line turned into
    /// puts a recording factory here rather than reaching a real bucket.</summary>
    public IReadOnlyList<IStorageAdapterFactory>? AdapterFactories { get; set; }

    /// <summary>Everything the run in progress has written to stdout and stderr RIGHT NOW.
    /// <see cref="RunAsync(string[])"/> only returns once the command is over, which is no use to a test that
    /// has to act on something the command printed before it blocked — <c>partition add gdrive
    /// --no-browser</c> prints the authorisation URL and then waits for the browser to call its loopback
    /// listener back, and the test IS the browser.</summary>
    public string LiveOutput => _out + _err.ToString();

    /// <summary>Polls <see cref="LiveOutput"/> until it contains <paramref name="marker"/> and returns it, so
    /// a test can read a line the still-running command has printed.</summary>
    public async Task<string> WaitForOutputAsync(string marker, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var text = LiveOutput;
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                return text;
            }

            await Task.Delay(20, ct).ConfigureAwait(false);
        }

        throw new TimeoutException($"The CLI did not print '{marker}' within 30 seconds. Output so far: {LiveOutput}");
    }

    public Task<CliRun> RunAsync(params string[] args) => RunAsync(CancellationToken.None, args);

    public async Task<CliRun> RunAsync(CancellationToken ct, params string[] args)
    {
        // Assigned before the first await, so a caller that starts the run and immediately polls LiveOutput
        // never reads the previous run's output.
        var outWriter = new LiveWriter();
        var errWriter = new LiveWriter();
        _out = outWriter;
        _err = errWriter;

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
            TextReader.Null,
            EditorLauncher: null,
            AdapterFactories);

        var exit = await Program.RunAsync(["--server", "http://test", .. args], env, ct).ConfigureAwait(false);
        return new CliRun(exit, outWriter.ToString(), errWriter.ToString());
    }

    /// <summary>A <see cref="StringWriter"/> that can be read while it is still being written to: the CLI
    /// writes on its own thread and the test reads from another.</summary>
    private sealed class LiveWriter : TextWriter
    {
        private readonly StringBuilder _text = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_text)
            {
                _text.Append(value);
            }
        }

        public override void Write(string? value)
        {
            lock (_text)
            {
                _text.Append(value);
            }
        }

        public override string ToString()
        {
            lock (_text)
            {
                return _text.ToString();
            }
        }
    }
}
