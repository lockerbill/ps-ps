using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;

namespace Psps.S3Conformance;

/// <summary>The `aws s3` half of FS §14.4 and the IP M5 acceptance line: a 100 MiB upload with the CLI's own
/// defaults must succeed and come back with the ETag the CLI computes for it.
///
/// <para>aws-cli v2 uploads anything over 8 MiB as a multipart upload in 8 MiB parts with ten requests in
/// flight, so the 100 MiB file is 13 parts arriving badly out of order — the part buffer and the strictly
/// ordered hashing of DS §6.2/§6.3 are what the ETag assertion actually tests.</para></summary>
[Trait("Category", "Conformance")]
[Collection(ConformanceCollection.Name)]
public sealed class AwsCliTests(ConformanceFixture fixture, ITestOutputHelper output)
{
    /// <summary>aws-cli v2's `multipart_chunksize` default. The expected ETag is derived from it, so if a
    /// future CLI changes the default the assertion below changes with it, not the server.</summary>
    private const int ChunkSize = 8 * 1024 * 1024;

    private const long BigFileSize = 100L * 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Aws_cli_uploads_a_hundred_mebibyte_file_and_its_etag_is_the_composite()
    {
        const string Bucket = "cli";
        var runner = await fixture.RequireRunnerAsync(ConformanceTool.AwsCli);

        var bigFile = fixture.HostPath("big.bin");
        ConformanceFixture.WriteDeterministic(bigFile, BigFileSize, seed: 4242);
        var expectedEtag = CompositeEtag(bigFile);

        (await RunAsync(runner, "s3", "mb", $"s3://{Bucket}")).ShouldSucceed("aws s3 mb creates the bucket");

        (await RunAsync(runner, "s3", "cp", "/data/big.bin", $"s3://{Bucket}/big.bin"))
            .ShouldSucceed("aws s3 cp uploads 100 MiB as a multipart upload");

        var head = await RunAsync(runner, "s3api", "head-object", "--bucket", Bucket, "--key", "big.bin");
        head.ShouldSucceed("aws s3api head-object describes the object");

        using var json = JsonDocument.Parse(head.Stdout);
        json.RootElement.GetProperty("ContentLength").GetInt64().Should().Be(BigFileSize);
        json.RootElement.GetProperty("ETag").GetString()!.Trim('"').Should().Be(
            expectedEtag,
            "a multipart ETag is the MD5 of the concatenated part MD5s, suffixed with the part count");

        (await RunAsync(runner, "s3", "cp", $"s3://{Bucket}/big.bin", "/data/big.back"))
            .ShouldSucceed("aws s3 cp downloads it again");
        ConformanceFixture.AssertBytesIdentical(bigFile, fixture.HostPath("big.back"), "big.bin");

        (await RunAsync(runner, "s3", "rm", $"s3://{Bucket}/big.bin")).ShouldSucceed("aws s3 rm deletes the object");

        // FS §7: an S3 delete never deletes provider content — it trashes it. The bucket is empty to S3
        // (`rb` below would refuse otherwise) while the bytes wait in the trash until they are purged.
        (await fixture.TrashedPathsAsync($"/{Bucket}/", Ct))
            .Should().ContainSingle().Which.Should().Be($"/{Bucket}/big.bin");
        await fixture.PurgeTrashAsync(Ct);
        (await fixture.TrashedPathsAsync($"/{Bucket}/", Ct)).Should().BeEmpty();

        (await RunAsync(runner, "s3", "rb", $"s3://{Bucket}")).ShouldSucceed("aws s3 rb removes the emptied bucket");

        output.WriteLine($"aws-cli ran via: {runner.Description} against {runner.Endpoint}; ETag {expectedEtag}");
    }

    [Fact]
    public async Task Aws_cli_syncs_a_tree_lists_it_and_removes_the_bucket()
    {
        const string Bucket = "cli-tree";
        var runner = await fixture.RequireRunnerAsync(ConformanceTool.AwsCli);

        (await RunAsync(runner, "s3", "mb", $"s3://{Bucket}")).ShouldSucceed("aws s3 mb creates the bucket");

        (await RunAsync(runner, "s3", "sync", "/data/src", $"s3://{Bucket}/tree"))
            .ShouldSucceed("aws s3 sync uploads the seeded tree");

        var listing = await RunAsync(runner, "s3", "ls", $"s3://{Bucket}/tree/", "--recursive");
        listing.ShouldSucceed("aws s3 ls lists the tree");

        foreach (var seed in ConformanceFixture.SourceFiles)
        {
            listing.Stdout.Should().Contain(
                $"tree/{seed.RelativePath}",
                "aws s3 ls --recursive lists every synced object");
        }

        (await RunAsync(runner, "s3", "rb", $"s3://{Bucket}", "--force"))
            .ShouldSucceed("aws s3 rb --force empties the bucket and removes it");

        // `rb --force` is a DeleteObjects over every key, so the whole tree is in the trash (FS §7) — and
        // the bucket row went anyway, because a trashed node is out of the namespace.
        (await fixture.TrashedPathsAsync($"/{Bucket}/", Ct))
            .Should().HaveCount(ConformanceFixture.SourceFiles.Count);
        await fixture.PurgeTrashAsync(Ct);
        (await fixture.TrashedPathsAsync($"/{Bucket}/", Ct)).Should().BeEmpty();
    }

