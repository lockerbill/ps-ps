using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Security;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Server.Tests.Fakes;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Partitions;

/// <summary>A rotated OAuth refresh token is written back into the partition's encrypted config (DS §9.1,
/// ADR-0026) — the carry that makes a OneDrive partition survive a restart after Entra has rotated its token.
/// Every fact runs the real server over a <see cref="RotatingOAuthAdapterFactory"/>, whose adapter spends the
/// production <c>RefreshTokenSource</c> before every provider call against a <see cref="RotatingTokenEndpoint"/>
/// that accepts exactly one refresh token at a time and refuses everything else with <c>invalid_grant</c>.
///
/// <para>What these pin (review focus 2): the stored value is the NEWEST token, as ciphertext, and never in a
/// log line; the write-back does not move <c>updated_at</c>, so the registry keeps the adapter that holds the
/// token rather than rebuilding it; a restart spends the stored token successfully; and a write-back that
/// cannot land — the partition removed under it — neither fails the provider call nor goes unreported.</para>
///
/// <para>One host per fact (not per class): the endpoint's single valid token is shared state, and a fact
/// that rotated it would break the next one's partition.</para></summary>
public sealed class RefreshTokenWriteBackTests
{
    [Fact]
    public async Task A_rotation_during_the_adds_preflight_is_what_the_row_is_created_with()
    {
        var ct = TestContext.Current.CancellationToken;
        var endpoint = new RotatingTokenEndpoint();
        await using var factory = await StartAsync(endpoint);

        var id = await AddAsync(factory, "rot-preflight", ct);

        endpoint.Current.Should().NotBe(RotatingTokenEndpoint.InitialRefreshToken, "the pre-flight health check spent the submitted token");
        (await StoredTokenAsync(factory, id, ct)).Should().Be(endpoint.Current, "the seed token is dead the moment the pre-flight rotated it");

        var health = await CheckHealthAsync(factory, id, ct);
        health.Should().BeTrue();
        endpoint.Refusals.Should().Be(0);
    }

    [Fact]
    public async Task One_provider_call_writes_the_rotated_token_back_encrypted_without_rebuilding_the_adapter()
    {
        var ct = TestContext.Current.CancellationToken;
        var endpoint = new RotatingTokenEndpoint();
        var provider = new RotatingOAuthAdapterFactory(endpoint);
        await using var factory = await StartAsync(endpoint, provider);
        var id = await AddAsync(factory, "rot-one-call", ct);

        var before = await ReadPartitionAsync(factory, id, ct);
        var registry = factory.Services.GetRequiredService<IAdapterRegistry>();
        var adapter = await registry.GetAsync(before, ct);
        var builtBefore = provider.Built.Count;
        var tokenBefore = endpoint.Current;
        var mark = factory.Logs.Mark();

        await adapter.GetQuotaAsync(ct);

        endpoint.Current.Should().NotBe(tokenBefore, "one provider call is one rotation on this endpoint");
        var after = await ReadPartitionAsync(factory, id, ct);
        var stored = RawStoredToken(after);
        stored.Should().StartWith("enc:v1:", "a secret is encrypted at rest (DS §9.1)");
        stored.Should().NotContain(endpoint.Current);
        Decrypt(factory, stored).Should().Be(endpoint.Current);

        after.UpdatedAt.Should().Be(before.UpdatedAt, "a token write-back is not a configuration change");
        (await registry.GetAsync(after, ct)).Should().BeSameAs(adapter, "the adapter that rotated the token is still the live one");
        provider.Built.Count.Should().Be(builtBefore, "nothing was rebuilt");

        var logged = factory.Logs.TextSince(mark);
        foreach (var issued in endpoint.Issued)
        {
            logged.Should().NotContain(issued, "no token value may reach a log line");
        }
    }

