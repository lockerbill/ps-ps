using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace Psps.S3Conformance;

/// <summary>FS §20 scenario 3 and the `rclone` half of FS §14.4, run for real: the tool is the same binary
/// (or the same published image) a user would reach for, pointed at a live ps-ps server backed by three
/// LocalFs partitions, and every assertion is on what rclone itself reports.
///
/// <para>rclone is the strictest of the conformance clients because it re-reads what it wrote: its second
/// <c>sync</c> transfers nothing only if listing, ETag and <c>x-amz-meta-mtime</c> all come back exactly as
/// they went in, and <c>rclone check</c> compares sizes and MD5s object by object.</para></summary>
[Trait("Category", "Conformance")]
[Collection(ConformanceCollection.Name)]
public sealed class RcloneTests(ConformanceFixture fixture, ITestOutputHelper output)
{
    private const string ConfigPath = "/data/rclone.conf";
    private const string Source = "/data/src";

    /// <summary>`rclone lsl` prints "&lt;size&gt; &lt;yyyy-MM-dd HH:mm:ss.fffffffff&gt; &lt;path&gt;", the
    /// time in the tool's own local zone.</summary>
    private static readonly Regex LslLine = new(
        @"^\s*(?<size>\d+) (?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\.\d+ (?<path>.+)$",
        RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(5));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rclone_mirrors_a_tree_the_second_sync_transfers_nothing_and_check_is_clean()
    {
        const string Remote = "ps:photos";
        var runner = await ArrangeAsync();

        (await RunAsync(runner, "mkdir", Remote)).ShouldSucceed("rclone mkdir creates the bucket");

        var firstSync = await RunAsync(runner, "sync", Source, Remote, "--create-empty-src-dirs", "-v");
        firstSync.ShouldSucceed("the first sync uploads the whole tree");
        firstSync.Output.Should().Contain("Copied (new)", "the first sync has work to do");

        var check = await RunAsync(runner, "check", Source, Remote);
        check.ShouldSucceed("rclone check finds the mirror identical");
        check.Output.Should().Contain("0 differences found");

        var secondSync = await RunAsync(runner, "sync", Source, Remote, "--create-empty-src-dirs", "-v");
        secondSync.ShouldSucceed("the second sync has nothing to do");
        secondSync.Output.Should().MatchRegex(
            @"Transferred:\s+0 B / 0 B",
            "an unchanged tree must re-upload nothing (FS §20 scenario 3)");

        // rclone reads back its own x-amz-meta-mtime, so lsl is where a lost or rounded modification time
        // would show up — and it is the same comparison the no-op sync above depends on.
        var listing = await RunAsync(runner, "lsl", Remote);
        listing.ShouldSucceed("rclone lsl lists the mirror");
        var listed = ParseLsl(listing.Stdout);
        listed.Should().HaveCount(ConformanceFixture.SourceFiles.Count);

        foreach (var seed in ConformanceFixture.SourceFiles)
        {
            listed.Should().ContainKey(seed.RelativePath);
            var (size, modified) = listed[seed.RelativePath];
            size.Should().Be(seed.Size, "rclone lsl reports the size of '{0}'", seed.RelativePath);
            modified.Should().Be(
                Expected(seed.ModifiedUtc, runner),
                "rclone lsl reports the seeded mtime of '{0}'",
                seed.RelativePath);
        }

        (await RunAsync(runner, "copy", Remote, "/data/back")).ShouldSucceed("rclone copy downloads the tree");
        ConformanceFixture.AssertFilesIdentical(
            fixture.HostPath("src"),
            fixture.HostPath("back"),
            ConformanceFixture.SourceFiles.Select(f => f.RelativePath));

        output.WriteLine($"rclone ran via: {runner.Description} against {runner.Endpoint}");
    }

