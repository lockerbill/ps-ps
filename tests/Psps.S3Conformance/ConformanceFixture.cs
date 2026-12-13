using System.Globalization;
using System.Text;
using System.Text.Json;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Server.Tests;

namespace Psps.S3Conformance;

/// <summary>One real ps-ps server, three LocalFs partitions and one <c>rw</c> S3 credential, shared by every
/// conformance class: the tools under test are slow enough that a server per class would dominate the run,
/// and each class works in a bucket of its own so they never collide.
///
/// <para>Kestrel binds <c>0.0.0.0</c> here (<see cref="PspsFactoryOptions.ListenAllInterfaces"/>) because a
/// container reaches the host through <c>host.docker.internal</c>, which resolves to the Docker gateway
/// address and not to loopback. <see cref="WorkDir"/> is bind-mounted into every tool container as
/// <c>/data</c>, so a test names its files the same way whichever runner executes.</para></summary>
public sealed class ConformanceFixture : IAsyncLifetime
{
    /// <summary>The name a container uses for the machine the daemon runs on. Docker Desktop provides it;
    /// on a plain Linux daemon <c>DockerRunner</c> adds it as an extra host mapped to <c>host-gateway</c>.</summary>
    public const string ContainerHost = "host.docker.internal";

    /// <summary>The empty directory rclone is asked to mirror with <c>--create-empty-src-dirs</c>. rclone's
    /// S3 backend leaves directory markers alone by default, so it never appears on the remote — the flag is
    /// there because a real <c>rclone sync</c> invocation carries it, not because we assert on the result.</summary>
    public const string EmptySourceFolder = "empty-folder";

    private PspsFactory _factory = null!;

    /// <summary>The 30 files (FS §20 scenario 3) every tool is asked to move: the edge sizes (0, 1 byte,
    /// 4 KiB, 1 MiB), one 12 MiB file that forces a 3-part multipart upload at rclone's 5 MiB chunk size, a
    /// name with spaces, a name outside ASCII, and two levels of nesting.</summary>
    public static IReadOnlyList<SeedFile> SourceFiles { get; } = BuildSourceSpec();

    /// <summary>The host directory bind-mounted at <c>/data</c>: rclone's config, the seeded tree, and
    /// everywhere the tools are told to download to.</summary>
    public string WorkDir { get; private set; } = "";

    public string AccessKeyId { get; private set; } = "";

    public string SecretAccessKey { get; private set; } = "";

    /// <summary>The port Kestrel bound, shared by both endpoint spellings below.</summary>
    public int Port => _factory.PublicPort;

    /// <summary>What a tool running in this process must be pointed at.</summary>
    public string LocalEndpoint => $"http://127.0.0.1:{Port}";

    /// <summary>What a tool running in a container must be pointed at.</summary>
    public string ContainerEndpoint => $"http://{ContainerHost}:{Port}";

