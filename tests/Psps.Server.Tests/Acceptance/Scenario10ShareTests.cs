using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Domain;
using Psps.Server.Tests.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>FS §20 scenario 10 end to end — "create a share with <c>--max-downloads 1</c> → first anonymous
/// download succeeds with correct bytes and <c>Content-Disposition</c>; second returns <c>404</c>" — plus the
/// other two criteria IP M9 names for the milestone: a share on a trashed file answers 404 and works again
/// after a restore, and the rate limiter answers 429 once the configured burst is spent.
///
/// <para>The share is created and listed through the real <c>psps</c> CLI, which is what the scenario names,
/// and every download is made by a client carrying no <c>Authorization</c> header at all — the link is the
/// only credential. The file is uploaded with an <c>rw</c> key rather than the bootstrap admin one, so the
/// scenario runs at the scope a real user has.</para>
///
/// <para>Each fact starts a server of its own: the per-IP window is process state keyed (under
/// <c>TestServer</c>, which has no connection) to one shared partition, so a shared factory would make one
/// fact's downloads count against another's budget — and the rate-limit fact needs a
/// <c>share.rateLimitPerMinute</c> of its own anyway.</para></summary>
public sealed class Scenario10ShareTests
{
    private const string PublicUrl = "https://files.example";
    private const string FilePath = "/docs/report.pdf";