    [Fact]
    public async Task Rclone_deletes_a_subtree_and_purges_the_bucket()
    {
        const string Bucket = "/photos-purge";
        const string Remote = "ps:photos-purge";
        var runner = await ArrangeAsync();

        (await RunAsync(runner, "mkdir", Remote)).ShouldSucceed("rclone mkdir creates the bucket");
        (await RunAsync(runner, "copy", Source, Remote)).ShouldSucceed("rclone copy uploads the tree");

        (await RunAsync(runner, "delete", Remote + "/sub")).ShouldSucceed("rclone delete removes a subtree");

        var listing = await RunAsync(runner, "lsl", Remote);
        listing.ShouldSucceed("rclone lsl lists what is left");
        var listed = ParseLsl(listing.Stdout);
        listed.Keys.Should().NotContain(key => key.StartsWith("sub/", StringComparison.Ordinal));
        listed.Should().ContainKey("docs/readme.txt", "only the named subtree was deleted");

        // FS §7: nothing rclone deletes is gone — the subtree is in the trash, out of the namespace but
        // still on the provider, until somebody purges it.
        var trashedSubtree = await fixture.TrashedPathsAsync(Bucket + "/sub/", Ct);
        trashedSubtree.Should().NotBeEmpty();
        trashedSubtree.Should().OnlyContain(path => path.StartsWith(Bucket + "/sub/", StringComparison.Ordinal));

        var purge = await RunAsync(runner, "purge", Remote);
        purge.ShouldSucceed("rclone purge empties the bucket and then removes it");

        // `purge` deletes every remaining object too, so the whole tree is now in the trash — and the bucket
        // went anyway, because trashed nodes are out of the namespace it was asked to empty.
        (await fixture.TrashedPathsAsync(Bucket + "/", Ct))
            .Should().HaveCount(ConformanceFixture.SourceFiles.Count);

        // Leave the fixture as we found it: the trashed bytes still count against used_bytes (FS §7).
        await fixture.PurgeTrashAsync(Ct);
        (await fixture.TrashedPathsAsync(Bucket + "/", Ct)).Should().BeEmpty();

        var buckets = await RunAsync(runner, "lsd", "ps:");
        buckets.ShouldSucceed("rclone lsd lists the remaining buckets");
        buckets.Stdout.Should().NotContain("photos-purge");
    }

    private static Task<ToolResult> RunAsync(IToolRunner runner, params string[] arguments) =>
        runner.RunAsync(["--config", ConfigPath, .. arguments], cancellationToken: Ct);

    /// <summary>The modification time as the tool will print it: <c>rclone lsl</c> formats in its own local
    /// zone, which is UTC in a container (<c>TZ</c>) and the machine's zone for an installed binary.</summary>
    private static string Expected(DateTime modifiedUtc, IToolRunner runner) =>
        TimeZoneInfo.ConvertTimeFromUtc(modifiedUtc, runner.DisplayTimeZone)
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static Dictionary<string, (long Size, string Modified)> ParseLsl(string stdout)
    {
        var result = new Dictionary<string, (long, string)>(StringComparer.Ordinal);

        foreach (var line in stdout.Split('\n'))
        {
            var match = LslLine.Match(line.TrimEnd('\r'));
            if (match.Success)
            {
                result[match.Groups["path"].Value] =
                    (long.Parse(match.Groups["size"].Value, CultureInfo.InvariantCulture), match.Groups["time"].Value);
            }
        }

        return result;
    }

    /// <summary>Writes the config a user would write (docs/s3-api.md §4): path-style, one region, and the
    /// 5 MiB chunk size that turns the seeded 12 MiB file into a real 3-part multipart upload with four
    /// concurrent part requests, which is what exercises the part buffer (DS §6.3).</summary>
    private async Task<IToolRunner> ArrangeAsync()
    {
        var runner = await fixture.RequireRunnerAsync(ConformanceTool.Rclone);

        var config = $"""
            [ps]
            type = s3
            provider = Other
            env_auth = false
            access_key_id = {fixture.AccessKeyId}
            secret_access_key = {fixture.SecretAccessKey}
            endpoint = {runner.Endpoint}
            force_path_style = true
            region = us-east-1
            chunk_size = 5M
            upload_concurrency = 4
            upload_cutoff = 5M

            """;

        await File.WriteAllTextAsync(fixture.HostPath("rclone.conf"), config, Ct);
        return runner;
    }
}
