using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Server.Tests.Fakes;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>FS §20 scenario 11 — the CI-runnable half. The scenario itself is a manual procedure against a
/// real Google account (revoke the grant at myaccount.google.com; the steps and the expected timings are in
/// <c>docs/providers/gdrive.md</c>), because nothing in a test can revoke a real OAuth grant. What CAN be
/// proven here is every mechanism the scenario depends on, with a <see cref="FakeOAuthAdapterFactory"/>
/// registered under the <c>gdrive</c> kind and its health probe faulted with a
/// <see cref="StorageAuthException"/> — exactly what the Drive adapter raises when Google answers
/// <c>invalid_grant</c> (DS §7.3):
///
/// <list type="number">
/// <item>the background sweep flips the partition to <c>unreachable</c> with <c>authFailure: true</c> within
/// one health interval, in <c>GET /v1/partitions/{id}</c> and in <c>GET /v1/status</c> (what
/// <c>psps status</c> prints);</item>
/// <item>reads of that partition's files fail fast with <c>503 PartitionUnavailable</c>;</item>
/// <item>a second Drive partition keeps serving reads and keeps taking new uploads;</item>
/// <item><c>reauth</c> + <c>reauth/complete</c>, with the grant working again, restores the partition to
/// <c>active</c> and its files to readable.</item>
/// </list>
///
/// <para>Both partitions declare a <c>capacityBytes</c> so placement is decided by the values this test set
/// rather than by the free space of whatever drive the temp directory lives on: free-space-descending is the
/// first placement key (DS §8.2), so the 16 GiB partition always wins while it is healthy.</para></summary>
public sealed class Scenario11RevokedGrantTests : IAsyncLifetime
{
    private const string Provider = "gdrive";
    private const string RedirectUri = "http://127.0.0.1:1234/callback/";

    /// <summary>The partition the revoked grant belongs to. The larger capacity makes it the placement
    /// winner while it is healthy.</summary>
    private const string Revoked = "drive-revoked";
    private const long RevokedCapacity = 16L * 1024 * 1024 * 1024;

    /// <summary>The other Drive account, which the revocation must not touch.</summary>
    private const string Healthy = "drive-healthy";
    private const long HealthyCapacity = 8L * 1024 * 1024 * 1024;

    private static readonly byte[] RevokedContent = TestData.RandomBytes(2048, seed: 11);
    private static readonly byte[] HealthyContent = TestData.RandomBytes(4096, seed: 22);

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        FaultyAdapterControl.Reset(Revoked);
        FaultyAdapterControl.Reset(Healthy);

        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.CreateDefaultPartition = false;
            options.ConfigureServices = services =>
                services.ReplaceAdapterFactory(new FakeOAuthAdapterFactory(Provider));