    /// <summary>How the tools actually ran, once anything has run — recorded for the task report.</summary>
    public string LastRunnerDescription { get; private set; } = "(nothing has run)";

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.ListenAllInterfaces = true;
        });

        // Three LocalFs partitions, as DS §14's integration row prescribes: placement spreads the seeded
        // tree over them, so the tools are exercised against a namespace that is genuinely stitched together
        // from more than one provider rather than a single directory.
        await _factory.AddLocalFsPartitionAsync("local-2");
        await _factory.AddLocalFsPartitionAsync("local-3");

        (AccessKeyId, SecretAccessKey) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);

        WorkDir = Path.Combine(Path.GetTempPath(), "psps-conformance", Ulid.NewString());
        Directory.CreateDirectory(WorkDir);
        SeedSourceTree();
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        TryDeleteWorkDir();
    }

    /// <summary>The runner for <paramref name="tool"/>: an installed binary when there is one, otherwise a
    /// container — after proving a container can reach this server. When it cannot, the calling test skips
    /// with the reason, unless <c>PSPS_REQUIRE_DOCKER=1</c> says a missing Docker must be a failure.</summary>
    public async Task<IToolRunner> RequireRunnerAsync(ConformanceTool tool)
    {
        var binary = ToolRunners.FindOnPath(ToolRunners.ExecutableName(tool));
        if (binary is not null)
        {
            var local = new LocalBinaryRunner(binary, WorkDir, LocalEndpoint);
            LastRunnerDescription = local.Description;
            return local;
        }

        var reachable = await Reachability.ProbeAsync(Port);
        if (!reachable.Ok)
        {
            var reason = $"{ToolRunners.ExecutableName(tool)} is not on PATH and {reachable.Reason}";
            if (Environment.GetEnvironmentVariable("PSPS_REQUIRE_DOCKER") == "1")
            {
                Assert.Fail(reason);
            }

            Assert.Skip(reason);
        }

        var runner = new DockerRunner(ToolRunners.Image(tool), WorkDir, ContainerEndpoint);
        LastRunnerDescription = runner.Description;
        return runner;
    }

    /// <summary>The original paths of the trash entries under <paramref name="pathPrefix"/> (FS §7), read
    /// through the REST surface with the admin key. Every S3 delete is an ordinary ps-ps delete, so a
    /// conformance fact that removes objects can check they went to the trash rather than to the provider's
    /// delete call.</summary>
    public async Task<IReadOnlyList<string>> TrashedPathsAsync(string pathPrefix, CancellationToken ct)
    {
        using var rest = _factory.CreateClient();
        using var response = await rest.GetAsync(
            new Uri($"/v1/trash?limit=1000&pathPrefix={Uri.EscapeDataString(pathPrefix)}", UriKind.Relative),
            ct);
        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return
        [
            .. json.RootElement.GetProperty("items")
                .EnumerateArray()
                .Select(e => e.GetProperty("originalPath").GetString()!)
        ];
    }

    /// <summary>Empties the trash (<c>olderThan: PT0S</c>) so the shared fixture does not carry one class's
    /// deleted bytes into the next one's partition accounting.</summary>
    public async Task PurgeTrashAsync(CancellationToken ct)
    {
        using var rest = _factory.CreateClient();
        using var content = new StringContent("""{"olderThan":"PT0S"}""", Encoding.UTF8, "application/json");
        using var response = await rest.PostAsync(new Uri("/v1/trash/purge", UriKind.Relative), content, ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>An absolute host path under <see cref="WorkDir"/> for a <c>/data</c>-rooted name.</summary>
    public string HostPath(string relative) =>
        Path.Combine(WorkDir, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Compares two directory trees file by file, streaming: the seeded tree alone is 13 MiB and a
    /// downloaded 100 MiB object is compared the same way, so nothing here reads a file into memory.
    /// Directories are not compared — rclone and aws-cli both drop empty ones (see
    /// <see cref="EmptySourceFolder"/>).</summary>
    public static void AssertFilesIdentical(string expectedRoot, string actualRoot, IEnumerable<string> relativePaths)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);

        foreach (var relative in relativePaths)
        {
            var expected = Path.Combine(expectedRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            var actual = Path.Combine(actualRoot, relative.Replace('/', Path.DirectorySeparatorChar));

            Assert.True(File.Exists(actual), $"'{relative}' is missing from {actualRoot}");
            AssertBytesIdentical(expected, actual, relative);
        }
    }

    /// <summary>Byte-for-byte comparison of two files, 1 MiB at a time.</summary>
    public static void AssertBytesIdentical(string expectedPath, string actualPath, string what)
    {
        var expectedInfo = new FileInfo(expectedPath);
        var actualInfo = new FileInfo(actualPath);
        Assert.True(
            expectedInfo.Length == actualInfo.Length,
            $"'{what}' is {actualInfo.Length} bytes, expected {expectedInfo.Length}");

        using var expected = File.OpenRead(expectedPath);
        using var actual = File.OpenRead(actualPath);

        var expectedBuffer = new byte[1024 * 1024];
        var actualBuffer = new byte[expectedBuffer.Length];
        long offset = 0;

        while (true)
        {
            var read = expected.ReadAtLeast(expectedBuffer, expectedBuffer.Length, throwOnEndOfStream: false);
            actual.ReadExactly(actualBuffer, 0, read);
            if (read == 0)
            {
                return;
            }

            Assert.True(
                expectedBuffer.AsSpan(0, read).SequenceEqual(actualBuffer.AsSpan(0, read)),
                $"'{what}' differs from the source within the {read} bytes at offset {offset}");
            offset += read;
        }
    }

    /// <summary>One seeded file: where it goes, how big it is, and the modification time rclone is expected
    /// to carry across in <c>x-amz-meta-mtime</c> and read back in <c>rclone lsl</c>.</summary>
    public sealed record SeedFile(string RelativePath, int Size, DateTime ModifiedUtc);

    private static IReadOnlyList<SeedFile> BuildSourceSpec()
    {
        const int KiB = 1024;
        const int MiB = 1024 * 1024;

        // A name outside ASCII, written as escapes so the bytes on disk do not depend on how this source
        // file is encoded or normalised (ADR-0015: the server stores names in NFC, and these are NFC).
        const string UnicodeName = "Ünïcødé-文件.txt";

        (string Path, int Size)[] named =
        [
            ("empty.bin", 0),
            ("one-byte.bin", 1),
            ("four-kib.bin", 4 * KiB),
            ("a file with spaces.bin", 4 * KiB),
            (UnicodeName, 3 * KiB),
            ("one-mib.bin", MiB),
            ("twelve-mib.bin", 12 * MiB),
            ("docs/readme.txt", 321),
            ("docs/notes with spaces.txt", 4 * KiB),
            ("sub/level-1.bin", KiB),
            ("sub/deeper/level-2.bin", 2 * KiB),
            ("sub/deeper/level-2-empty.bin", 0),
        ];

        var start = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var files = new List<SeedFile>();

        foreach (var (path, size) in named)
        {
            files.Add(new SeedFile(path, size, start.AddMinutes(files.Count)));
        }

        while (files.Count < 30)
        {
            var index = files.Count;
            files.Add(new SeedFile(
                string.Create(CultureInfo.InvariantCulture, $"bulk/file-{index:00}.bin"),
                (index * 37) % 5000,
                start.AddMinutes(index)));
        }

        return files;
    }

    private void SeedSourceTree()
    {
        var source = Path.Combine(WorkDir, "src");
        Directory.CreateDirectory(Path.Combine(source, EmptySourceFolder));

        for (var index = 0; index < SourceFiles.Count; index++)
        {
            var spec = SourceFiles[index];
            var path = Path.Combine(source, spec.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteDeterministic(path, spec.Size, index);
            File.SetLastWriteTimeUtc(path, spec.ModifiedUtc);
        }
    }

    /// <summary>Writes <paramref name="size"/> bytes derived from <paramref name="seed"/> — different per
    /// file, so dedup (FS §8.1) never collapses two of them into one blob and hides a placement bug, and
    /// reproducible, so a failing comparison can be reasoned about.</summary>
    internal static void WriteDeterministic(string path, long size, int seed)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        var random = new Random(seed);
        var buffer = new byte[64 * 1024];
        var remaining = size;

        while (remaining > 0)
        {
            random.NextBytes(buffer);
            var chunk = (int)Math.Min(buffer.Length, remaining);
            stream.Write(buffer, 0, chunk);
            remaining -= chunk;
        }
    }

    private void TryDeleteWorkDir()
    {
        try
        {
            if (Directory.Exists(WorkDir))
            {
                Directory.Delete(WorkDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // A container that has just exited can still hold the bind mount open for a moment. Leaving a
            // temp directory behind is not worth failing the whole collection's teardown over.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Every conformance class shares the one server and runs one at a time: the tools move hundreds of
/// megabytes and <c>TransferUtilityTests</c> measures the process's peak working set, which a concurrent
/// class would make meaningless.</summary>
[CollectionDefinition(ConformanceCollection.Name, DisableParallelization = true)]
public sealed class ConformanceCollection : ICollectionFixture<ConformanceFixture>
{
    public const string Name = "s3-conformance";
}
