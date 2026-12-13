using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Fakes;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>M10.10's CI-runnable half of the mixed-deployment story (task-10-brief.md): five partitions of
/// four distinct KINDS — two LocalFs, plus <see cref="FakeOAuthAdapterFactory"/> standing in for
/// <c>gdrive</c>, <c>onedrive</c> and <c>dropbox</c> through <see cref="AdapterFactoryOverrides"/> — proving
/// what a fake fleet CAN prove without a live account:
///
/// <list type="bullet">
/// <item>FS §20 scenario 1's shape — free-space-descending placement, no partition ever exceeds its capacity,
/// the fullest partition stops being used, and <c>GET /v1/status</c> sums to what was actually uploaded —
/// plus the <c>X-Psps-Partition</c> request-header override (<see cref="Explicit_X_Psps_Partition_header_overrides_free_space_placement"/>);</item>
/// <item>FS §20 scenario 2's shape — a rule places on its one named target, and once that target is full a
/// <c>fallback: fail</c> rule with no other candidate answers <c>507 InsufficientStorage</c>
/// (<see cref="A_rule_targeting_one_partition_places_there_and_falls_back_to_507_once_it_is_full"/>) — and
/// the same fallback SHAPE for a declared-size filter rather than a rule: an upload of unknown size skips the
/// partition that advertises <see cref="AdapterCapabilities.RequiresUploadLength"/> (ADR-0023) and lands on
/// one of the others instead of failing
/// (<see cref="An_upload_of_unknown_size_skips_the_partition_that_requires_a_declared_length"/>);</item>
/// <item>FS §20 scenario 7 — draining one partition migrates every blob elsewhere, across PROVIDER KINDS
/// this time (not three same-kind LocalFs partitions the way <c>Scenario7DrainTests</c> proves it), with
/// paths unchanged and a share created before the drain still serving the same bytes at the same URL after it
/// (<see cref="Draining_a_partition_migrates_its_blobs_across_provider_kinds_with_paths_and_shares_unchanged"/>).</item>
/// </list>
///
/// <para>One of the three fake partitions (<c>onedrive-fake</c>) is given
/// <see cref="AdapterCapabilities.RequiresUploadLength"/> through
/// <see cref="FaultyAdapterSettings.AdditionalCapabilities"/> and another (<c>dropbox-fake</c>) has
/// <see cref="AdapterCapabilities.CaseSensitive"/> suppressed through
/// <see cref="FaultyAdapterSettings.SuppressedCapabilities"/> — the same knobs
/// <c>UploadsUnknownSizeTests</c> and <c>DropboxCaseGuardTests</c> use — so Core's REAL placement filter and
/// case guard run against them exactly as they would against the live adapters (M10.3, ADR-0023, DS §7.5).
/// xUnit builds a new instance of this class per fact, so each fact gets its own factory and its own five
/// partitions.</para></summary>
public sealed class MixedDeploymentTests : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;
    private const long KiB = 1024;

    private const string LocalA = "local-a";
    private const string LocalB = "local-b";
    private const string GdriveFake = "gdrive-fake";
    private const string OnedriveFake = "onedrive-fake";
    private const string DropboxFake = "dropbox-fake";

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        FaultyAdapterControl.Reset(OnedriveFake);
        FaultyAdapterControl.Reset(DropboxFake);
        FaultyAdapterControl.For(OnedriveFake).AdditionalCapabilities = AdapterCapabilities.RequiresUploadLength;
        FaultyAdapterControl.For(DropboxFake).SuppressedCapabilities = AdapterCapabilities.CaseSensitive;

        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.CreateDefaultPartition = false;
            o.ConfigureServices = services => services
                .ReplaceAdapterFactory(new FakeOAuthAdapterFactory("gdrive"))
                .ReplaceAdapterFactory(new FakeOAuthAdapterFactory("onedrive"))
                .ReplaceAdapterFactory(new FakeOAuthAdapterFactory("dropbox"));

            // Zero headroom on every partition: the server default (512 MiB / 2 %) would swallow every
            // capacity used below outright, and this suite is about capacity/free-space ordering, not
            // headroom (MixedProvidersTests, Scenario2RulesTests use the same override).
            o.ExtraConfig["Placement:DefaultHeadroomBytes"] = "0";
            o.ExtraConfig["Placement:DefaultHeadroomPercent"] = "0";
        });
    }

    public async ValueTask DisposeAsync()
    {
        FaultyAdapterControl.Reset(OnedriveFake);
        FaultyAdapterControl.Reset(DropboxFake);
        await _factory.DisposeAsync();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>FS §20 scenario 1's shape: with no rule at all, placement is free-space descending
    /// (DS §8.2), so the biggest of the five partitions — <c>gdrive-fake</c>, at 4 MiB against everyone
    /// else's 1 MiB — takes every upload until its own free space drops below the others', at which point it
    /// stops being used even though it started as the roomiest: "the fuller partitions are used last" is
    /// exactly this, just inverted (the partition that GOT fuller stops winning). Every upload declares its
    /// size, so <c>onedrive-fake</c>'s <see cref="AdapterCapabilities.RequiresUploadLength"/> never filters
    /// anything here — that fact is <see cref="An_upload_of_unknown_size_skips_the_partition_that_requires_a_declared_length"/>'s
    /// job.</summary>
    [Fact]
    public async Task Placement_prefers_the_partition_with_the_most_free_space_until_it_is_no_longer_the_fullest_and_totals_add_up()
    {
        using var client = _factory.CreateClient();
        await AddFivePartitionsAsync(local: 1 * MiB, gdrive: 4 * MiB, onedrive: 1 * MiB, dropbox: 1 * MiB);

        const long FileSize = 900 * KiB;
        var landed = new List<string>();

        for (var i = 0; i < 5; i++)
        {
            using var put = await client.PutContentAsync($"/vol/f{i}.bin", TestData.RandomBytes((int)FileSize, seed: 10_000 + i), ct: Ct);
            put.StatusCode.Should().Be(HttpStatusCode.Created, $"upload {i} must succeed — total capacity is 8 MiB and only {(i + 1) * FileSize / (double)MiB:0.0} MiB has gone up");
            landed.Add(put.Headers.GetValues("X-Psps-Partition").Single());
        }

        // gdrive-fake starts with 4 MiB free against everyone else's 1 MiB, and even after four 900 KiB
        // uploads (3.6 MiB) it still has ~0.4 MiB free — less than the four untouched 1 MiB partitions, but
        // that crossover only matters for the FIFTH upload. The first four all go to it.
        landed.Take(4).Should().AllBeEquivalentTo(GdriveFake, "gdrive-fake has the most free space for all of the first four uploads");

        // The fifth 900 KiB upload no longer fits gdrive-fake's ~0.4 MiB remaining, so it falls to one of the
        // four partitions that were never touched — the "fuller partition used last" half of the scenario.
        landed[4].Should().NotBe(GdriveFake, "gdrive-fake no longer has 900 KiB free once four uploads have landed on it");
        landed[4].Should().BeOneOf(LocalA, LocalB, OnedriveFake, DropboxFake);

        // No partition ever exceeded its own capacity, and GET /v1/status sums to exactly what was uploaded.
        var partitions = await AllPartitionsAsync(client);
        foreach (var p in partitions)
        {
            var used = p.GetProperty("usedBytes").GetInt64();
            var capacity = p.GetProperty("capacityBytes").GetInt64();
            used.Should().BeLessThanOrEqualTo(capacity, $"partition '{p.GetProperty("name").GetString()}' must never exceed its own capacity");
        }

        (await TotalUsedAsync(client)).Should().Be(5 * FileSize);
    }

    /// <summary>The <c>X-Psps-Partition</c> request header (FS §5.4, exercised the same way
    /// <c>Scenario7DrainTests</c> uses it) forces placement onto the NAMED partition regardless of free-space
    /// ordering — here, onto the smallest of the five, which free-space-descending would never pick on its
    /// own while the others are untouched.</summary>
    [Fact]
    public async Task Explicit_X_Psps_Partition_header_overrides_free_space_placement()
    {
        using var client = _factory.CreateClient();
        await AddFivePartitionsAsync(local: 4 * MiB, gdrive: 4 * MiB, onedrive: 4 * MiB, dropbox: 1 * MiB);

        using var put = await client.PutContentAsync(
            "/vol/forced.bin",
            TestData.RandomBytes(4096, seed: 20_001),
            request => request.Headers.Add("X-Psps-Partition", DropboxFake),
            Ct);

        put.StatusCode.Should().Be(HttpStatusCode.Created);
        put.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be(
            DropboxFake,
            "dropbox-fake is the SMALLEST of the five and free-space ordering would never pick it while the rest are empty");

        var stat = await StatAsync(client, "/vol/forced.bin");
        stat.GetProperty("partition").GetProperty("name").GetString().Should().Be(DropboxFake);
    }

    /// <summary>FS §20 scenario 2's shape: a rule sends <c>/photos/**</c> to exactly one partition
    /// (<c>onedrive-fake</c>) with <c>fallback: fail</c> — no other candidate to fall back to. The first
    /// photo lands there (the rule's explicit target). Once it is full, the next photo has nowhere to go:
    /// <c>fallback: fail</c> means the ONLY candidate the rule names is also the only candidate placement is
    /// allowed to consider, so the answer is <c>507 InsufficientStorage</c> rather than a silent placement
    /// onto a partition the rule never named.</summary>
    [Fact]
    public async Task A_rule_targeting_one_partition_places_there_and_falls_back_to_507_once_it_is_full()
    {
        using var client = _factory.CreateClient();
        await AddFivePartitionsAsync(local: 4 * MiB, gdrive: 4 * MiB, onedrive: 2 * MiB, dropbox: 4 * MiB);

        var rulesBody = new
        {
            rules = new object[]
            {
                new
                {
                    name = "photos-to-onedrive",
                    enabled = true,
                    match = new { pathGlob = "/photos/**" },
                    targets = new object[] { new { partition = OnedriveFake } },
                    fallback = "fail",
                },
            },
        };
        using (var putRules = await client.PutAsJsonAsync("/v1/rules", rulesBody, PspsJsonOptions.Web, Ct))
        {
            putRules.EnsureSuccessStatusCode();
        }

        const long PhotoSize = 1 * MiB;

        using (var first = await client.PutContentAsync("/photos/a.jpg", TestData.RandomBytes((int)PhotoSize, seed: 20_101), ct: Ct))
        {
            first.StatusCode.Should().Be(HttpStatusCode.Created);
            first.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be(OnedriveFake, "the rule's explicit (and only) target");
        }

        using (var second = await client.PutContentAsync("/photos/b.jpg", TestData.RandomBytes((int)PhotoSize, seed: 20_102), ct: Ct))
        {
            second.StatusCode.Should().Be(HttpStatusCode.Created);
            second.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be(OnedriveFake);
        }

        // onedrive-fake's 2 MiB is now spent; fallback: fail means there is nothing else the rule allows.
        using var overflow = await client.PutContentAsync("/photos/c.jpg", TestData.RandomBytes((int)PhotoSize, seed: 20_103), ct: Ct);
        overflow.StatusCode.Should().Be((HttpStatusCode)507);
        var envelope = await Envelope.ReadAsync(overflow, Ct);
        envelope.Code.Should().Be("InsufficientStorage");

        var rejected = envelope.Details!.Value.GetProperty("rejected").EnumerateArray().ToList();
        var onedriveRejection = rejected.Should().ContainSingle(r => r.GetProperty("partition").GetString() == OnedriveFake, "onedrive-fake is the rule's only target").Subject;
        onedriveRejection.GetProperty("reason").GetString().Should().Contain("free", "it was rejected for being out of room, not for being off the rule's target list");
    }

    /// <summary>The same fallback SHAPE as the rule above, but the filter is a declared-size capability
    /// rather than a rule (M10.3, ADR-0023): a resumable upload that never declares a total (<c>size:
    /// null</c>) cannot go to <c>onedrive-fake</c>, which advertises
    /// <see cref="AdapterCapabilities.RequiresUploadLength"/>. With four other candidates still open, the
    /// upload is not failed — it is placed on one of THEM, exactly the way <c>UploadsUnknownSizeTests</c>
    /// proves the 507 half of this when onedrive-fake is the ONLY candidate.
    ///
    /// <para><b>Why onedrive-fake is given the LARGEST capacity here (M10.10 review fix, I1):</b>
    /// <see cref="Psps.Core.Placement.PlacementEngine"/>'s ordering is free-space descending, then priority
    /// descending, then name ordinal ascending — with five EQUAL capacities the tie-break alone puts
    /// <c>dropbox-fake</c> first and <c>onedrive-fake</c> last, so this fact would pass even with the
    /// declared-size check at <c>UploadPreparer.PrepareOneAsync</c> deleted outright: onedrive-fake would
    /// never be the first candidate walked either way. Giving it double everyone else's free space makes it
    /// the FIRST candidate on free space alone, so skipping it is the only reason the completed upload can
    /// land anywhere else — and with the four survivors tied at 4 MiB, the name tie-break makes the landing
    /// partition deterministic (<c>dropbox-fake</c>, alphabetically first of the four).</para></summary>
    [Fact]
    public async Task An_upload_of_unknown_size_skips_the_partition_that_requires_a_declared_length()
    {
        using var client = _factory.CreateClient();
        await AddFivePartitionsAsync(local: 4 * MiB, gdrive: 4 * MiB, onedrive: 8 * MiB, dropbox: 4 * MiB);

        using var begin = await client.BeginUploadAsync(new { path = "/misc/no-size.bin", size = (long?)null, overwrite = true }, Ct);
        begin.StatusCode.Should().Be(HttpStatusCode.Created, "four candidates besides onedrive-fake can still take an upload of unknown size");

        var session = await begin.JsonAsync(Ct);
        var uploadId = session.GetProperty("uploadId").GetString()!;

        var payload = TestData.RandomBytes(4096, seed: 20_201);
        using (var part = await client.PutPartAsync(uploadId, 1, payload, Ct))
        {
            part.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload));
        using var complete = await client.CompleteUploadAsync(uploadId, sha, Ct);
        complete.StatusCode.Should().Be(HttpStatusCode.Created);
        var landedPartition = complete.Headers.GetValues("X-Psps-Partition").Single();

        // onedrive-fake has the MOST free space of the five (8 MiB against everyone else's 4 MiB), so
        // free-space-descending placement would pick it FIRST absent the RequiresUploadLength filter — this
        // is what makes the assertion below actually exercise the filter rather than a name tie-break that
        // would have skipped onedrive-fake anyway.
        landedPartition.Should().Be(DropboxFake, "onedrive-fake requires a declared upload length and is filtered out despite having the most free space; the four survivors are tied at 4 MiB, and dropbox-fake wins the ordinal name tie-break");

        (await client.GetBytesAsync("/misc/no-size.bin", Ct)).Should().Equal(payload);
    }

    /// <summary>FS §20 scenario 7 across provider KINDS: draining <c>dropbox-fake</c> (uploaded to by
    /// explicit <c>X-Psps-Partition</c> override, so every file's starting partition is known) migrates every
    /// blob onto the other four — LocalFs ×2, gdrive-fake and onedrive-fake — with paths unchanged
    /// (<c>Scenario7DrainTests</c> already proves the same mechanics across three same-kind LocalFs
    /// partitions; this proves it survives migration TARGETS whose adapter kind differs from the source's,
    /// including a target that requires a declared upload length — <c>BlobMigrator</c> always knows the
    /// blob's size, so <c>onedrive-fake</c> is as valid a landing spot as any other).
    ///
    /// <para><b>Why the four surviving targets genuinely each take one blob (M10.10 review fix, M1):</b> four
    /// files of EQUAL size against four targets of EQUAL, untouched capacity means free-space-descending
    /// placement (<see cref="Psps.Core.Placement.PlacementEngine"/>) round-robins them — the first blob's
    /// landing partition drops below the other three's free space, so the SECOND blob lands on one of the
    /// remaining three (tied, so the name tie-break picks the alphabetically-first of THEM), and so on. With
    /// four blobs and four targets this exhausts every target exactly once — a real spread across provider
    /// kinds, not four blobs landing on whichever one target free-space ordering would always prefer while
    /// untouched. The test asserts the spread directly rather than assuming the exact per-blob assignment, so
    /// it stays meaningful if <c>BlobMigrator</c>'s per-blob re-evaluation ever changes shape.</para>
    ///
    /// <para>A share created before the drain is asserted to still serve the same bytes at the same URL
    /// afterwards — "shares unchanged" is not merely the path staying put, it is the link itself surviving
    /// the migration untouched.</para></summary>
    [Fact]
    public async Task Draining_a_partition_migrates_its_blobs_across_provider_kinds_with_paths_and_shares_unchanged()
    {
        using var client = _factory.CreateClient();
        await AddFivePartitionsAsync(local: 4 * MiB, gdrive: 4 * MiB, onedrive: 4 * MiB, dropbox: 2 * MiB);

        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var i = 0; i < 4; i++)
        {
            var path = $"/vol/f{i}.bin";
            payloads[path] = TestData.RandomBytes(64 * (int)KiB, seed: 20_300 + i);
            using var put = await client.PutContentAsync(
                path, payloads[path], request => request.Headers.Add("X-Psps-Partition", DropboxFake), Ct);
            put.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        // A share on one of them, created BEFORE the drain — the fact this proves is that the token and the
        // URL survive a migration of the object it points at, not merely that the path does.
        string shareUrl;
        using (var shared = await client.PostAsJsonAsync("/v1/shares", new { path = "/vol/f0.bin", expiresIn = "P7D" }, PspsJsonOptions.Web, Ct))
        {
            shared.StatusCode.Should().Be(HttpStatusCode.Created);
            var shareJson = await shared.JsonAsync(Ct);
            shareUrl = new Uri(shareJson.GetProperty("url").GetString()!).PathAndQuery;
        }

        using (var anonymousBefore = _factory.CreateClient(""))
        using (var before = await anonymousBefore.GetAsync(shareUrl, Ct))
        {
            before.StatusCode.Should().Be(HttpStatusCode.OK);
            (await before.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(payloads["/vol/f0.bin"]);
        }

        string jobId;
        using (var patch = await client.PatchAsJsonAsync($"/v1/partitions/{DropboxFake}", new { state = "draining" }, PspsJsonOptions.Web, Ct))
        {
            patch.StatusCode.Should().Be(HttpStatusCode.OK);
            patch.Headers.TryGetValues("X-Psps-Job", out var values).Should().BeTrue("the drain PATCH must name the job it started");
            jobId = values!.Single();
        }

        var job = await JobsHttp.WaitForTerminalAsync(client, jobId, Ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "the drain's error was: {0}", job.GetProperty("error"));

        var drained = await PartitionByNameAsync(client, DropboxFake);
        drained.GetProperty("drained").GetBoolean().Should().BeTrue();
        drained.GetProperty("usedBytes").GetInt64().Should().Be(0);

        var landedOn = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, content) in payloads)
        {
            var stat = await StatAsync(client, path);
            var partitionName = stat.GetProperty("partition").GetProperty("name").GetString()!;
            partitionName.Should().BeOneOf(LocalA, LocalB, GdriveFake, OnedriveFake, "the drain must move every blob off dropbox-fake, onto a DIFFERENT provider kind");
            landedOn.Add(partitionName);
            (await client.GetBytesAsync(path, Ct)).Should().Equal(content, "'{0}' must read its own bytes from wherever the drain put it", path);
        }

        // Four equal-size blobs against four equal, untouched-capacity targets genuinely spread across all
        // four (see the class doc comment above) — not merely "landed somewhere legal". In particular
        // onedrive-fake, which requires a declared upload length, must be among them: BlobMigrator always
        // knows the blob's size, so a target that filters unknown-size uploads is still a fully valid
        // migration destination.
        landedOn.Should().HaveCount(4, "four blobs against four equal-capacity targets must round-robin across all of them, not pile onto whichever one free-space ordering happens to prefer first");
        landedOn.Should().Contain(OnedriveFake, "onedrive-fake requiring a declared upload length must not stop it from being a valid drain target");

        // The exact same URL and token, no re-creation: the share followed the node across the migration.
        using var anonymousAfter = _factory.CreateClient("");
        using var after = await anonymousAfter.GetAsync(shareUrl, Ct);
        after.StatusCode.Should().Be(HttpStatusCode.OK, "the share must still resolve after its object moved to a different provider kind");
        (await after.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(payloads["/vol/f0.bin"], "the share serves the same bytes after the drain as before it");

        using var removed = await client.DeleteAsync($"/v1/partitions/{DropboxFake}", Ct);
        removed.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>Creates the five partitions this class's facts share the shape of: two ordinary LocalFs
    /// partitions and three <see cref="FakeOAuthAdapterFactory"/> stand-ins registered under the
    /// <c>gdrive</c>/<c>onedrive</c>/<c>dropbox</c> kinds (<see cref="InitializeAsync"/>). Each caller picks
    /// its own capacities, since every fact needs a different shape to make its own placement outcome
    /// deterministic.</summary>
    private async Task AddFivePartitionsAsync(long local, long gdrive, long onedrive, long dropbox)
    {
        await _factory.AddLocalFsPartitionAsync(LocalA, local);
        await _factory.AddLocalFsPartitionAsync(LocalB, local);
        await AddFakeOAuthPartitionAsync(GdriveFake, "gdrive", gdrive);
        await AddFakeOAuthPartitionAsync(OnedriveFake, "onedrive", onedrive);
        await AddFakeOAuthPartitionAsync(DropboxFake, "dropbox", dropbox);
    }

    /// <summary>Creates a partition of an OAuth-shaped provider kind directly with a <c>refreshToken</c>
    /// already in the config — the same shortcut <c>DropboxCaseGuardTests</c> uses to stand up a fake OAuth
    /// partition without driving the whole consent flow, since nothing here is testing OAuth itself.</summary>
    private async Task AddFakeOAuthPartitionAsync(string name, string provider, long capacityBytes)
    {
        var path = Path.Combine(_factory.PartitionsRoot, name);
        Directory.CreateDirectory(path);

        using var client = _factory.CreateClient();
        using var response = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name, provider, config = new { path, refreshToken = "fake-refresh-token", capacityBytes } },
            PspsJsonOptions.Web,
            Ct);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(Ct);
            throw new InvalidOperationException($"Failed to create stand-in partition '{name}' ({provider}): {response.StatusCode} {body}");
        }
    }

    private static async Task<JsonElement> StatAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(HttpExtensions.StatUri(path), Ct);
        response.EnsureSuccessStatusCode();
        return await response.JsonAsync(Ct);
    }

    private static async Task<JsonElement> PartitionByNameAsync(HttpClient client, string name)
    {
        using var response = await client.GetAsync($"/v1/partitions/{name}", Ct);
        response.EnsureSuccessStatusCode();
        return await response.JsonAsync(Ct);
    }

    private static async Task<List<JsonElement>> AllPartitionsAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/v1/partitions", Ct);
        response.EnsureSuccessStatusCode();
        var json = await response.JsonAsync(Ct);
        return [.. json.EnumerateArray()];
    }

    private static async Task<long> TotalUsedAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/v1/status", Ct);
        response.EnsureSuccessStatusCode();
        var json = await response.JsonAsync(Ct);
        return json.GetProperty("totals").GetProperty("usedBytes").GetInt64();
    }
}