            // One second is "one health interval" for this test: the scenario's claim is that the sweep —
            // not an on-demand check the test asked for — is what flips the partition.
            options.ExtraConfig["Health:Interval"] = "00:00:01";
        });
    }

    public async ValueTask DisposeAsync()
    {
        FaultyAdapterControl.Reset(Revoked);
        FaultyAdapterControl.Reset(Healthy);
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task A_revoked_grant_goes_unreachable_within_one_sweep_blocks_only_its_own_reads_and_reauth_restores_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        // The healthy account is added first and alone, so its file lands on it without any placement
        // tie-break to reason about; the bigger account joins afterwards and wins every later placement.
        await AddDrivePartitionAsync(client, Healthy, HealthyCapacity, ct);
        await PutAsync(client, "/vol/healthy.bin", HealthyContent, Healthy, ct);

        var revokedId = (await AddDrivePartitionAsync(client, Revoked, RevokedCapacity, ct)).GetProperty("id").GetString()!;
        await PutAsync(client, "/vol/revoked.bin", RevokedContent, Revoked, ct);

        // The revocation itself: every provider call the partition makes from here is refused the way Drive
        // refuses one whose refresh token has been withdrawn (invalid_grant → StorageAuthException).
        FaultyAdapterControl.For(Revoked).FaultInjector = (_, _) =>
            new StorageAuthException(Provider, "invalid_grant: token has been expired or revoked");

        var flipped = await WaitForUnreachableAsync(client, revokedId, ct);
        flipped.GetProperty("state").GetString().Should().Be("unreachable", "the background sweep must flip a revoked grant within one health interval");
        flipped.GetProperty("health").GetProperty("ok").GetBoolean().Should().BeFalse();
        flipped.GetProperty("health").GetProperty("authFailure").GetBoolean().Should().BeTrue("an auth failure is what tells the user to re-authorise rather than wait");

        // What `psps status` prints comes from GET /v1/status, which carries its own copy of the health
        // block — so the scenario's "shows unreachable (authFailure)" is asserted there too.
        var status = await StatusPartitionAsync(client, Revoked, ct);
        status.GetProperty("state").GetString().Should().Be("unreachable");
        status.GetProperty("health").GetProperty("authFailure").GetBoolean().Should().BeTrue();

        using (var blocked = await client.GetAsync(HttpExtensions.ContentUri("/vol/revoked.bin"), ct))
        {
            blocked.StatusCode.Should().Be((HttpStatusCode)503);
            var envelope = await Envelope.ReadAsync(blocked, ct);
            envelope.Code.Should().Be("PartitionUnavailable");
            envelope.Message.Should().Contain(Revoked);
        }

        // The other account is untouched: it still serves its bytes, it is still active, and it takes the
        // upload that would have gone to the bigger partition.
        (await client.GetBytesAsync("/vol/healthy.bin", ct)).Should().Equal(HealthyContent);
        (await StatusPartitionAsync(client, Healthy, ct)).GetProperty("state").GetString().Should().Be("active");
        await PutAsync(client, "/vol/after-revocation.bin", TestData.RandomBytes(1024, seed: 33), Healthy, ct);

        // Re-authorising: the grant works again, so the health check CompleteReauthAsync runs must clear the
        // breaker in the same response.
        FaultyAdapterControl.For(Revoked).FaultInjector = null;
        var reauthorised = await ReauthAsync(client, revokedId, ct);
        reauthorised.GetProperty("state").GetString().Should().Be("active");
        reauthorised.GetProperty("health").GetProperty("ok").GetBoolean().Should().BeTrue();
        reauthorised.GetProperty("health").GetProperty("authFailure").GetBoolean().Should().BeFalse();

        (await client.GetBytesAsync("/vol/revoked.bin", ct)).Should().Equal(RevokedContent);
    }

    /// <summary>Adds a Drive partition the way the CLI does — <c>oauth/start</c>, then <c>POST /v1/partitions</c>
    /// carrying the state and the code — with a directory and a capacity of its own in <c>config</c>. The
    /// directory matters: <see cref="FakeOAuthAdapterFactory"/> only keeps the rest of the config when the
    /// caller names a <c>path</c>.</summary>
    private async Task<JsonElement> AddDrivePartitionAsync(HttpClient client, string name, long capacityBytes, CancellationToken ct)
    {
        var path = Path.Combine(_factory.DataDir, "partitions", name);
        Directory.CreateDirectory(path);

        using var started = await client.PostAsJsonAsync(
            "/v1/partitions/oauth/start",
            new { provider = Provider, redirectUri = RedirectUri, clientId = "test-client", clientSecret = "test-secret" },
            ct);
        started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync(ct));
        var state = (await started.JsonAsync(ct)).GetProperty("state").GetString()!;

        using var created = await client.PostAsJsonAsync(
            "/v1/partitions",
            new
            {
                name,
                provider = Provider,
                config = new { path, capacityBytes },
                oauth = new { state, code = FakeOAuthFlow.GoodCode },
            },
            ct);

        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(ct));
        return await created.JsonAsync(ct);
    }

    private static async Task<JsonElement> ReauthAsync(HttpClient client, string partitionId, CancellationToken ct)
    {
        using var begun = await client.PostAsJsonAsync($"/v1/partitions/{partitionId}/reauth", new { redirectUri = RedirectUri }, ct);
        begun.StatusCode.Should().Be(HttpStatusCode.OK, await begun.Content.ReadAsStringAsync(ct));
        var state = (await begun.JsonAsync(ct)).GetProperty("state").GetString()!;

        using var completed = await client.PostAsJsonAsync(
            $"/v1/partitions/{partitionId}/reauth/complete",
            new { state, code = FakeOAuthFlow.GoodCode },
            ct);

        completed.StatusCode.Should().Be(HttpStatusCode.OK, await completed.Content.ReadAsStringAsync(ct));
        return await completed.JsonAsync(ct);
    }

    /// <summary>Uploads and asserts which partition took it, so every read this test later makes is known to
    /// be served by the partition the assertion is about.</summary>
    private static async Task PutAsync(HttpClient client, string path, byte[] content, string expectedPartition, CancellationToken ct)
    {
        using var response = await client.PutContentAsync(path, content, ct: ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        response.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be(expectedPartition);
    }

    /// <summary>Polls <c>GET /v1/partitions/{id}</c> — never <c>POST /health</c> — so what the assertion
    /// observes is the scheduled sweep doing the work, as the scenario states.</summary>
    private static async Task<JsonElement> WaitForUnreachableAsync(HttpClient client, string partitionId, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        JsonElement partition;

        do
        {
            using var response = await client.GetAsync($"/v1/partitions/{partitionId}", ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            partition = await response.JsonAsync(ct);

            if (string.Equals(partition.GetProperty("state").GetString(), "unreachable", StringComparison.Ordinal))
            {
                return partition;
            }

            await Task.Delay(100, ct);
        }
        while (DateTime.UtcNow < deadline);

        return partition;
    }

    private static async Task<JsonElement> StatusPartitionAsync(HttpClient client, string name, CancellationToken ct)
    {
        using var response = await client.GetAsync("/v1/status", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return (await response.JsonAsync(ct))
            .GetProperty("partitions")
            .EnumerateArray()
            .Single(p => string.Equals(p.GetProperty("name").GetString(), name, StringComparison.Ordinal));
    }
}
