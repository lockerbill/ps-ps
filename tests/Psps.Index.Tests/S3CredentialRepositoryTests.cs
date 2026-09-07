using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

public sealed class S3CredentialRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static S3Credential NewCredential(string id, string accessKeyId, ApiScope scope = ApiScope.Rw, DateTimeOffset? createdAt = null) =>
        new()
        {
            Id = id,
            Name = $"cred-{id}",
            AccessKeyId = accessKeyId,
            SecretEncrypted = "enc:v1:" + new string('a', 32),
            Scope = scope,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
        };

    private static string NewAccessKeyId() => "PSPS" + Ulid.NewString()[^16..].ToUpperInvariant();

    [Fact]
    public async Task AddAsync_then_GetByAccessKeyIdAsync_and_GetByIdAsync_return_the_credential()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IS3CredentialRepository>();

        var id = Id.New(Id.S3Credential);
        var accessKeyId = NewAccessKeyId();
        await repo.AddAsync(NewCredential(id, accessKeyId, ApiScope.Ro), CancellationToken.None);

        var byAccessKeyId = await repo.GetByAccessKeyIdAsync(accessKeyId, CancellationToken.None);
        var byId = await repo.GetByIdAsync(id, CancellationToken.None);

        byAccessKeyId.Should().NotBeNull();
        byAccessKeyId!.Scope.Should().Be(ApiScope.Ro);
        byAccessKeyId.SecretEncrypted.Should().StartWith("enc:v1:");
        byId!.AccessKeyId.Should().Be(accessKeyId);
    }

    [Fact]
    public async Task AddAsync_maps_a_duplicate_access_key_id_to_AlreadyExists()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IS3CredentialRepository>();

        var accessKeyId = NewAccessKeyId();
        await repo.AddAsync(NewCredential(Id.New(Id.S3Credential), accessKeyId), CancellationToken.None);

        var act = () => repo.AddAsync(NewCredential(Id.New(Id.S3Credential), accessKeyId), CancellationToken.None);

        await act.Should().ThrowAsync<AlreadyExistsException>();
    }

    [Fact]
    public async Task GetAllAsync_returns_added_credentials_ordered_by_CreatedAt()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IS3CredentialRepository>();

        var older = Id.New(Id.S3Credential);
        var newer = Id.New(Id.S3Credential);
        var now = DateTimeOffset.UtcNow;
        await repo.AddAsync(NewCredential(newer, NewAccessKeyId(), createdAt: now.AddMinutes(5)), CancellationToken.None);
        await repo.AddAsync(NewCredential(older, NewAccessKeyId(), createdAt: now), CancellationToken.None);

        var all = (await repo.GetAllAsync(CancellationToken.None)).Select(c => c.Id).ToList();

        all.Should().Contain([older, newer]);
        all.IndexOf(older).Should().BeLessThan(all.IndexOf(newer));
    }

    [Fact]
    public async Task UpdateAsync_persists_revocation_and_last_used()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IS3CredentialRepository>();

        var id = Id.New(Id.S3Credential);
        var credential = NewCredential(id, NewAccessKeyId());
        await repo.AddAsync(credential, CancellationToken.None);

        credential.LastUsedAt = DateTimeOffset.UtcNow;
        credential.RevokedAt = DateTimeOffset.UtcNow;
        await repo.UpdateAsync(credential, CancellationToken.None);

        var updated = await repo.GetByIdAsync(id, CancellationToken.None);
        updated!.RevokedAt.Should().NotBeNull();
        updated.LastUsedAt.Should().NotBeNull();
    }
}
