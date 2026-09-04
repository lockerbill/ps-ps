namespace Psps.Cli;

/// <summary>Everything the CLI needs from its host, injected so <see cref="Program.RunAsync"/> is testable
/// in-process (contracts.md "CLI shapes"). <see cref="Program.Main"/> builds the default instance; tests build
/// one wired to a <see cref="PspsFactory"/>-backed <see cref="HttpClient"/> and <see cref="StringWriter"/>s.</summary>
public sealed record CliEnvironment(
    TextWriter Out,
    TextWriter Err,
    Func<string, string?, HttpClient> HttpClientFactory,
    string ProfilesPath,
    IReadOnlyDictionary<string, string?> EnvironmentVariables,
    bool IsInteractive,
    Func<Stream> OpenStdout);
