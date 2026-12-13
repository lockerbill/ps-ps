using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

public sealed class ApiKeyRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static ApiKey NewKey(string id, string prefix, ApiScope scope = ApiScope.Rw) =>
        new()
        {
            Id = id,
            Name = $"key-{id}",
            Prefix = prefix,
            Hash = new string('a', 64),
            Scope = scope,
            CreatedAt = DateTimeOffset.UtcNow,
        };

    [Fact]
    public async Task AddAsync_then_GetByPrefixAsync_and_GetByIdAsync_return_the_key()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IApiKeyRepository>();

        var id = Id.New(Id.ApiKey);
        var prefix = id[^8..];
        await repo.AddAsync(NewKey(id, prefix, ApiScope.Admin), CancellationToken.None);

        var byPrefix = await repo.GetByPrefixAsync(prefix, CancellationToken.None);
        var byId = await repo.GetByIdAsync(id, CancellationToken.None);

        byPrefix.Should().NotBeNull();
        byPrefix!.Scope.Should().Be(ApiScope.Admin);
        byId!.Prefix.Should().Be(prefix);
    }

    [Fact]
    public async Task GetAllAsync_includes_added_keys()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IApiKeyRepository>();

        var id = Id.New(Id.ApiKey);
        await repo.AddAsync(NewKey(id, id[^8..]), CancellationToken.None);

        var all = await repo.GetAllAsync(CancellationToken.None);

        all.Select(k => k.Id).Should().Contain(id);
    }

    [Fact]
    public async Task UpdateAsync_persists_revocation()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IApiKeyRepository>();

        var id = Id.New(Id.ApiKey);
        var key = NewKey(id, id[^8..]);
        await repo.AddAsync(key, CancellationToken.None);

        key.RevokedAt = DateTimeOffset.UtcNow;
        await repo.UpdateAsync(key, CancellationToken.None);

        var updated = await repo.GetByIdAsync(id, CancellationToken.None);
        updated!.RevokedAt.Should().NotBeNull();
    }
}