    /// <summary><c>UploadPartCopy</c> (FS §14.2) driven two ways by aws-cli. First by hand with
    /// <c>aws s3api upload-part-copy</c>: two ranges of a stored object, part 2 sent before part 1 so the
    /// copied part goes through the part buffer, then completed — the CLI parses our
    /// <c>&lt;CopyPartResult&gt;</c>, and the finished object's ETag must be the composite of the two slices
    /// computed here. The assembled object deliberately differs from its source, so dedup (FS §8.1) cannot
    /// stand in for the parts. A failed <c>--copy-source-if-match</c> must be <c>PreconditionFailed</c>.
    /// Then by the CLI itself: <c>aws s3 cp s3://… s3://…</c> of an object above the 8 MiB multipart
    /// threshold, which the CLI performs as a concurrent multipart copy out of <c>UploadPartCopy</c>
    /// ranges.</summary>
    [Fact]
    public async Task Aws_cli_builds_objects_from_upload_part_copy()
    {
        const string Bucket = "cli-copy";
        const int MiB = 1024 * 1024;
        var runner = await fixture.RequireRunnerAsync(ConformanceTool.AwsCli);

        var source = fixture.HostPath("copy-src.bin");
        ConformanceFixture.WriteDeterministic(source, 7 * MiB, seed: 777);
        var sourceBytes = await File.ReadAllBytesAsync(source, Ct);
        var one = sourceBytes.AsSpan(0, 5 * MiB).ToArray();
        var two = sourceBytes.AsSpan(MiB, 2 * MiB).ToArray();
        var expectedFile = fixture.HostPath("copy-expected.bin");
        await File.WriteAllBytesAsync(expectedFile, [.. one, .. two], Ct);
        var expectedEtag = $"{Convert.ToHexStringLower(MD5.HashData([.. MD5.HashData(one), .. MD5.HashData(two)]))}-2";

        (await RunAsync(runner, "s3", "mb", $"s3://{Bucket}")).ShouldSucceed("aws s3 mb creates the bucket");
        (await RunAsync(runner, "s3", "cp", "/data/copy-src.bin", $"s3://{Bucket}/src.bin"))
            .ShouldSucceed("aws s3 cp uploads the copy source");

        var created = await RunAsync(runner, "s3api", "create-multipart-upload", "--bucket", Bucket, "--key", "assembled.bin");
        created.ShouldSucceed("aws s3api create-multipart-upload opens a session");
        string uploadId;
        using (var json = JsonDocument.Parse(created.Stdout))
        {
            uploadId = json.RootElement.GetProperty("UploadId").GetString()!;
        }

        // `--upload-id=<id>`, never `--upload-id <id>`: the id is base64url, so one in 64 starts with '-' and
        // the CLI would then read it as an option ("argument --upload-id: expected one argument").
        var refused = await RunAsync(
            runner,
            "s3api", "upload-part-copy", "--bucket", Bucket, "--key", "assembled.bin", $"--upload-id={uploadId}",
            "--part-number", "1", "--copy-source", $"{Bucket}/src.bin",
            "--copy-source-if-match", "0123456789abcdef0123456789abcdef");
        refused.ExitCode.Should().NotBe(0, "a copy-source condition that does not hold refuses the part");
        refused.Output.Should().Contain("PreconditionFailed");

        var secondEtag = await CopyPartAsync(runner, Bucket, uploadId, 2, $"bytes={MiB}-{(3 * MiB) - 1}");
        var firstEtag = await CopyPartAsync(runner, Bucket, uploadId, 1, $"bytes=0-{(5 * MiB) - 1}");
        firstEtag.Trim('"').Should().Be(Convert.ToHexStringLower(MD5.HashData(one)));
        secondEtag.Trim('"').Should().Be(Convert.ToHexStringLower(MD5.HashData(two)));

        var parts = JsonSerializer.Serialize(new
        {
            Parts = new[] { new { ETag = firstEtag, PartNumber = 1 }, new { ETag = secondEtag, PartNumber = 2 } },
        });
        (await RunAsync(
                runner,
                "s3api", "complete-multipart-upload", "--bucket", Bucket, "--key", "assembled.bin",
                $"--upload-id={uploadId}", "--multipart-upload", parts))
            .ShouldSucceed("aws s3api complete-multipart-upload assembles the copied parts");

        var head = await RunAsync(runner, "s3api", "head-object", "--bucket", Bucket, "--key", "assembled.bin");
        head.ShouldSucceed("aws s3api head-object describes the assembled object");
        using (var json = JsonDocument.Parse(head.Stdout))
        {
            json.RootElement.GetProperty("ContentLength").GetInt64().Should().Be(7 * MiB);
            json.RootElement.GetProperty("ETag").GetString()!.Trim('"').Should().Be(expectedEtag);
        }

        (await RunAsync(runner, "s3", "cp", $"s3://{Bucket}/assembled.bin", "/data/copy-assembled.back"))
            .ShouldSucceed("aws s3 cp downloads the assembled object");
        ConformanceFixture.AssertBytesIdentical(expectedFile, fixture.HostPath("copy-assembled.back"), "assembled.bin");

        // The CLI's own multipart copy: above multipart_threshold an s3-to-s3 cp is CreateMultipartUpload +
        // concurrent UploadPartCopy ranges + CompleteMultipartUpload.
        var big = fixture.HostPath("copy-big.bin");
        ConformanceFixture.WriteDeterministic(big, 20 * MiB, seed: 778);
        (await RunAsync(runner, "s3", "cp", "/data/copy-big.bin", $"s3://{Bucket}/big.bin"))
            .ShouldSucceed("aws s3 cp uploads a 20 MiB object");
        (await RunAsync(runner, "s3", "cp", $"s3://{Bucket}/big.bin", $"s3://{Bucket}/big-copy.bin"))
            .ShouldSucceed("aws s3 cp copies it server-side as a multipart copy");
        (await RunAsync(runner, "s3", "cp", $"s3://{Bucket}/big-copy.bin", "/data/copy-big.back"))
            .ShouldSucceed("aws s3 cp downloads the copy");
        ConformanceFixture.AssertBytesIdentical(big, fixture.HostPath("copy-big.back"), "big-copy.bin");

        (await RunAsync(runner, "s3", "rb", $"s3://{Bucket}", "--force"))
            .ShouldSucceed("aws s3 rb --force empties the bucket and removes it");
        await fixture.PurgeTrashAsync(Ct);

        output.WriteLine($"aws-cli ran via: {runner.Description} against {runner.Endpoint}; assembled ETag {expectedEtag}");
    }

