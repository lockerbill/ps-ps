using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Ids;

namespace Psps.Server.Tests.Acceptance;

/// <summary>M1 acceptance test (task-8-brief.md, IMPLEMENTATION_PLAN.md "M1 Acceptance"): 1 000 small files in a
/// depth-4 nested local tree, uploaded through one in-process CLI <c>cp -r</c> invocation, listed back with
/// <c>ls -R</c>, downloaded one at a time with <c>cat</c> and hash-compared, and checked against the LocalFs
/// provider's on-disk mirror under <c>ps-ps/vol</c> (CLAUDE.md "files are stored as-is") and the reported
/// <c>usedBytes</c> total.</summary>
public sealed class ThousandFilesTests : IAsyncLifetime
{
    private const int FileCount = 1000;
    private const int MinFileBytes = 1;
    private const int MaxFileBytes = 64 * 1024;
    private const int GenerationSeed = 20260904;

    private readonly Dictionary<string, (long Size, string Sha256Hex)> _expected = new(StringComparer.Ordinal);
    private PspsFactory _factory = null!;
    private string _localRoot = null!;
    private string _profilesPath = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        _profilesPath = Path.Combine(Path.GetTempPath(), "psps-tests", "acceptance-profiles-" + Ulid.NewString() + ".toml");
        _localRoot = GenerateTree();
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        if (Directory.Exists(_localRoot))
        {
            Directory.Delete(_localRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Thousand_files_round_trip_via_cli_and_mirror_the_provider_tree()
    {
        var ct = TestContext.Current.CancellationToken;

        var cp = await RunCliAsync("cp", "-r", _localRoot, "ps:/vol");
        cp.Exit.Should().Be(ExitCodes.Ok, $"cp -r must succeed; stderr: {cp.Err}");

        var ls = await RunCliAsync("ls", "-R", "ps:/vol");
        ls.Exit.Should().Be(ExitCodes.Ok, $"ls -R must succeed; stderr: {ls.Err}");

        var listedFilePaths = ls.Out
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r'))
            .Where(line => !line.EndsWith('/'))
            .ToHashSet(StringComparer.Ordinal);

        var expectedRemotePaths = _expected.Keys.Select(rel => "/vol/" + rel).ToHashSet(StringComparer.Ordinal);
        listedFilePaths.Should().BeEquivalentTo(expectedRemotePaths, "ls -R must list exactly the uploaded files, nothing more or less");

        // Download every file one at a time (via `cat` -> OpenStdout -> a fresh MemoryStream per file) and hash
        // it immediately; the hash is compared and the payload discarded before moving to the next file, so at
        // no point are all 1 000 payloads held in memory at once.
        foreach (var (relativePath, info) in _expected)
        {
            var cat = await RunCliAsync("cat", "ps:/vol/" + relativePath);
            cat.Exit.Should().Be(ExitCodes.Ok, $"cat of '{relativePath}' must succeed; stderr: {cat.Err}");

            var actualSha256Hex = Convert.ToHexStringLower(SHA256.HashData(cat.Stdout));
            actualSha256Hex.Should().Be(info.Sha256Hex, $"downloaded bytes for '{relativePath}' must match the generated content exactly");
        }

        AssertProviderMirrorsTree();

        using var client = _factory.CreateClient();
        using var statusResponse = await client.GetAsync("/v1/status", ct);
        statusResponse.EnsureSuccessStatusCode();
        var status = await statusResponse.Content.ReadFromJsonAsync<JsonElement>(ct);
        var usedBytes = status.GetProperty("totals").GetProperty("usedBytes").GetInt64();
        usedBytes.Should().Be(_expected.Values.Sum(v => v.Size), "reported usedBytes must equal the sum of every uploaded file's size");
    }

    /// <summary>Walks the LocalFs partition's on-disk mirror (<c>&lt;PartitionDir&gt;/ps-ps/vol</c>) and asserts
    /// its relative file paths and sizes are exactly the generated set — no extra files, no leftovers.</summary>
    private void AssertProviderMirrorsTree()
    {
        var mirrorRoot = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol");
        Directory.Exists(mirrorRoot).Should().BeTrue($"the provider mirror directory '{mirrorRoot}' must exist");

        var actualFiles = Directory.EnumerateFiles(mirrorRoot, "*", SearchOption.AllDirectories)
            .ToDictionary(
                path => ToSlashPath(Path.GetRelativePath(mirrorRoot, path)),
                path => new FileInfo(path).Length,
                StringComparer.Ordinal);

        actualFiles.Keys.Should().BeEquivalentTo(_expected.Keys, "the provider mirror must contain exactly the uploaded files, nothing more or less");
        foreach (var (relativePath, info) in _expected)
        {
            actualFiles[relativePath].Should().Be(info.Size, $"mirrored file '{relativePath}' must have the same size as the uploaded content");
        }
    }

    /// <summary>Generates 1 000 files of 1-64 KiB from a single seeded <see cref="Random"/> (so the whole tree
    /// is deterministic run to run), distributed round-robin across a depth-4 tree (<c>d0..d9/d0..d9/d0..d9/</c>,
    /// one file per leaf directory since 10*10*10 == <see cref="FileCount"/>). Records each relative path's size
    /// and SHA-256 in <see cref="_expected"/> for later comparison.</summary>
    private string GenerateTree()
    {
        var root = Path.Combine(Path.GetTempPath(), "psps-tests", "thousand-" + Ulid.NewString());
        Directory.CreateDirectory(root);

        var random = new Random(GenerationSeed);
        for (var i = 0; i < FileCount; i++)
        {
            var d1 = i / 100 % 10;
            var d2 = i / 10 % 10;
            var d3 = i % 10;
            var dirPath = Path.Combine(root, $"d{d1}", $"d{d2}", $"d{d3}");
            Directory.CreateDirectory(dirPath);

            var size = random.Next(MinFileBytes, MaxFileBytes + 1);
            var bytes = new byte[size];
            random.NextBytes(bytes);

            var fileName = $"f{i}.bin";
            File.WriteAllBytes(Path.Combine(dirPath, fileName), bytes);

            var relativePath = $"d{d1}/d{d2}/d{d3}/{fileName}";
            _expected[relativePath] = (size, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }

        return root;
    }

    private static string ToSlashPath(string relative) =>
        relative.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');

    /// <summary>Drives <see cref="Program.RunAsync"/> in-process against <see cref="_factory"/>, mirroring
    /// <c>CliTests.CliHarness</c> (task-7-brief.md): <c>--server http://test</c> satisfies connection resolution
    /// while <see cref="CliEnvironment.HttpClientFactory"/> actually reaches the factory, and stdout bytes are
    /// captured via <see cref="CliEnvironment.OpenStdout"/> for <c>cat</c>.</summary>
    private async Task<CliResult> RunCliAsync(params string[] args)
    {
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        var stdout = new MemoryStream();

        var env = new CliEnvironment(
            outWriter,
            errWriter,
            (_, key) => _factory.CreateClient(key),
            _profilesPath,
            _profilesPath + ".uploads.json",
            new Dictionary<string, string?>(StringComparer.Ordinal),
            IsInteractive: false,
            () => stdout,
            TextReader.Null);

        var fullArgs = new[] { "--server", "http://test" }.Concat(args).ToArray();
        var exit = await Program.RunAsync(fullArgs, env).ConfigureAwait(false);
        return new CliResult(exit, outWriter.ToString(), errWriter.ToString(), stdout.ToArray());
    }

    private sealed record CliResult(int Exit, string Out, string Err, byte[] Stdout);
}