    /// <summary>Many calls at once on one adapter: the token source's single-flight section serialises the
    /// refreshes AND their write-backs, so whatever order the callers arrive in, what is stored at the end is
    /// the last token the endpoint issued.</summary>
    [Fact]
    public async Task Concurrent_provider_calls_leave_the_newest_token_stored()
    {
        var ct = TestContext.Current.CancellationToken;
        var endpoint = new RotatingTokenEndpoint();
        await using var factory = await StartAsync(endpoint);
        var id = await AddAsync(factory, "rot-concurrent", ct);

        var adapter = await factory.Services.GetRequiredService<IAdapterRegistry>().GetAsync(await ReadPartitionAsync(factory, id, ct), ct);
        var tokenBefore = endpoint.Current;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => adapter.GetQuotaAsync(ct)));

        endpoint.Refusals.Should().Be(0, "no caller ever presented a spent token");
        endpoint.Current.Should().NotBe(tokenBefore);
        (await StoredTokenAsync(factory, id, ct)).Should().Be(endpoint.Current);
    }

    /// <summary>The point of the whole carry: after a restart the adapter is built from the index, and the
    /// endpoint refuses every token but the newest — so a health check that passes proves the index held it.</summary>
    [Fact]
    public async Task A_restart_spends_the_rotated_token()
    {
        var ct = TestContext.Current.CancellationToken;
        var endpoint = new RotatingTokenEndpoint();
        await using var factory = await StartAsync(endpoint);
        var id = await AddAsync(factory, "rot-restart", ct);
        (await CheckHealthAsync(factory, id, ct)).Should().BeTrue();
        (await CheckHealthAsync(factory, id, ct)).Should().BeTrue();

        await factory.RestartAsync();

        (await CheckHealthAsync(factory, id, ct)).Should().BeTrue("the restarted adapter must be built from the rotated token, not the seed");
        endpoint.Refusals.Should().Be(0);
        await WaitUntilStoredIsCurrentAsync(factory, endpoint, id, ct);
    }

    /// <summary>A partition removed while one of its provider calls is mid-refresh: the call still completes
    /// with the token the provider issued, and the lost write-back is one Warning naming the partition —
    /// never the token.</summary>
    [Fact]
    public async Task A_write_back_racing_a_partition_delete_completes_the_provider_call_and_logs_one_warning()
    {
        var ct = TestContext.Current.CancellationToken;
        var endpoint = new RotatingTokenEndpoint();
        await using var factory = await StartAsync(endpoint);
        var id = await AddAsync(factory, "rot-delete-race", ct);
        var adapter = await factory.Services.GetRequiredService<IAdapterRegistry>().GetAsync(await ReadPartitionAsync(factory, id, ct), ct);

        endpoint.Hold();
        var call = adapter.GetQuotaAsync(ct);
        await endpoint.Entered.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var mark = factory.Logs.Mark();
        using (var client = factory.CreateClient())
        using (var deleted = await client.DeleteAsync($"/v1/partitions/{id}", ct))
        {
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync(ct));
        }

        endpoint.Release();
        var act = async () => await call.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await act.Should().NotThrowAsync("the provider already issued the token; the index's trouble is not the call's");

        factory.Logs.WarningsSince(mark).Should().ContainSingle("one lost write-back, one Warning").Which.Should().Contain(id);
        var logged = factory.Logs.TextSince(mark);
        foreach (var issued in endpoint.Issued)
        {
            logged.Should().NotContain(issued, "no token value may reach a log line, its exception or its properties");
        }
    }

    /// <summary>ADR-0030 closes ADR-0026 point 4's window. A reauth commits its new grant, and until the
    /// registry is next asked for the partition the old adapter is still live. A rotation it finishes in that
    /// window is refused by the database, because the adapter was built from an <c>updated_at</c> the reauth
    /// has since moved. The reauth's token stays stored, and the refusal is one Warning naming the
    /// partition.</summary>
    [Fact]
    public async Task A_rotation_after_a_reauth_commit_is_refused_before_the_old_adapter_is_retired()
    {
        var ct = TestContext.Current.CancellationToken;
        var endpoint = new RotatingTokenEndpoint();
        await using var factory = await StartAsync(endpoint);
        var id = await AddAsync(factory, "rot-reauth-race", ct);
        var built = await ReadPartitionAsync(factory, id, ct);
        var adapter = await factory.Services.GetRequiredService<IAdapterRegistry>().GetAsync(built, ct);
        var mark = factory.Logs.Mark();

        endpoint.Hold();
        var call = adapter.GetQuotaAsync(ct);
        await endpoint.Entered.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // The reauth's commit, shaped as CompleteReauthAsync makes it, but WITHOUT asking the registry for the
        // partition: the adapter mid-refresh is not retired, so only the database can refuse its write-back.
        const string Granted = "rt-reauth-grant-1";
        var config = (JsonNode.Parse(built.ConfigJson) as JsonObject)!;
        config["refreshToken"] = factory.Services.GetRequiredService<ISecretProtector>().Protect(Granted);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPartitionRepository>()
                .ReplaceConfigAsync(id, config.ToJsonString(), built.UpdatedAt.AddSeconds(1), ct);
        }

        endpoint.Release();
        var act = async () => await call.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await act.Should().NotThrowAsync("the provider already issued the token; a refused write-back is not the call's failure");

        (await StoredTokenAsync(factory, id, ct)).Should().Be(Granted, "the old grant's rotation must not overwrite the reauth's token");
        factory.Logs.WarningsSince(mark).Should().ContainSingle("one refused write-back, one Warning").Which.Should().Contain(id);
        var logged = factory.Logs.TextSince(mark);
        foreach (var issued in endpoint.Issued)
        {
            logged.Should().NotContain(issued, "no token value may reach a log line");
        }
    }

    /// <summary>The PATCH half of ADR-0030: a PATCH reads the row, a rotation's write-back lands, then the
    /// PATCH saves. The save no longer writes <c>config_json</c>, so the rotated token survives, and the
    /// adapter the PATCH's new <c>updated_at</c> rebuilds spends it.</summary>
    [Fact]
    public async Task A_patch_racing_a_write_back_keeps_the_written_back_token()
    {
        var ct = TestContext.Current.CancellationToken;
        var endpoint = new RotatingTokenEndpoint();
        var hook = new BeforePartitionUpdate();
        await using var factory = await StartAsync(endpoint, services: hook.Install);
        var id = await AddAsync(factory, "rot-patch-race", ct);
        var adapter = await factory.Services.GetRequiredService<IAdapterRegistry>().GetAsync(await ReadPartitionAsync(factory, id, ct), ct);
        var tokenBefore = endpoint.Current;

        // Runs inside the PATCH, after it has read the row and before it saves: one provider call on the live
        // adapter, which rotates the token and writes it back.
        hook.Arm(adapter.GetQuotaAsync);
        using (var client = factory.CreateClient())
        using (var patched = await client.PatchAsJsonAsync($"/v1/partitions/{id}", new { priority = 42 }, ct))
        {
            patched.IsSuccessStatusCode.Should().BeTrue(await patched.Content.ReadAsStringAsync(ct));
        }

        hook.Ran.Should().BeTrue("the write-back has to land inside the PATCH for this to be a race");
        endpoint.Current.Should().NotBe(tokenBefore);
        var after = await ReadPartitionAsync(factory, id, ct);
        after.Priority.Should().Be(42);
        Decrypt(factory, RawStoredToken(after)).Should().Be(endpoint.Current, "the PATCH's stale copy of the config must not roll the write-back back");

        (await CheckHealthAsync(factory, id, ct)).Should().BeTrue("the adapter rebuilt after the PATCH spends the stored token");
        endpoint.Refusals.Should().Be(0);
    }

    /// <summary>The host's writer is the best-effort layer: a write-back for a partition that is gone is a
    /// Warning, not an exception — while <see cref="PartitionService.PersistSecretAsync"/> underneath stays
    /// strict about it.</summary>
    [Fact]
    public async Task A_write_back_for_a_partition_that_no_longer_exists_is_logged_not_thrown()
    {
        var ct = TestContext.Current.CancellationToken;
        var endpoint = new RotatingTokenEndpoint();
        await using var factory = await StartAsync(endpoint);
        const string Missing = "p_01JMISSINGPARTITION00000000";
        const string Value = "rt-never-logged-42";

        var mark = factory.Logs.Mark();
        var writer = factory.Services.GetRequiredService<IPartitionSecretWriter>();
        await writer.PersistSecretAsync(Missing, DateTimeOffset.UtcNow, "refreshToken", Value, ct);

        var warnings = factory.Logs.WarningsSince(mark);
        warnings.Should().ContainSingle().Which.Should().Contain(Missing);
        factory.Logs.TextSince(mark).Should().NotContain(Value);

        await using var scope = factory.Services.CreateAsyncScope();
        var strict = () => scope.ServiceProvider.GetRequiredService<PartitionService>().PersistSecretAsync(Missing, DateTimeOffset.UtcNow, "refreshToken", Value, ct);
        await strict.Should().ThrowAsync<NotFoundException>();
    }

    /// <summary>The write-back channel is for secrets only: a field the schema does not mark secret is
    /// refused, so no adapter can use it to rewrite, say, the directory a partition points at.</summary>
    [Theory]
    [InlineData("path")]
    [InlineData("accountEmail")]
    [InlineData("notInTheSchema")]
    public async Task PersistSecretAsync_refuses_a_field_that_is_not_a_secret(string field)
    {
        var ct = TestContext.Current.CancellationToken;
        var endpoint = new RotatingTokenEndpoint();
        await using var factory = await StartAsync(endpoint);
        var id = await AddAsync(factory, "rot-non-secret", ct);
        var before = await ReadPartitionAsync(factory, id, ct);
        var configBefore = before.ConfigJson;

        await using var scope = factory.Services.CreateAsyncScope();
        var act = () => scope.ServiceProvider.GetRequiredService<PartitionService>().PersistSecretAsync(id, before.UpdatedAt, field, "/somewhere/else", ct);

        await act.Should().ThrowAsync<ArgumentException>();
        (await ReadPartitionAsync(factory, id, ct)).ConfigJson.Should().Be(configBefore);
    }

    private static async Task<PspsFactory> StartAsync(
        RotatingTokenEndpoint endpoint,
        RotatingOAuthAdapterFactory? provider = null,
        Action<IServiceCollection>? services = null)
    {
        var adapters = provider ?? new RotatingOAuthAdapterFactory(endpoint);
        return await PspsFactory.CreateAsync(options =>
        {
            options.CreateDefaultPartition = false;
            options.ConfigureServices = collection =>
            {
                collection.ReplaceAdapterFactory(adapters);
                services?.Invoke(collection);
            };

            // Only the sweep at startup, never one mid-fact: a background refresh between a fact's call and its
            // read of the index would make "the stored token is the endpoint's current one" a race.
            options.ExtraConfig["Health:Interval"] = "01:00:00";
        });
    }

    private static async Task<string> AddAsync(PspsFactory factory, string name, CancellationToken ct)
    {
        var path = Path.Combine(factory.PartitionsRoot, name);
        Directory.CreateDirectory(path);

        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync(
            "/v1/partitions",
            new
            {
                name,
                provider = RotatingOAuthAdapterFactory.Kind,
                config = new { path, refreshToken = RotatingTokenEndpoint.InitialRefreshToken },
            },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        return (await response.JsonAsync(ct)).GetProperty("id").GetString()!;
    }

    private static async Task<bool> CheckHealthAsync(PspsFactory factory, string id, CancellationToken ct)
    {
        using var client = factory.CreateClient();
        using var response = await client.PostAsync($"/v1/partitions/{id}/health", content: null, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        return (await response.JsonAsync(ct)).GetProperty("health").GetProperty("ok").GetBoolean();
    }

    private static async Task<Partition> ReadPartitionAsync(PspsFactory factory, string id, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPartitionRepository>().GetByIdAsync(id, ct)
            ?? throw new InvalidOperationException($"partition {id} is gone");
    }

    private static string RawStoredToken(Partition partition) =>
        (JsonNode.Parse(partition.ConfigJson) as JsonObject)!["refreshToken"]!.GetValue<string>();

    private static string Decrypt(PspsFactory factory, string stored) =>
        factory.Services.GetRequiredService<ISecretProtector>().Unprotect(stored);

    private static async Task<string> StoredTokenAsync(PspsFactory factory, string id, CancellationToken ct) =>
        Decrypt(factory, RawStoredToken(await ReadPartitionAsync(factory, id, ct)));

    /// <summary>After a restart the startup health sweep may be refreshing at the same moment as the fact, so
    /// "stored is current" is awaited until the two settle rather than read once.</summary>
    private static async Task WaitUntilStoredIsCurrentAsync(PspsFactory factory, RotatingTokenEndpoint endpoint, string id, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        string stored;
        do
        {
            stored = await StoredTokenAsync(factory, id, ct);
            if (stored == endpoint.Current)
            {
                return;
            }

            await Task.Delay(50, ct);
        }
        while (DateTime.UtcNow < deadline);

        stored.Should().Be(endpoint.Current);
    }

    /// <summary>Runs one armed action inside <see cref="IPartitionRepository.UpdateAsync"/>, before the save:
    /// the instant a PATCH has read its copy of the row and not yet written it. Installed by wrapping the
    /// host's own repository, so everything else goes to the real one unchanged.</summary>
    private sealed class BeforePartitionUpdate
    {
        private Func<CancellationToken, Task>? _armed;

        public bool Ran { get; private set; }

        public void Arm(Func<CancellationToken, Task> action) => _armed = action;

        public void Install(IServiceCollection services)
        {
            var real = services.Single(d => d.ServiceType == typeof(IPartitionRepository));
            var implementation = real.ImplementationType
                ?? throw new InvalidOperationException("IPartitionRepository is expected to be registered by type.");
            services.Remove(real);
            services.AddScoped<IPartitionRepository>(sp => new Hooked(
                (IPartitionRepository)ActivatorUtilities.CreateInstance(sp, implementation),
                this));
        }

        private async Task RunAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _armed, null) is { } action)
            {
                await action(ct);
                Ran = true;
            }
        }

        private sealed class Hooked(IPartitionRepository inner, BeforePartitionUpdate hook) : IPartitionRepository
        {
            public async Task UpdateAsync(Partition p, CancellationToken ct)
            {
                await hook.RunAsync(ct);
                await inner.UpdateAsync(p, ct);
            }

            public Task<IReadOnlyList<Partition>> GetAllAsync(CancellationToken ct) => inner.GetAllAsync(ct);

            public Task<Partition?> GetByIdAsync(string id, CancellationToken ct) => inner.GetByIdAsync(id, ct);

            public Task<Partition?> GetByNameAsync(string name, CancellationToken ct) => inner.GetByNameAsync(name, ct);

            public Task<Partition?> GetByIdOrNameAsync(string idOrName, CancellationToken ct) => inner.GetByIdOrNameAsync(idOrName, ct);

            public Task AddAsync(Partition p, CancellationToken ct) => inner.AddAsync(p, ct);

            public Task DeleteAsync(string id, CancellationToken ct) => inner.DeleteAsync(id, ct);

            public Task AdjustUsedBytesAsync(string id, long delta, CancellationToken ct) => inner.AdjustUsedBytesAsync(id, delta, ct);

            public Task RecordHealthAsync(string id, bool ok, string? error, DateTimeOffset checkedAt, bool shrinkCapacityToUsed, bool authFailure, CancellationToken ct) =>
                inner.RecordHealthAsync(id, ok, error, checkedAt, shrinkCapacityToUsed, authFailure, ct);

            public Task SetStateAsync(string id, PartitionState state, string? previousState, CancellationToken ct) =>
                inner.SetStateAsync(id, state, previousState, ct);

            public Task RecordQuotaAsync(string id, long? capacityBytes, long? providerUsedBytes, CancellationToken ct) =>
                inner.RecordQuotaAsync(id, capacityBytes, providerUsedBytes, ct);

            public Task ClearCapacityShrinkAsync(string id, CancellationToken ct) => inner.ClearCapacityShrinkAsync(id, ct);

            public Task<bool> UpdateConfigFieldAsync(string partitionId, string field, string encryptedValue, DateTimeOffset expectedUpdatedAt, CancellationToken ct) =>
                inner.UpdateConfigFieldAsync(partitionId, field, encryptedValue, expectedUpdatedAt, ct);

            public Task ReplaceConfigAsync(string partitionId, string configJson, DateTimeOffset updatedAt, CancellationToken ct) =>
                inner.ReplaceConfigAsync(partitionId, configJson, updatedAt, ct);

            public Task<int> CountBlobsAsync(string partitionId, CancellationToken ct) => inner.CountBlobsAsync(partitionId, ct);
        }
    }
}