    /// <summary>200 KiB, so the download is a real streamed body rather than a single buffer's worth.</summary>
    private static readonly byte[] Payload = TestData.RandomBytes(200 * 1024, seed: 20260918);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The scenario itself.</summary>
    [Fact]
    public async Task A_one_download_share_serves_the_file_once_and_is_share_not_found_afterwards()
    {
        var (factory, _) = await StartAsync();
        await using var owned = factory;
        var cli = new CliRunner(factory);

        var created = await cli.RunAsync(Ct, "share", "create", "ps:" + FilePath, "--max-downloads", "1");
        created.Exit.Should().Be(ExitCodes.Ok, created.Err);
        var url = ShareUrlOf(created.Out);

        using var anonymous = factory.CreateClient("");

        using (var first = await anonymous.GetAsync(url, Ct))
        {
            first.StatusCode.Should().Be(HttpStatusCode.OK);
            (await first.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(Payload, "the anonymous download is the file, byte for byte");

            var disposition = first.Header("Content-Disposition")!;
            disposition.Should().StartWith("attachment");
            disposition.Should().Contain("filename*=UTF-8''report.pdf");
        }

        using (var second = await anonymous.GetAsync(url, Ct))
        {
            second.StatusCode.Should().Be(HttpStatusCode.NotFound);
            var envelope = await Envelope.ReadAsync(second, Ct);
            envelope.Code.Should().Be("NotFound");
            envelope.Message.Should().Be("share not found");
        }

        var listed = await cli.RunAsync(Ct, "share", "list");
        listed.Exit.Should().Be(ExitCodes.Ok, listed.Err);

        var row = listed.Out.Split('\n').Select(l => l.TrimEnd('\r')).Should()
            .ContainSingle(l => l.Contains(FilePath, StringComparison.Ordinal)).Subject;
        row.Should().Contain("exhausted");
        row.Should().Contain("1/1", "the one permitted download has been spent");
    }

    /// <summary>IP M9's "a share on a trashed file returns 404 and works again after restore", at the
    /// scenario level: the link is not revoked by a delete, it is suspended by one — the share follows the
    /// node, and the node comes back with the same id.</summary>
    [Fact]
    public async Task A_trashed_file_takes_the_link_down_and_a_cli_restore_brings_it_back()
    {
        var (factory, rwToken) = await StartAsync();
        await using var owned = factory;
        var cli = new CliRunner(factory);

        var created = await cli.RunAsync(Ct, "share", "create", "ps:" + FilePath);
        created.Exit.Should().Be(ExitCodes.Ok, created.Err);
        var url = ShareUrlOf(created.Out);

        using var owner = factory.CreateClient(rwToken);
        using var anonymous = factory.CreateClient("");

        using (var deleted = await owner.DeleteAsync(HttpExtensions.DeleteUri(FilePath), Ct))
        {
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using (var gone = await anonymous.GetAsync(url, Ct))
        {
            gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await Envelope.ReadAsync(gone, Ct)).Message.Should().Be("share not found", "a dangling share is indistinguishable from an unknown one");
        }

        var trashed = await cli.RunAsync(Ct, "--json", "trash", "list", "--limit", "100");
        trashed.Exit.Should().Be(ExitCodes.Ok, trashed.Err);
        var entryId = JsonDocument.Parse(trashed.Out).RootElement.GetProperty("items").EnumerateArray()
            .Should().ContainSingle(e => e.GetProperty("originalPath").GetString() == FilePath).Subject
            .GetProperty("id").GetString()!;

        var restored = await cli.RunAsync(Ct, "trash", "restore", entryId);
        restored.Exit.Should().Be(ExitCodes.Ok, restored.Err);

        using var back = await anonymous.GetAsync(url, Ct);
        back.StatusCode.Should().Be(HttpStatusCode.OK);
        (await back.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(Payload, "the same link serves the same bytes again");
    }

    /// <summary>IP M9's "rate limiter returns 429 after the configured burst", at the scenario level: two
    /// downloads a minute are configured, so the third anonymous request is refused with a
    /// <c>Retry-After</c> rather than served.</summary>
    [Fact]
    public async Task The_third_download_in_a_minute_is_429_when_two_are_configured()
    {
        var (factory, _) = await StartAsync(rateLimitPerMinute: 2);
        await using var owned = factory;
        var cli = new CliRunner(factory);

        var created = await cli.RunAsync(Ct, "share", "create", "ps:" + FilePath);
        created.Exit.Should().Be(ExitCodes.Ok, created.Err);
        var url = ShareUrlOf(created.Out);

        using var anonymous = factory.CreateClient("");

        for (var i = 1; i <= 2; i++)
        {
            using var allowed = await anonymous.GetAsync(url, Ct);
            allowed.StatusCode.Should().Be(HttpStatusCode.OK, $"download {i} of the configured 2 is within the burst");
        }

        using var rejected = await anonymous.GetAsync(url, Ct);

        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await Envelope.ReadAsync(rejected, Ct)).Code.Should().Be("RateLimited");
        int.Parse(rejected.Header("Retry-After")!, CultureInfo.InvariantCulture).Should().BeInRange(1, 60);
    }

    /// <summary>A server with <see cref="FilePath"/> already uploaded, and the <c>rw</c> key that uploaded
    /// it — the bootstrap admin key is never what a scenario would reach for.</summary>
    private static async Task<(PspsFactory Factory, string RwToken)> StartAsync(int? rateLimitPerMinute = null)
    {
        var factory = await PspsFactory.CreateAsync(o =>
        {
            o.ExtraConfig["Server:PublicUrl"] = PublicUrl;
            if (rateLimitPerMinute is { } limit)
            {
                o.ExtraConfig["Share:RateLimitPerMinute"] = limit.ToString(CultureInfo.InvariantCulture);
            }
        });

        var rwToken = await factory.CreateKeyAsync(ApiScope.Rw);
        using var owner = factory.CreateClient(rwToken);
        using var upload = await owner.PutContentAsync(FilePath, Payload, ct: Ct);
        upload.IsSuccessStatusCode.Should().BeTrue("PUT {0} answered {1}", FilePath, upload.StatusCode);

        return (factory, rwToken);
    }

    /// <summary>The path-and-query of the URL <c>psps share create</c> printed on its first line — what a
    /// client pointed at this in-process server can actually request.</summary>
    private static string ShareUrlOf(string createOutput)
    {
        var first = createOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].TrimEnd('\r');
        first.Should().StartWith(PublicUrl + "/s/");
        return new Uri(first).PathAndQuery;
    }
}