    private async Task<string> CopyPartAsync(IToolRunner runner, string bucket, string uploadId, int partNumber, string range)
    {
        var result = await RunAsync(
            runner,
            "s3api", "upload-part-copy", "--bucket", bucket, "--key", "assembled.bin", $"--upload-id={uploadId}",
            "--part-number", partNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--copy-source", $"{bucket}/src.bin", "--copy-source-range", range);
        result.ShouldSucceed($"aws s3api upload-part-copy copies part {partNumber}");

        using var json = JsonDocument.Parse(result.Stdout);
        return json.RootElement.GetProperty("CopyPartResult").GetProperty("ETag").GetString()!;
    }

    /// <summary>The ETag S3 reports for a multipart upload: MD5 over the concatenated per-part MD5s, then
    /// "-" and the number of parts. Computed here from the same file the CLI uploads and the same chunk size
    /// the CLI uses, so the assertion compares two independent derivations of the same thing.</summary>
    private static string CompositeEtag(string path)
    {
        using var stream = File.OpenRead(path);
        var buffer = new byte[ChunkSize];
        var digests = new List<byte>();
        var parts = 0;

        while (true)
        {
            var read = stream.ReadAtLeast(buffer, ChunkSize, throwOnEndOfStream: false);
            if (read == 0)
            {
                break;
            }

            digests.AddRange(MD5.HashData(buffer.AsSpan(0, read)));
            parts++;
        }

        return $"{Convert.ToHexStringLower(MD5.HashData([.. digests]))}-{parts}";
    }

    private Task<ToolResult> RunAsync(IToolRunner runner, params string[] arguments) =>
        runner.RunAsync(
            ["--endpoint-url", runner.Endpoint, .. arguments],
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AWS_ACCESS_KEY_ID"] = fixture.AccessKeyId,
                ["AWS_SECRET_ACCESS_KEY"] = fixture.SecretAccessKey,
                ["AWS_DEFAULT_REGION"] = "us-east-1",
            },
            TestContext.Current.CancellationToken);
}
