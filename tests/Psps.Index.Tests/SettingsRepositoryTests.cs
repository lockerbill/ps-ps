using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Tests;

public sealed class SettingsRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    [Fact]
    public async Task SetAsync_then_GetAsync_roundtrips()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();

        await repo.SetAsync("upload.partSize", "33554432", CancellationToken.None);
        var value = await repo.GetAsync("upload.partSize", CancellationToken.None);

        value.Should().Be("33554432");
    }

    [Fact]
    public async Task GetAsync_returns_null_for_a_missing_key()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();

        var value = await repo.GetAsync("settings.does.not.exist", CancellationToken.None);

        value.Should().BeNull();
    }

    [Fact]
    public async Task SetAsync_updates_an_existing_key_in_place()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();

        await repo.SetAsync("trash.retention", "\"30.00:00:00\"", CancellationToken.None);
        await repo.SetAsync("trash.retention", "\"14.00:00:00\"", CancellationToken.None);
        var value = await repo.GetAsync("trash.retention", CancellationToken.None);

        value.Should().Be("\"14.00:00:00\"");
    }

    [Fact]
    public async Task GetAllAsync_returns_every_stored_setting()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();

        await repo.SetAsync("dedup.mode", "\"reference\"", CancellationToken.None);

        var all = await repo.GetAllAsync(CancellationToken.None);

        all.Should().ContainKey("dedup.mode");
        all["dedup.mode"].Should().Be("\"reference\"");
    }

    [Fact]
    public async Task DeleteAsync_removes_an_override_and_is_idempotent()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();

        await repo.SetAsync("health.interval", "\"00:05:00\"", CancellationToken.None);
        await repo.DeleteAsync("health.interval", CancellationToken.None);

        (await repo.GetAsync("health.interval", CancellationToken.None)).Should().BeNull();

        // A second delete (PATCH /v1/config sending null twice) must not throw.
        await repo.DeleteAsync("health.interval", CancellationToken.None);
    }

    [Fact]
    public async Task SchemaMeta_SetAsync_then_GetAsync_roundtrips()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ISchemaMetaRepository>();

        await repo.SetAsync("instance_id", "instance-abc", CancellationToken.None);
        var value = await repo.GetAsync("instance_id", CancellationToken.None);

        value.Should().Be("instance-abc");
    }

    [Fact]
    public async Task SchemaMeta_GetAsync_returns_null_for_a_missing_key()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ISchemaMetaRepository>();

        var value = await repo.GetAsync("schema_meta.does.not.exist", CancellationToken.None);

        value.Should().BeNull();
    }

    [Fact]
    public async Task MigrateAsync_stamped_the_index_format_version_during_fixture_setup()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ISchemaMetaRepository>();

        var version = await repo.GetAsync(SchemaMetaKeys.IndexFormatVersion, CancellationToken.None);

        version.Should().Be("1");
    }
}
