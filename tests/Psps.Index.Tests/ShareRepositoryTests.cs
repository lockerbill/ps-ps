using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

public sealed class ShareRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    /// <summary>Unix-ms is the storage precision (DS §3.2), so every timestamp a test round-trips is
    /// truncated to it first — otherwise the sub-millisecond part of <c>UtcNow</c> is what fails the
    /// comparison, not the repository.</summary>
    private static DateTimeOffset Now() =>
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static Share NewShare(
        string nodeId,
        string tokenHash,
        DateTimeOffset expiresAt,
        int? maxDownloads = null,
        string? passwordHash = null) =>
        new()
        {
            Id = Id.New(Id.Share),
            TokenHash = tokenHash,
            NodeId = nodeId,
            ExpiresAt = expiresAt,
            MaxDownloads = maxDownloads,
            Downloads = 0,
            PasswordHash = passwordHash,
            CreatedAt = Now(),
        };

    private static string HashOf(string seed) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed)));

    private static async Task<Node> SeedFileNodeAsync(IServiceProvider services, string name)
    {
        var nodes = services.GetRequiredService<INodeRepository>();
        var node = new Node
        {
            Id = Id.New(Id.Node),
            ParentId = null,
            Name = name,
            Kind = NodeKind.File,
            Path = $"/{name}",
            State = NodeState.Live,
            Size = 7,
            ContentType = "text/plain",
            Mtime = Now(),
            CreatedAt = Now(),
            UpdatedAt = Now(),
        };

        await nodes.AddAsync(node, CancellationToken.None);
        return node;
    }

    [Fact]
    public async Task AddAsync_then_GetByIdAsync_round_trips_every_column()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IShareRepository>();
        var node = await SeedFileNodeAsync(scope.ServiceProvider, "share-roundtrip");

        var created = Now();
        var share = new Share
        {
            Id = Id.New(Id.Share),
            TokenHash = HashOf("roundtrip"),
            NodeId = node.Id,
            ExpiresAt = created.AddDays(7),
            MaxDownloads = 5,
            Downloads = 2,
            PasswordHash = "$argon2id$v=19$m=65536,t=3,p=1$c2FsdHNhbHRzYWx0c2E$aGFzaA",
            CreatedAt = created,
            RevokedAt = created.AddMinutes(1),
            LastAccessAt = created.AddMinutes(2),
        };
        await repo.AddAsync(share, CancellationToken.None);

        var stored = await repo.GetByIdAsync(share.Id, CancellationToken.None);

        stored.Should().NotBeNull();
        stored!.Id.Should().Be(share.Id);
        stored.TokenHash.Should().Be(share.TokenHash);
        stored.NodeId.Should().Be(node.Id);
        stored.ExpiresAt.Should().Be(share.ExpiresAt);
        stored.MaxDownloads.Should().Be(5);
        stored.Downloads.Should().Be(2);
        stored.PasswordHash.Should().Be(share.PasswordHash);
        stored.CreatedAt.Should().Be(created);
        stored.RevokedAt.Should().Be(share.RevokedAt);
        stored.LastAccessAt.Should().Be(share.LastAccessAt);
    }

    [Fact]
    public async Task GetByTokenHashAsync_finds_the_share_and_answers_null_for_an_unknown_hash()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IShareRepository>();
        var node = await SeedFileNodeAsync(scope.ServiceProvider, "share-by-hash");

        var share = NewShare(node.Id, HashOf("by-hash"), Now().AddDays(1));
        await repo.AddAsync(share, CancellationToken.None);

        var found = await repo.GetByTokenHashAsync(share.TokenHash, CancellationToken.None);
        var missing = await repo.GetByTokenHashAsync(HashOf("nothing-stored-under-this"), CancellationToken.None);

        found.Should().NotBeNull();
        found!.Id.Should().Be(share.Id);
        missing.Should().BeNull();
    }

    [Fact]
    public async Task AddAsync_with_a_duplicate_token_hash_throws_AlreadyExistsException()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IShareRepository>();
        var node = await SeedFileNodeAsync(scope.ServiceProvider, "share-duplicate-hash");

        var tokenHash = HashOf("duplicate");
        await repo.AddAsync(NewShare(node.Id, tokenHash, Now().AddDays(1)), CancellationToken.None);

        var act = async () => await repo.AddAsync(NewShare(node.Id, tokenHash, Now().AddDays(1)), CancellationToken.None);

        await act.Should().ThrowAsync<AlreadyExistsException>();
    }

    [Fact]
    public async Task UpdateAsync_persists_a_revocation()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IShareRepository>();
        var node = await SeedFileNodeAsync(scope.ServiceProvider, "share-revoke");

        var share = NewShare(node.Id, HashOf("revoke"), Now().AddDays(1));
        await repo.AddAsync(share, CancellationToken.None);

        var revokedAt = Now();
        share.RevokedAt = revokedAt;
        await repo.UpdateAsync(share, CancellationToken.None);

        var stored = await repo.GetByIdAsync(share.Id, CancellationToken.None);
        stored!.RevokedAt.Should().Be(revokedAt);
    }

    /// <summary>Revocation is a targeted write, not a whole-row one: a caller's copy of the share is read
    /// <c>AsNoTracking</c> before the revoke decision is made, and a concurrent download can commit in
    /// between. A whole-row <c>Update</c> from that now-stale copy would write back <c>Downloads</c> as it
    /// was at the read, silently erasing the download the race let through.</summary>
    [Fact]
    public async Task UpdateAsync_does_not_clobber_a_downloads_counter_that_moved_concurrently()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IShareRepository>();
        var node = await SeedFileNodeAsync(scope.ServiceProvider, "share-revoke-race");

        var share = NewShare(node.Id, HashOf("revoke-race"), Now().AddDays(1));
        await repo.AddAsync(share, CancellationToken.None);

        // The caller's snapshot, read before the concurrent download below ever happened.
        var staleRead = await repo.GetByIdAsync(share.Id, CancellationToken.None);

        (await repo.TryConsumeDownloadAsync(share.Id, Now(), CancellationToken.None)).Should().BeTrue();

        staleRead!.RevokedAt = Now();
        await repo.UpdateAsync(staleRead, CancellationToken.None);

        var stored = await repo.GetByIdAsync(share.Id, CancellationToken.None);
        stored!.RevokedAt.Should().Be(staleRead.RevokedAt, "the revoke itself must still land");
        stored.Downloads.Should().Be(1, "a whole-row write from the stale snapshot would have reverted this to 0");
    }

    [Fact]
    public async Task ListAsync_returns_newest_first_and_pages_with_a_cursor()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IShareRepository>();

        // The listing has no filter to isolate a test's own rows by (unlike jobs, which page within a
        // kind), and the class shares one database, so this is the one test that starts from an empty
        // table. Tests in a class run one at a time, so nothing else is reading the rows it clears.
        var db = scope.ServiceProvider.GetRequiredService<PspsDbContext>();
        await db.Shares.ExecuteDeleteAsync(CancellationToken.None);

        var node = await SeedFileNodeAsync(scope.ServiceProvider, "share-paging");
        var oldest = NewShare(node.Id, HashOf("page-1"), Now().AddDays(1));
        var middle = NewShare(node.Id, HashOf("page-2"), Now().AddDays(1));
        var newest = NewShare(node.Id, HashOf("page-3"), Now().AddDays(1));
        await repo.AddAsync(oldest, CancellationToken.None);
        await repo.AddAsync(middle, CancellationToken.None);
        await repo.AddAsync(newest, CancellationToken.None);

        var first = await repo.ListAsync(cursor: null, limit: 2, CancellationToken.None);
        first.Items.Select(s => s.Id).Should().Equal(newest.Id, middle.Id);
        first.NextCursor.Should().NotBeNull();

        var second = await repo.ListAsync(first.NextCursor, limit: 2, CancellationToken.None);
        second.Items.Select(s => s.Id).Should().Equal(oldest.Id);
        second.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task TryConsumeDownloadAsync_counts_up_to_max_downloads_and_then_refuses()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IShareRepository>();
        var node = await SeedFileNodeAsync(scope.ServiceProvider, "share-consume-max");

        var share = NewShare(node.Id, HashOf("consume-max"), Now().AddDays(1), maxDownloads: 2);
        await repo.AddAsync(share, CancellationToken.None);

        var firstAt = Now();
        (await repo.TryConsumeDownloadAsync(share.Id, firstAt, CancellationToken.None)).Should().BeTrue();

        var afterFirst = await repo.GetByIdAsync(share.Id, CancellationToken.None);
        afterFirst!.Downloads.Should().Be(1);
        afterFirst.LastAccessAt.Should().Be(firstAt);

        var secondAt = firstAt.AddSeconds(1);
        (await repo.TryConsumeDownloadAsync(share.Id, secondAt, CancellationToken.None)).Should().BeTrue();

        var refusedAt = secondAt.AddSeconds(1);
        (await repo.TryConsumeDownloadAsync(share.Id, refusedAt, CancellationToken.None)).Should().BeFalse();

        var exhausted = await repo.GetByIdAsync(share.Id, CancellationToken.None);
        exhausted!.Downloads.Should().Be(2);
        exhausted.LastAccessAt.Should().Be(secondAt);
    }

    [Fact]
    public async Task TryConsumeDownloadAsync_never_refuses_a_share_without_a_download_limit()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IShareRepository>();
        var node = await SeedFileNodeAsync(scope.ServiceProvider, "share-consume-unlimited");

        var share = NewShare(node.Id, HashOf("consume-unlimited"), Now().AddDays(1), maxDownloads: null);
        await repo.AddAsync(share, CancellationToken.None);

        for (var i = 0; i < 10; i++)
        {
            (await repo.TryConsumeDownloadAsync(share.Id, Now(), CancellationToken.None)).Should().BeTrue();
        }

        var stored = await repo.GetByIdAsync(share.Id, CancellationToken.None);
        stored!.Downloads.Should().Be(10);
    }

    [Fact]
    public async Task TryConsumeDownloadAsync_refuses_a_revoked_share()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IShareRepository>();
        var node = await SeedFileNodeAsync(scope.ServiceProvider, "share-consume-revoked");

        var share = NewShare(node.Id, HashOf("consume-revoked"), Now().AddDays(1));
        share.RevokedAt = Now();
        await repo.AddAsync(share, CancellationToken.None);

        (await repo.TryConsumeDownloadAsync(share.Id, Now(), CancellationToken.None)).Should().BeFalse();

        var stored = await repo.GetByIdAsync(share.Id, CancellationToken.None);
        stored!.Downloads.Should().Be(0);
    }

    [Fact]
    public async Task TryConsumeDownloadAsync_refuses_a_share_whose_expiry_has_arrived()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IShareRepository>();
        var node = await SeedFileNodeAsync(scope.ServiceProvider, "share-consume-expired");

        var expiresAt = Now();
        var share = NewShare(node.Id, HashOf("consume-expired"), expiresAt);
        await repo.AddAsync(share, CancellationToken.None);

        // expires_at is exclusive: the instant it names is already too late.
        (await repo.TryConsumeDownloadAsync(share.Id, expiresAt, CancellationToken.None)).Should().BeFalse();
        (await repo.TryConsumeDownloadAsync(share.Id, expiresAt.AddSeconds(1), CancellationToken.None)).Should().BeFalse();

        var stored = await repo.GetByIdAsync(share.Id, CancellationToken.None);
        stored!.Downloads.Should().Be(0);
    }

    [Fact]
    public async Task Deleting_the_node_takes_its_shares_with_it()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IShareRepository>();
        var nodes = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var node = await SeedFileNodeAsync(scope.ServiceProvider, "share-cascade");

        var share = NewShare(node.Id, HashOf("cascade"), Now().AddDays(1));
        await repo.AddAsync(share, CancellationToken.None);

        await nodes.DeleteAsync(node.Id, CancellationToken.None);

        (await repo.GetByIdAsync(share.Id, CancellationToken.None)).Should().BeNull();
    }
}
