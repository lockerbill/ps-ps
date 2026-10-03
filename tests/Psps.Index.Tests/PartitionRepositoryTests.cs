using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

public sealed class PartitionRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static Partition NewPartition(string id, string name) =>
        new()
        {
            Id = id,
            Name = name,
            Provider = "localfs",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    [Fact]
    public async Task AddAsync_then_lookups_by_id_name_and_idOrName_all_find_it()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        var name = $"lookup-{id}";
        await repo.AddAsync(NewPartition(id, name), CancellationToken.None);

        (await repo.GetByIdAsync(id, CancellationToken.None))!.Name.Should().Be(name);
        (await repo.GetByNameAsync(name, CancellationToken.None))!.Id.Should().Be(id);
        (await repo.GetByIdOrNameAsync(id, CancellationToken.None))!.Id.Should().Be(id);
        (await repo.GetByIdOrNameAsync(name, CancellationToken.None))!.Id.Should().Be(id);
    }

    [Fact]
    public async Task GetAllAsync_includes_added_partitions()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        await repo.AddAsync(NewPartition(id, $"all-{id}"), CancellationToken.None);

        var all = await repo.GetAllAsync(CancellationToken.None);

        all.Select(p => p.Id).Should().Contain(id);
    }

    [Fact]
    public async Task AddAsync_duplicate_name_throws_AlreadyExistsException()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var name = $"dup-{Guid.NewGuid():N}";
        await repo.AddAsync(NewPartition(Id.New(Id.Partition), name), CancellationToken.None);

        var act = () => repo.AddAsync(NewPartition(Id.New(Id.Partition), name), CancellationToken.None);

        await act.Should().ThrowAsync<AlreadyExistsException>();
    }

    [Fact]
    public async Task AdjustUsedBytesAsync_applies_the_delta_in_a_single_update()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"adjust-{id}");
        partition.UsedBytes = 100;
        await repo.AddAsync(partition, CancellationToken.None);

        await repo.AdjustUsedBytesAsync(id, 50, CancellationToken.None);
        await repo.AdjustUsedBytesAsync(id, -20, CancellationToken.None);

        var updated = await repo.GetByIdAsync(id, CancellationToken.None);
        updated!.UsedBytes.Should().Be(130);
    }

    [Fact]
    public async Task UpdateAsync_persists_changes()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"update-{id}");
        await repo.AddAsync(partition, CancellationToken.None);

        partition.State = PartitionState.Draining;
        await repo.UpdateAsync(partition, CancellationToken.None);

        var updated = await repo.GetByIdAsync(id, CancellationToken.None);
        updated!.State.Should().Be(PartitionState.Draining);
    }

    [Fact]
    public async Task DeleteAsync_removes_the_partition()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        await repo.AddAsync(NewPartition(id, $"delete-{id}"), CancellationToken.None);

        await repo.DeleteAsync(id, CancellationToken.None);

        (await repo.GetByIdAsync(id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task PreviousState_round_trips_through_UpdateAsync()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"previous-state-{id}");
        partition.PreviousState = null;
        await repo.AddAsync(partition, CancellationToken.None);

        (await repo.GetByIdAsync(id, CancellationToken.None))!.PreviousState.Should().BeNull();

        partition.State = PartitionState.Unreachable;
        partition.PreviousState = "active";
        await repo.UpdateAsync(partition, CancellationToken.None);

        var unreachable = await repo.GetByIdAsync(id, CancellationToken.None);
        unreachable!.State.Should().Be(PartitionState.Unreachable);
        unreachable.PreviousState.Should().Be("active");

        // Health check recovery: state restored from previous_state, which is then cleared.
        partition.State = PartitionState.Active;
        partition.PreviousState = null;
        await repo.UpdateAsync(partition, CancellationToken.None);

        var recovered = await repo.GetByIdAsync(id, CancellationToken.None);
        recovered!.State.Should().Be(PartitionState.Active);
        recovered.PreviousState.Should().BeNull();
    }

    [Fact]
    public async Task CountBlobsAsync_counts_blobs_referencing_the_partition()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var nodes = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobRepository>();

        var partitionId = Id.New(Id.Partition);
        await partitions.AddAsync(NewPartition(partitionId, $"countblobs-{partitionId}"), CancellationToken.None);

        var nodeId = Id.New(Id.Node);
        await nodes.AddAsync(
            new Node
            {
                Id = nodeId,
                Name = "countblobs-file",
                Kind = NodeKind.File,
                Path = "/countblobs-file",
                State = NodeState.Live,
                IsCanonical = true,
                Mtime = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            CancellationToken.None);

        await blobs.AddAsync(
            new Blob
            {
                Id = Id.New(Id.Blob),
                Sha256 = new string('f', 64),
                Md5 = new string('0', 32),
                Size = 1,
                ETag = "\"etag\"",
                PartitionId = partitionId,
                ProviderRef = "{}",
                HolderNodeId = nodeId,
                CreatedAt = DateTimeOffset.UtcNow,
            },
            CancellationToken.None);

        var count = await partitions.CountBlobsAsync(partitionId, CancellationToken.None);

        count.Should().Be(1);
    }

    [Fact]
    public async Task UpdateAsync_leaves_the_used_and_reserved_counters_at_their_current_values()
    {
        var id = Id.New(Id.Partition);
        await AddAsync(NewPartition(id, $"counters-{id}"));

        // Context A reads the row (detached, like every partition read)...
        using var contextA = fixture.CreateScope();
        var repoA = contextA.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var stale = (await repoA.GetByIdAsync(id, CancellationToken.None))!;

        // ...and context B then reserves 10 bytes and commits 5 used bytes underneath it.
        using (var contextB = fixture.CreateScope())
        {
            var reserved = await contextB.ServiceProvider.GetRequiredService<IReservationRepository>()
                .TryReserveAsync(NewReservation(id, 10), 0, CancellationToken.None);
            reserved.Should().BeTrue();
            await contextB.ServiceProvider.GetRequiredService<IPartitionRepository>()
                .AdjustUsedBytesAsync(id, 5, CancellationToken.None);
        }

        stale.Priority = 7;
        await repoA.UpdateAsync(stale, CancellationToken.None);

        var after = await ReadAsync(id);
        after.ReservedBytes.Should().Be(10, "a stale full-row write must never roll back a live reservation");
        after.UsedBytes.Should().Be(5, "nor a committed used-bytes adjustment");
        after.Priority.Should().Be(7, "every other column is still written");
    }

    [Fact]
    public async Task UpdateAsync_leaves_the_health_and_capacity_columns_the_health_path_owns()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"owned-columns-{id}");
        partition.CapacityBytes = 1000;
        partition.HealthOk = true;
        await AddAsync(partition);

        // Context A reads the row (detached, like every partition read)...
        using var contextA = fixture.CreateScope();
        var repoA = contextA.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var stale = (await repoA.GetByIdAsync(id, CancellationToken.None))!;

        // ...and the health/upload paths then rewrite everything they own underneath it.
        await AdjustUsedAsync(id, 400);
        var checkedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
        using (var contextB = fixture.CreateScope())
        {
            var repoB = contextB.ServiceProvider.GetRequiredService<IPartitionRepository>();
            await repoB.RecordQuotaAsync(id, 5000, 900, CancellationToken.None);
            await repoB.RecordHealthAsync(id, ok: false, "account is full", checkedAt, shrinkCapacityToUsed: true, authFailure: true, CancellationToken.None);
        }

        // The stale copy still carries the pre-failure values for every one of those columns.
        stale.Priority = 7;
        stale.Tags = ["archive"];
        await repoA.UpdateAsync(stale, CancellationToken.None);

        var after = await ReadAsync(id);
        after.Priority.Should().Be(7, "the columns a user's edit owns are still written");
        after.Tags.Should().ContainSingle().Which.Should().Be("archive");
        after.CapacityBytes.Should().Be(5000, "the provider's reading is RecordQuotaAsync's to write");
        after.ProviderUsedBytes.Should().Be(900);
        after.CapacityShrunkBytes.Should().Be(400, "a stale write must never lift a capacity shrink");
        after.HealthOk.Should().BeFalse("nor mark an unhealthy partition healthy again");
        after.HealthError.Should().Be("account is full");
        after.HealthCheckedAt.Should().Be(checkedAt);
        after.AuthFailure.Should().BeTrue();
    }

    [Fact]
    public async Task RecordHealthAsync_shrinks_the_capacity_to_the_current_used_bytes()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"health-shrink-{id}");
        partition.CapacityBytes = 1000;
        await AddAsync(partition);
        var updatedAtBefore = (await ReadAsync(id)).UpdatedAt;

        using var contextA = fixture.CreateScope();
        var repoA = contextA.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var stale = (await repoA.GetByIdAsync(id, CancellationToken.None))!;
        stale.UsedBytes.Should().Be(0);

        await AdjustUsedAsync(id, 250);

        var checkedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
        await repoA.RecordHealthAsync(id, ok: false, "account is full", checkedAt, shrinkCapacityToUsed: true, authFailure: false, CancellationToken.None);

        var after = await ReadAsync(id);
        after.CapacityShrunkBytes.Should().Be(250, "the shrink reads used_bytes in SQL, not from the caller's snapshot");
        after.CapacityBytes.Should().Be(1000, "the shrink has its own column and never overwrites the provider's reading");
        after.EffectiveCapacityBytes().Should().Be(250);
        after.UsedBytes.Should().Be(250);
        after.HealthOk.Should().BeFalse();
        after.HealthError.Should().Be("account is full");
        after.HealthCheckedAt.Should().Be(checkedAt);
        after.AuthFailure.Should().BeFalse();
        after.UpdatedAt.Should().Be(updatedAtBefore, "a health check is not a configuration change and must not re-key the adapter registry's cache");
    }

    [Fact]
    public async Task RecordHealthAsync_without_a_shrink_touches_neither_capacity_nor_the_counters()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"health-ok-{id}");
        partition.CapacityBytes = 1000;
        await AddAsync(partition);
        await AdjustUsedAsync(id, 250);

        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        await repo.RecordHealthAsync(id, ok: true, null, DateTimeOffset.UtcNow, shrinkCapacityToUsed: false, authFailure: false, CancellationToken.None);

        var after = await ReadAsync(id);
        after.CapacityBytes.Should().Be(1000);
        after.CapacityShrunkBytes.Should().BeNull();
        after.UsedBytes.Should().Be(250);
        after.HealthOk.Should().BeTrue();
        after.HealthError.Should().BeNull();
    }

    [Fact]
    public async Task ClearCapacityShrinkAsync_lifts_the_shrink_and_touches_nothing_else()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"clear-shrink-{id}");
        partition.CapacityBytes = 1000;
        partition.Priority = 4;
        await AddAsync(partition);
        await AdjustUsedAsync(id, 250);
        var updatedAtBefore = (await ReadAsync(id)).UpdatedAt;

        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        await repo.RecordHealthAsync(id, ok: false, "full", DateTimeOffset.UtcNow, shrinkCapacityToUsed: true, authFailure: false, CancellationToken.None);
        (await ReadAsync(id)).CapacityShrunkBytes.Should().Be(250);

        await repo.ClearCapacityShrinkAsync(id, CancellationToken.None);

        var after = await ReadAsync(id);
        after.CapacityShrunkBytes.Should().BeNull();
        after.EffectiveCapacityBytes().Should().Be(1000, "with no shrink in force the provider's reading stands again");
        after.CapacityBytes.Should().Be(1000);
        after.UsedBytes.Should().Be(250, "clearing the shrink must not disturb the live counters");
        after.Priority.Should().Be(4);
        after.HealthError.Should().Be("full", "clearing the shrink is not a health outcome of its own");
        after.UpdatedAt.Should().Be(updatedAtBefore, "lifting a shrink must not re-key the adapter registry's cache");
    }

    [Fact]
    public async Task RecordHealthAsync_records_auth_failure_and_leaves_updated_at_alone()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"health-auth-{id}");
        await AddAsync(partition);
        var updatedAtBefore = (await ReadAsync(id)).UpdatedAt;

        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        await repo.RecordHealthAsync(id, ok: false, "bad credentials", DateTimeOffset.UtcNow, shrinkCapacityToUsed: false, authFailure: true, CancellationToken.None);

        var after = await ReadAsync(id);
        after.AuthFailure.Should().BeTrue();
        after.UpdatedAt.Should().Be(updatedAtBefore);
    }

    [Fact]
    public async Task SetStateAsync_writes_only_state_and_previous_state()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"set-state-{id}");
        partition.CapacityBytes = 1000;
        partition.Priority = 9;
        await AddAsync(partition);
        await AdjustUsedAsync(id, 250);
        var updatedAtBefore = (await ReadAsync(id)).UpdatedAt;

        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        await repo.SetStateAsync(id, PartitionState.Unreachable, "active", CancellationToken.None);

        var after = await ReadAsync(id);
        after.State.Should().Be(PartitionState.Unreachable);
        after.PreviousState.Should().Be("active");
        after.CapacityBytes.Should().Be(1000, "SetStateAsync must not disturb any other column");
        after.UsedBytes.Should().Be(250);
        after.Priority.Should().Be(9);
        after.UpdatedAt.Should().Be(updatedAtBefore, "a breaker flip is not a configuration change and must not re-key the adapter registry's cache");
    }

    [Fact]
    public async Task RecordQuotaAsync_writes_only_the_provider_reported_figures()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"quota-{id}");
        partition.CapacityBytes = 1000;
        partition.CapacityOverrideBytes = 4242;
        partition.Priority = 3;
        // Timestamps are stored as unix-ms (DS §3.2), so the round-trip loses sub-millisecond precision.
        var createdUpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(partition.UpdatedAt.ToUnixTimeMilliseconds());
        await AddAsync(partition);
        await AdjustUsedAsync(id, 250);

        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        await repo.RecordQuotaAsync(id, 9000, 800, CancellationToken.None);

        var after = await ReadAsync(id);
        after.CapacityBytes.Should().Be(9000);
        after.ProviderUsedBytes.Should().Be(800);
        after.CapacityOverrideBytes.Should().Be(4242, "the user's override is never touched by a provider reading");
        after.UsedBytes.Should().Be(250, "nor are the live counters");
        after.Priority.Should().Be(3);
        after.UpdatedAt.Should().Be(createdUpdatedAt, "a quota refresh must not re-key the adapter registry");
    }

    [Fact]
    public async Task RecordQuotaAsync_can_clear_an_unknown_capacity()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"quota-unknown-{id}");
        partition.CapacityBytes = 1000;
        await AddAsync(partition);

        using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPartitionRepository>()
            .RecordQuotaAsync(id, null, null, CancellationToken.None);

        var after = await ReadAsync(id);
        after.CapacityBytes.Should().BeNull();
        after.ProviderUsedBytes.Should().BeNull();
    }

    /// <summary>The rotated-refresh-token write-back (ADR-0026, ADR-0030): ONE field of <c>config_json</c> and
    /// nothing else — not the other config fields, not any other column and above all not <c>updated_at</c>,
    /// which would re-key the adapter registry's cache and rebuild the very adapter that just rotated the
    /// token.</summary>
    [Fact]
    public async Task UpdateConfigFieldAsync_with_the_current_updated_at_writes_the_field()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"config-field-{id}");
        partition.ConfigJson = """{"refreshToken":"enc:v1:old","clientId":"cid","path":"/x","capacityBytes":42}""";
        partition.Priority = 7;
        await AddAsync(partition);
        var before = await ReadAsync(id);

        using var scope = fixture.CreateScope();
        var written = await scope.ServiceProvider.GetRequiredService<IPartitionRepository>()
            .UpdateConfigFieldAsync(id, "refreshToken", "enc:v1:new", before.UpdatedAt, CancellationToken.None);

        written.Should().BeTrue();
        var after = await ReadAsync(id);
        var config = System.Text.Json.Nodes.JsonNode.Parse(after.ConfigJson)!.AsObject();
        config["refreshToken"]!.GetValue<string>().Should().Be("enc:v1:new");
        config["clientId"]!.GetValue<string>().Should().Be("cid");
        config["path"]!.GetValue<string>().Should().Be("/x");
        config["capacityBytes"]!.GetValue<long>().Should().Be(42);
        config.Count.Should().Be(4, "no field is added or dropped");
        after.Priority.Should().Be(7);
        after.UpdatedAt.Should().Be(before.UpdatedAt, "a token write-back is not a configuration change and must not re-key the adapter registry");
    }

    /// <summary>The compare half (ADR-0030): a PATCH or reauth committed since the adapter was built moved
    /// <c>updated_at</c>, so the adapter's write-back is refused, and says so, rather than overwrite the
    /// newer config.</summary>
    [Fact]
    public async Task UpdateConfigFieldAsync_with_a_stale_updated_at_changes_nothing_and_answers_false()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"config-field-stale-{id}");
        partition.ConfigJson = """{"refreshToken":"enc:v1:reauth","path":"/x"}""";
        await AddAsync(partition);
        var before = await ReadAsync(id);

        using var scope = fixture.CreateScope();
        var written = await scope.ServiceProvider.GetRequiredService<IPartitionRepository>()
            .UpdateConfigFieldAsync(id, "refreshToken", "enc:v1:older-grant", before.UpdatedAt.AddMilliseconds(-1), CancellationToken.None);

        written.Should().BeFalse();
        var after = await ReadAsync(id);
        after.ConfigJson.Should().Be(before.ConfigJson);
        after.UpdatedAt.Should().Be(before.UpdatedAt);
    }

    /// <summary><c>updated_at</c> is stored as unix milliseconds, while the adapter registry may have been
    /// handed an in-memory partition whose <see cref="Partition.UpdatedAt"/> still carries sub-millisecond
    /// ticks (a PATCH's own copy). The compare is made in the stored form.</summary>
    [Fact]
    public async Task UpdateConfigFieldAsync_matches_updated_at_at_millisecond_precision()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"config-field-ms-{id}");
        partition.UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_790_000_000_123).AddTicks(4_567);
        partition.ConfigJson = """{"refreshToken":"enc:v1:old"}""";
        await AddAsync(partition);

        using var scope = fixture.CreateScope();
        var written = await scope.ServiceProvider.GetRequiredService<IPartitionRepository>()
            .UpdateConfigFieldAsync(id, "refreshToken", "enc:v1:new", partition.UpdatedAt, CancellationToken.None);

        written.Should().BeTrue();
        var config = System.Text.Json.Nodes.JsonNode.Parse((await ReadAsync(id)).ConfigJson)!.AsObject();
        config["refreshToken"]!.GetValue<string>().Should().Be("enc:v1:new");
    }

    [Fact]
    public async Task UpdateConfigFieldAsync_adds_a_field_the_config_does_not_have_yet()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"config-field-add-{id}");
        partition.ConfigJson = """{"path":"/x"}""";
        await AddAsync(partition);
        var before = await ReadAsync(id);

        using var scope = fixture.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IPartitionRepository>()
            .UpdateConfigFieldAsync(id, "refreshToken", "enc:v1:new", before.UpdatedAt, CancellationToken.None))
            .Should().BeTrue();

        var config = System.Text.Json.Nodes.JsonNode.Parse((await ReadAsync(id)).ConfigJson)!.AsObject();
        config["refreshToken"]!.GetValue<string>().Should().Be("enc:v1:new");
        config["path"]!.GetValue<string>().Should().Be("/x");
    }

    /// <summary>A partition removed while its adapter was still refreshing: nothing to write, and the caller
    /// has to be told so it can log the lost write-back rather than believe it landed. Distinct from
    /// <c>false</c>, which means the row is there and has moved on.</summary>
    [Fact]
    public async Task UpdateConfigFieldAsync_on_a_missing_partition_throws_NotFoundException()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var act = () => repo.UpdateConfigFieldAsync(Id.New(Id.Partition), "refreshToken", "enc:v1:x", DateTimeOffset.UtcNow, CancellationToken.None);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    /// <summary>The field name becomes a JSON path inside the UPDATE, so anything but a plain identifier is
    /// refused before it gets there.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("a.b")]
    [InlineData("a\"b")]
    [InlineData("$")]
    [InlineData("x[0]")]
    public async Task UpdateConfigFieldAsync_refuses_a_field_name_that_is_not_a_plain_identifier(string field)
    {
        var id = Id.New(Id.Partition);
        await AddAsync(NewPartition(id, $"config-field-bad-{id}"));
        var before = await ReadAsync(id);

        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var act = () => repo.UpdateConfigFieldAsync(id, field, "enc:v1:x", before.UpdatedAt, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
        (await ReadAsync(id)).ConfigJson.Should().Be("{}");
    }

    /// <summary>Reauth's write (ADR-0030): the whole <c>config_json</c> and a new <c>updated_at</c>, and no
    /// other column. The health, quota and usage figures the reauth's own copy may be behind on are left as
    /// the store has them.</summary>
    [Fact]
    public async Task ReplaceConfigAsync_writes_config_json_and_updated_at_only()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"replace-config-{id}");
        partition.ConfigJson = """{"refreshToken":"enc:v1:old","path":"/x"}""";
        partition.Priority = 4;
        await AddAsync(partition);
        await AdjustUsedAsync(id, 300);
        using (var scope = fixture.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
            await repo.RecordQuotaAsync(id, 9000, 800, CancellationToken.None);
            await repo.RecordHealthAsync(id, ok: false, "token refused", DateTimeOffset.UtcNow, shrinkCapacityToUsed: false, authFailure: true, CancellationToken.None);
        }

        var before = await ReadAsync(id);
        var reauthAt = before.UpdatedAt.AddSeconds(5);

        using (var scope = fixture.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPartitionRepository>()
                .ReplaceConfigAsync(id, """{"refreshToken":"enc:v1:reauth","path":"/x"}""", reauthAt, CancellationToken.None);
        }

        var after = await ReadAsync(id);
        after.ConfigJson.Should().Be("""{"refreshToken":"enc:v1:reauth","path":"/x"}""");
        after.UpdatedAt.Should().Be(reauthAt);
        after.UsedBytes.Should().Be(300);
        after.CapacityBytes.Should().Be(9000);
        after.ProviderUsedBytes.Should().Be(800);
        after.HealthOk.Should().BeFalse();
        after.HealthError.Should().Be("token refused");
        after.AuthFailure.Should().BeTrue();
        after.HealthCheckedAt.Should().Be(before.HealthCheckedAt);
        after.Priority.Should().Be(4);
    }

    [Fact]
    public async Task ReplaceConfigAsync_on_a_missing_partition_throws_NotFoundException()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var act = () => repo.ReplaceConfigAsync(Id.New(Id.Partition), "{}", DateTimeOffset.UtcNow, CancellationToken.None);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    /// <summary>The PATCH half of ADR-0030: a PATCH reads the row detached, and a write-back can land before
    /// it saves. The save writes the columns a user's edit owns and never <c>config_json</c>, so the token the
    /// write-back stored survives the stale copy.</summary>
    [Fact]
    public async Task UpdateAsync_from_a_stale_read_never_rolls_back_a_written_back_secret()
    {
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"stale-patch-{id}");
        partition.ConfigJson = """{"refreshToken":"enc:v1:old","path":"/x"}""";
        partition.Priority = 1;
        await AddAsync(partition);
        var stale = await ReadAsync(id);

        using (var scope = fixture.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IPartitionRepository>()
                .UpdateConfigFieldAsync(id, "refreshToken", "enc:v1:new", stale.UpdatedAt, CancellationToken.None))
                .Should().BeTrue();
        }

        stale.Priority = 9;
        stale.UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(1);
        using (var scope = fixture.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPartitionRepository>().UpdateAsync(stale, CancellationToken.None);
        }

        var after = await ReadAsync(id);
        var config = System.Text.Json.Nodes.JsonNode.Parse(after.ConfigJson)!.AsObject();
        config["refreshToken"]!.GetValue<string>().Should().Be("enc:v1:new", "a PATCH never writes config_json");
        after.Priority.Should().Be(9);
    }

    private static Reservation NewReservation(string partitionId, long bytes) => new()
    {
        Id = Id.New(Id.Reservation),
        PartitionId = partitionId,
        Bytes = bytes,
        OwnerKind = "request",
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private async Task AddAsync(Partition partition)
    {
        using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPartitionRepository>().AddAsync(partition, CancellationToken.None);
    }

    private async Task AdjustUsedAsync(string id, long delta)
    {
        using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPartitionRepository>().AdjustUsedBytesAsync(id, delta, CancellationToken.None);
    }

    private async Task<Partition> ReadAsync(string id)
    {
        using var scope = fixture.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IPartitionRepository>().GetByIdAsync(id, CancellationToken.None))!;
    }
}
