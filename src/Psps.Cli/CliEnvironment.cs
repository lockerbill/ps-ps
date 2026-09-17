using Psps.Core.Abstractions.Storage;

namespace Psps.Cli;

/// <summary>Everything the CLI needs from its host, injected so <see cref="Program.RunAsync"/> is testable
/// in-process (contracts.md "CLI shapes"). <see cref="Program.Main"/> builds the default instance; tests build
/// one wired to a <see cref="PspsFactory"/>-backed <see cref="HttpClient"/> and <see cref="StringWriter"/>s.
/// <see cref="In"/> and <see cref="EditorLauncher"/> back <c>psps rules edit</c> (M2 task 4): <see cref="In"/>
/// is read for the interactive "edit again?" prompt, and <see cref="EditorLauncher"/> — given the temp file
/// path, returning the child process's exit code — is null in production (the command falls back to launching
/// <c>$EDITOR</c>/<c>%EDITOR%</c> itself) but a fake in tests that rewrites the file without spawning anything.
/// <see cref="ResumeStatePath"/> is the <c>uploads.json</c> file where <c>cp</c> records in-flight resumable
/// uploads (DS §11) — a real per-user cache path in production (<see cref="Psps.Cli.ResumeState.DefaultPath"/>),
/// a temp file in tests. <see cref="AdapterFactories"/> overrides the adapter factories
/// <c>psps index restore</c> builds its temporary adapter with (DS §11) — null in production, where the real
/// LocalFs and S3 factories are used, and a recording fake in tests that assert what the credentials on the
/// command line turned into.</summary>
public sealed record CliEnvironment(
    TextWriter Out,
    TextWriter Err,
    Func<string, string?, HttpClient> HttpClientFactory,
    string ProfilesPath,
    string ResumeStatePath,
    IReadOnlyDictionary<string, string?> EnvironmentVariables,
    bool IsInteractive,
    Func<Stream> OpenStdout,
    TextReader In,
    Func<string, Task<int>>? EditorLauncher = null,
    IReadOnlyList<IStorageAdapterFactory>? AdapterFactories = null);
