using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Ids;

namespace Psps.Server.Tests.Cli;

/// <summary>End-to-end CLI tests (task-7-brief.md): drives <see cref="Program.RunAsync"/> in-process against a
/// real <see cref="PspsFactory"/> server, through a <see cref="CliEnvironment"/> whose
/// <see cref="CliEnvironment.HttpClientFactory"/> hands back <c>factory.CreateClient(key)</c> (the server URL
/// argument is ignored — a sentinel "http://test" satisfies connection resolution) and whose
/// <see cref="TextWriter"/>s are <see cref="StringWriter"/>s so output can be asserted precisely.</summary>
public sealed class CliTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliHarness _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        _cli = new CliHarness(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Mkdir_creates_a_folder()
    {
        var result = await _cli.RunAsync("mkdir", "ps:/vol");
        result.Exit.Should().Be(ExitCodes.Ok);
        result.Out.Should().Contain("created");

        var stat = await _cli.RunAsync("stat", "ps:/vol");
        stat.Exit.Should().Be(ExitCodes.Ok);
        stat.Out.Should().Contain("kind: folder");
    }

    [Fact]
    public async Task Mkdir_is_idempotent()
    {
        (await _cli.RunAsync("mkdir", "ps:/vol")).Exit.Should().Be(ExitCodes.Ok);
        var second = await _cli.RunAsync("mkdir", "ps:/vol");
        second.Exit.Should().Be(ExitCodes.Ok);
        second.Out.Should().Contain("already exists");
    }

    [Fact]
    public async Task Cp_uploads_a_local_file_to_a_remote_path()
    {
        var bytes = RandomBytes(64 * 1024);
        var localFile = WriteTempFile(bytes);
        try
        {
            var cp = await _cli.RunAsync("cp", localFile, "ps:/vol/upload.bin");
            cp.Exit.Should().Be(ExitCodes.Ok);

            using var raw = _factory.CreateClient();
            var downloaded = await raw.GetByteArrayAsync("/v1/files/content?path=" + Uri.EscapeDataString("/vol/upload.bin"), TestContext.Current.CancellationToken);
            downloaded.Should().Equal(bytes);
        }
        finally
        {
            File.Delete(localFile);
        }
    }

    [Fact]
    public async Task Ls_lists_top_level_folders()
    {
        await _cli.RunAsync("mkdir", "ps:/photos");
        var ls = await _cli.RunAsync("ls", "ps:/");
        ls.Exit.Should().Be(ExitCodes.Ok);
        ls.Out.Should().Contain("photos/");
    }

    [Fact]
    public async Task Ls_long_form_prints_size_mtime_and_name_columns()
    {
        var bytes = RandomBytes(1024);
        await UploadBytesAsync("/vol/sized.bin", bytes);

        var ls = await _cli.RunAsync("ls", "-l", "ps:/vol");
        ls.Exit.Should().Be(ExitCodes.Ok);
        ls.Out.Should().Contain("1024");
        ls.Out.Should().Contain("sized.bin");
    }

    [Fact]
    public async Task Ls_recursive_prints_full_paths()
    {
        await UploadBytesAsync("/vol/nested/deep.bin", RandomBytes(16));

        var ls = await _cli.RunAsync("ls", "-R", "ps:/vol");
        ls.Exit.Should().Be(ExitCodes.Ok);
        ls.Out.Should().Contain("/vol/nested/deep.bin");
    }

    [Fact]
    public async Task Stat_prints_key_value_metadata()
    {
        await UploadBytesAsync("/vol/stat-me.bin", RandomBytes(32));

        var stat = await _cli.RunAsync("stat", "ps:/vol/stat-me.bin");
        stat.Exit.Should().Be(ExitCodes.Ok);
        stat.Out.Should().Contain("path: /vol/stat-me.bin");
        stat.Out.Should().Contain("kind: file");
        stat.Out.Should().Contain("size: 32");
    }

    [Fact]
    public async Task Cat_writes_exact_bytes_to_stdout()
    {
        var bytes = RandomBytes(4096);
        await UploadBytesAsync("/vol/cat-me.bin", bytes);

        var result = await _cli.RunAsync("cat", "ps:/vol/cat-me.bin");
        result.Exit.Should().Be(ExitCodes.Ok);
        result.Stdout.Should().Equal(bytes);
    }

    [Fact]
    public async Task Mv_moves_a_file()
    {
        await UploadBytesAsync("/vol/before.bin", RandomBytes(16));

        var mv = await _cli.RunAsync("mv", "ps:/vol/before.bin", "ps:/vol/after.bin");
        mv.Exit.Should().Be(ExitCodes.Ok);

        (await _cli.RunAsync("stat", "ps:/vol/before.bin")).Exit.Should().Be(ExitCodes.NotFound);
        (await _cli.RunAsync("stat", "ps:/vol/after.bin")).Exit.Should().Be(ExitCodes.Ok);
    }

    [Fact]
    public async Task Cp_downloads_a_remote_file_to_a_local_path()
    {
        var bytes = RandomBytes(8192);
        await UploadBytesAsync("/vol/download-me.bin", bytes);

        var localDir = Path.Combine(Path.GetTempPath(), "psps-tests", "cli-local-" + Ulid.NewString());
        Directory.CreateDirectory(localDir);
        var localFile = Path.Combine(localDir, "downloaded.bin");
        try
        {
            var cp = await _cli.RunAsync("cp", "ps:/vol/download-me.bin", localFile);
            cp.Exit.Should().Be(ExitCodes.Ok);
            File.ReadAllBytes(localFile).Should().Equal(bytes);
        }
        finally
        {
            Directory.Delete(localDir, recursive: true);
        }
    }

    [Fact]
    public async Task Cp_recursive_round_trips_a_local_tree_through_remote_and_back()
    {
        var root = Path.Combine(Path.GetTempPath(), "psps-tests", "cli-tree-" + Ulid.NewString());
        var srcDir = Path.Combine(root, "src", "tree");
        Directory.CreateDirectory(Path.Combine(srcDir, "sub"));

        var fileA = RandomBytes(2048);
        var fileB = RandomBytes(500);
        File.WriteAllBytes(Path.Combine(srcDir, "a.bin"), fileA);
        File.WriteAllBytes(Path.Combine(srcDir, "sub", "b.bin"), fileB);

        try
        {
            // "ps:/treeup" does not exist yet, so cp -r renames into it (standard cp -r semantics): contents
            // of srcDir land directly under /treeup, not /treeup/tree.
            var up = await _cli.RunAsync("cp", "-r", srcDir, "ps:/treeup");
            up.Exit.Should().Be(ExitCodes.Ok);

            var down = await _cli.RunAsync("cp", "-r", "ps:/treeup", Path.Combine(root, "down"));
            down.Exit.Should().Be(ExitCodes.Ok);

            File.ReadAllBytes(Path.Combine(root, "down", "a.bin")).Should().Equal(fileA);
            File.ReadAllBytes(Path.Combine(root, "down", "sub", "b.bin")).Should().Equal(fileB);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Cp_upload_with_sha256_sends_a_hash_the_server_accepts_and_returns()
    {
        var bytes = RandomBytes(4096);
        var localFile = WriteTempFile(bytes);
        try
        {
            var cp = await _cli.RunAsync("cp", "--sha256", localFile, "ps:/vol/upload-sha.bin");
            cp.Exit.Should().Be(ExitCodes.Ok);

            using var raw = _factory.CreateClient();
            using var response = await raw.GetAsync(
                "/v1/files/stat?path=" + Uri.EscapeDataString("/vol/upload-sha.bin"),
                TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

            var expected = Convert.ToHexStringLower(SHA256.HashData(bytes));
            doc.RootElement.GetProperty("sha256").GetString().Should().Be(expected);
        }
        finally
        {
            File.Delete(localFile);
        }
    }

    [Fact]
    public async Task Cp_download_with_sha256_succeeds_when_the_hash_matches()
    {
        var bytes = RandomBytes(2048);
        await UploadBytesAsync("/vol/sha-ok.bin", bytes);

        var localDir = Path.Combine(Path.GetTempPath(), "psps-tests", "cli-local-" + Ulid.NewString());
        Directory.CreateDirectory(localDir);
        var localFile = Path.Combine(localDir, "sha-ok.bin");
        try
        {
            var cp = await _cli.RunAsync("cp", "--sha256", "ps:/vol/sha-ok.bin", localFile);
            cp.Exit.Should().Be(ExitCodes.Ok);
            File.ReadAllBytes(localFile).Should().Equal(bytes);
        }
        finally
        {
            Directory.Delete(localDir, recursive: true);
        }
    }

    [Fact]
    public async Task Cp_download_with_sha256_mismatch_exits_generic_and_leaves_no_file()
    {
        // A real ps-ps server never serves a body whose bytes disagree with its own X-Psps-Sha256 header, so
        // the mismatch path is driven through a stub HttpMessageHandler that deliberately does exactly that —
        // this is what task-7-report.md's "fix round 1" review asked for in place of trying to corrupt a real
        // server response.
        var content = RandomBytes(1024);
        var wrongSha = Convert.ToHexStringLower(SHA256.HashData(RandomBytes(1024)));
        using var httpClient = new HttpClient(new SingleFileFakeHandler("/vol/bad.bin", content, wrongSha)) { BaseAddress = new Uri("http://fake-test/") };
        var harness = new CliHarness((_, _) => httpClient);

        var localDir = Path.Combine(Path.GetTempPath(), "psps-tests", "cli-local-" + Ulid.NewString());
        Directory.CreateDirectory(localDir);
        var localFile = Path.Combine(localDir, "bad.bin");
        try
        {
            var result = await harness.RunAsync("cp", "--sha256", "ps:/vol/bad.bin", localFile);
            result.Exit.Should().Be(ExitCodes.Generic);
            result.Err.Should().Contain("sha256 mismatch");
            File.Exists(localFile).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(localDir, recursive: true);
        }
    }

    [Fact]
    public async Task Cp_recursive_download_with_sha256_mismatch_reports_and_removes_the_file()
    {
        var content = RandomBytes(512);
        var wrongSha = Convert.ToHexStringLower(SHA256.HashData(RandomBytes(512)));
        using var httpClient = new HttpClient(new FolderFakeHandler("/vol", "bad.bin", content, wrongSha)) { BaseAddress = new Uri("http://fake-test/") };
        var harness = new CliHarness((_, _) => httpClient);

        var localDir = Path.Combine(Path.GetTempPath(), "psps-tests", "cli-local-" + Ulid.NewString());
        try
        {
            var result = await harness.RunAsync("cp", "-r", "--sha256", "ps:/vol", localDir);
            result.Exit.Should().Be(ExitCodes.Generic);
            result.Err.Should().Contain("sha256 mismatch");
            File.Exists(Path.Combine(localDir, "bad.bin")).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(localDir))
            {
                Directory.Delete(localDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Rm_deletes_a_file()
    {
        await UploadBytesAsync("/vol/delete-me.bin", RandomBytes(16));

        var rm = await _cli.RunAsync("rm", "ps:/vol/delete-me.bin");
        rm.Exit.Should().Be(ExitCodes.Ok);

        (await _cli.RunAsync("stat", "ps:/vol/delete-me.bin")).Exit.Should().Be(ExitCodes.NotFound);
    }

    [Fact]
    public async Task Json_flag_produces_parseable_json()
    {
        await UploadBytesAsync("/vol/json-me.bin", RandomBytes(8));

        var result = await _cli.RunAsync("stat", "--json", "ps:/vol/json-me.bin");
        result.Exit.Should().Be(ExitCodes.Ok);
        var act = () => JsonDocument.Parse(result.Out);
        act.Should().NotThrow();
    }

    [Fact]
    public async Task Stat_on_a_missing_path_exits_3()
    {
        var result = await _cli.RunAsync("stat", "ps:/vol/does-not-exist.bin");
        result.Exit.Should().Be(ExitCodes.NotFound);
    }

    [Fact]
    public async Task A_bad_key_exits_6()
    {
        var result = await _cli.RunAsync("status", "--key", "not-a-real-key");
        result.Exit.Should().Be(ExitCodes.Auth);
    }

    [Fact]
    public async Task An_unknown_option_exits_2()
    {
        var result = await _cli.RunAsync("ls", "--not-a-real-option");
        result.Exit.Should().Be(ExitCodes.Usage);
    }

    [Fact]
    public async Task Partition_add_list_show_remove_round_trip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "psps-tests", "cli-partition-" + Ulid.NewString());
        Directory.CreateDirectory(dir);
        try
        {
            var add = await _cli.RunAsync("partition", "add", "localfs", "--name", "cli-part", "--path", dir, "--capacity", "10MiB");
            add.Exit.Should().Be(ExitCodes.Ok);
            add.Out.Should().Contain("cli-part");

            var list = await _cli.RunAsync("partition", "list");
            list.Exit.Should().Be(ExitCodes.Ok);
            list.Out.Should().Contain("cli-part");

            var show = await _cli.RunAsync("partition", "show", "cli-part");
            show.Exit.Should().Be(ExitCodes.Ok);
            show.Out.Should().Contain("name: cli-part");
            show.Out.Should().Contain("provider: localfs");

            var remove = await _cli.RunAsync("partition", "remove", "cli-part");
            remove.Exit.Should().Be(ExitCodes.Ok);

            var showAfter = await _cli.RunAsync("partition", "show", "cli-part");
            showAfter.Exit.Should().Be(ExitCodes.NotFound);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Auth_key_create_prints_a_token_once_and_list_shows_only_the_prefix()
    {
        var create = await _cli.RunAsync("auth", "key", "create", "--name", "cli-created", "--scope", "ro");
        create.Exit.Should().Be(ExitCodes.Ok);
        create.Out.Should().Contain("psps_");

        var list = await _cli.RunAsync("auth", "key", "list");
        list.Exit.Should().Be(ExitCodes.Ok);
        list.Out.Should().Contain("cli-created");
        list.Out.Should().NotContain("psps_");
    }

    [Fact]
    public async Task Auth_key_revoke_marks_a_key_revoked()
    {
        var create = await _cli.RunAsync("auth", "key", "create", "--name", "to-revoke", "--scope", "ro", "--json");
        create.Exit.Should().Be(ExitCodes.Ok);
        using var doc = JsonDocument.Parse(create.Out);
        var id = doc.RootElement.GetProperty("key").GetProperty("id").GetString()!;

        var revoke = await _cli.RunAsync("auth", "key", "revoke", id);
        revoke.Exit.Should().Be(ExitCodes.Ok);

        var list = await _cli.RunAsync("auth", "key", "list", "--json");
        using var listDoc = JsonDocument.Parse(list.Out);
        var revoked = listDoc.RootElement.EnumerateArray().First(e => e.GetProperty("id").GetString() == id);
        revoked.GetProperty("revokedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Auth_key_create_with_data_dir_bootstraps_without_contacting_a_server()
    {
        // A fresh data directory, not the running factory's own — the factory's server keeps its psps.db
        // open for the lifetime of the test class, and a second concurrent SQLite writer against the exact
        // same file has been flaky on Windows in this suite; a fresh dir sidesteps that entirely while still
        // exercising the same "no server, filesystem access only" bootstrap path (FS §12.3).
        var dataDir = Path.Combine(Path.GetTempPath(), "psps-tests", "cli-bootstrap-" + Ulid.NewString());
        Directory.CreateDirectory(dataDir);
        try
        {
            var noServerCli = new CliHarness(httpClientFactory: (_, _) => throw new InvalidOperationException("no server should be contacted for a --data-dir bootstrap"));
            var result = await noServerCli.RunWithoutServerArgAsync("auth", "key", "create", "--name", "bootstrap", "--scope", "admin", "--data-dir", dataDir);

            result.Exit.Should().Be(ExitCodes.Ok);
            result.Out.Should().Contain("psps_");
        }
        finally
        {
            await DeleteDataDirWithRetriesAsync(dataDir);
        }
    }

    /// <summary>Mirrors <see cref="PspsFactory"/>'s own teardown: Microsoft.Data.Sqlite pools native
    /// connections process-wide by connection string, so the CLI's own <c>AddPspsIndex</c> service provider
    /// disposing does not by itself release the OS file lock on <c>psps.db</c> on Windows.</summary>
    private static async Task DeleteDataDirWithRetriesAsync(string dataDir)
    {
        const int maxAttempts = 10;
        // ClearPool, never ClearAllPools — see PspsFactory: clearing every pool in the process closes other
        // parallel test classes' live handles and can deadlock them.
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(Psps.Index.IndexServiceCollectionExtensions.BuildConnectionString(dataDir)))
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
        }

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                Directory.Delete(dataDir, recursive: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(200);
            }
        }
    }

    private async Task UploadBytesAsync(string path, byte[] bytes)
    {
        using var raw = _factory.CreateClient();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        using var response = await raw.PutAsync("/v1/files/content?path=" + Uri.EscapeDataString(path), content, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    private static string WriteTempFile(byte[] bytes)
    {
        var dir = Path.Combine(Path.GetTempPath(), "psps-tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "cli-upload-" + Ulid.NewString() + ".bin");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>Wraps <see cref="Program.RunAsync"/> with a fresh <see cref="CliEnvironment"/> per call (its
    /// own <see cref="StringWriter"/>s and stdout <see cref="MemoryStream"/>), a private temp profiles file,
    /// and a "--server http://test" prefix so connection resolution succeeds without ever needing a real URL —
    /// <see cref="PspsFactory"/> is reached purely through <see cref="CliEnvironment.HttpClientFactory"/>.</summary>
    private sealed class CliHarness
    {
        private readonly Func<string, string?, HttpClient> _httpClientFactory;
        private readonly string _profilesPath;

        public CliHarness(PspsFactory factory)
            : this((_, key) => factory.CreateClient(key))
        {
        }

        public CliHarness(Func<string, string?, HttpClient> httpClientFactory)
        {
            _httpClientFactory = httpClientFactory;
            _profilesPath = Path.Combine(Path.GetTempPath(), "psps-tests", "cli-profiles-" + Ulid.NewString() + ".toml");
        }

        public Task<CliResult> RunAsync(params string[] args) =>
            RunWithoutServerArgAsync(["--server", "http://test", .. args]);

        public async Task<CliResult> RunWithoutServerArgAsync(params string[] args)
        {
            var outWriter = new StringWriter();
            var errWriter = new StringWriter();
            var stdout = new MemoryStream();

            var env = new CliEnvironment(
                outWriter,
                errWriter,
                _httpClientFactory,
                _profilesPath,
                _profilesPath + ".uploads.json",
                new Dictionary<string, string?>(StringComparer.Ordinal),
                IsInteractive: false,
                () => stdout,
                TextReader.Null);

            var exit = await Program.RunAsync(args, env).ConfigureAwait(false);
            return new CliResult(exit, outWriter.ToString(), errWriter.ToString(), stdout.ToArray());
        }
    }

    private sealed record CliResult(int Exit, string Out, string Err, byte[] Stdout);

    /// <summary>Serves a single fake file at <paramref name="path"/> (FS §13 Node JSON for
    /// <c>GET /v1/files/stat</c>, then bytes + a deliberately wrong <c>X-Psps-Sha256</c> header for
    /// <c>GET /v1/files/content</c>) — enough for a single-file <c>cp --sha256</c> to exercise the
    /// verify-and-delete path without a real server able to serve corrupt data.</summary>
    private sealed class SingleFileFakeHandler(string path, byte[] content, string wrongSha) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var requestPath = request.RequestUri!.AbsolutePath;

            if (requestPath == "/v1/files/stat")
            {
                return Task.FromResult(NodeJsonResponse(path, isFolder: false, content.Length, wrongSha));
            }

            if (requestPath == "/v1/files/content")
            {
                return Task.FromResult(ContentResponse(content, wrongSha));
            }

            throw new InvalidOperationException($"unexpected request: {request.Method} {requestPath}");
        }
    }

    /// <summary>Serves a fake one-file folder at <paramref name="folderPath"/> — <c>GET /v1/files/stat</c> says
    /// "folder", <c>GET /v1/files</c> (recursive listing) returns one child file, and
    /// <c>GET /v1/files/content</c> serves it with a deliberately wrong <c>X-Psps-Sha256</c> header — enough
    /// for a recursive <c>cp -r --sha256</c> to exercise the collect-mismatches loop.</summary>
    private sealed class FolderFakeHandler(string folderPath, string fileName, byte[] content, string wrongSha) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var requestPath = request.RequestUri!.AbsolutePath;
            var filePath = folderPath.TrimEnd('/') + "/" + fileName;

            if (requestPath == "/v1/files/stat")
            {
                return Task.FromResult(NodeJsonResponse(folderPath, isFolder: true, 0, null));
            }

            if (requestPath == "/v1/files")
            {
                var node = NodeJsonText(filePath, isFolder: false, content.Length, wrongSha);
                var json = $$"""{"items":[{{node}}],"nextCursor":null}""";
                return Task.FromResult(JsonResponse(json));
            }

            if (requestPath == "/v1/files/content")
            {
                return Task.FromResult(ContentResponse(content, wrongSha));
            }

            throw new InvalidOperationException($"unexpected request: {request.Method} {requestPath}");
        }
    }

    private static HttpResponseMessage NodeJsonResponse(string path, bool isFolder, int size, string? sha256) =>
        JsonResponse(NodeJsonText(path, isFolder, size, sha256));

    private static string NodeJsonText(string path, bool isFolder, int size, string? sha256)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var kind = isFolder ? "folder" : "file";
        var shaJson = sha256 is null ? "null" : $"\"{sha256}\"";
        return $$"""
            {"path":"{{path}}","name":"{{name}}","kind":"{{kind}}","size":{{size}},"sha256":{{shaJson}},"md5":null,"etag":"\"e\"","contentType":"application/octet-stream","createdAt":"2026-01-01T00:00:00Z","modifiedAt":"2026-01-01T00:00:00Z","partition":null,"blobId":null,"canonical":{{(isFolder ? "false" : "true")}},"refCount":{{(isFolder ? 0 : 1)}},"integrity":"ok","state":"live"}
            """;
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage ContentResponse(byte[] content, string wrongSha)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        response.Content.Headers.LastModified = DateTimeOffset.UtcNow;
        response.Headers.ETag = new EntityTagHeaderValue("\"e\"");
        response.Headers.Add("X-Psps-Sha256", wrongSha);
        return response;
    }
}
