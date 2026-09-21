using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Security;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>FS §10 / DS §8.5: a share is a token over a NODE, not a path. Every way a share can be gone —
/// revoked, expired, exhausted, dangling, never existed — answers with the same
/// <see cref="NotFoundException"/> and the same message, so a holder of a token learns nothing about a share
/// it may not have.</summary>
public sealed class ShareServiceTests
{
    private const string FilePath = "/vol/a.txt";

    private static readonly byte[] FileContent = "hello world"u8.ToArray();

    [Fact]
    public async Task CreateAsync_stores_the_hash_of_the_token_and_returns_the_token_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var nodeId = harness.Index.Nodes.Values.Single(n => n.Path == FilePath).Id;
        var expiresAt = harness.Clock.UtcNow.AddDays(7);

        var created = await harness.Shares.CreateAsync(
            new CreateShareRequest(VirtualPath.Parse(FilePath), expiresAt, null, null), ct);

        ShareToken.LooksValid(created.Token).Should().BeTrue();
        var row = harness.Index.Shares[created.Share.Id];
        row.Id.Should().StartWith("sh_");
        row.TokenHash.Should().Be(ShareToken.HashOf(created.Token));
        row.TokenHash.Should().NotBe(created.Token);
        row.NodeId.Should().Be(nodeId);
        row.ExpiresAt.Should().Be(expiresAt);
        row.MaxDownloads.Should().BeNull();
        row.Downloads.Should().Be(0);
        row.PasswordHash.Should().BeNull();
        row.CreatedAt.Should().Be(harness.Clock.UtcNow);
        row.RevokedAt.Should().BeNull();
        row.LastAccessAt.Should().BeNull();
    }

    [Fact]
    public async Task CreateAsync_stores_a_password_only_as_its_hash()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();

        var created = await harness.Shares.CreateAsync(
            new CreateShareRequest(VirtualPath.Parse(FilePath), harness.Clock.UtcNow.AddDays(7), null, "hunter2"), ct);

        var row = harness.Index.Shares[created.Share.Id];
        row.PasswordHash.Should().Be(harness.PasswordHasher.Hash("hunter2"));
        row.PasswordHash.Should().StartWith("fake$");
        row.PasswordHash.Should().NotBe("hunter2");
    }

    [Fact]
    public async Task CreateAsync_rejects_a_folder()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();

        var act = () => harness.Shares.CreateAsync(
            new CreateShareRequest(VirtualPath.Parse("/vol"), harness.Clock.UtcNow.AddDays(7), null, null), ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Be("only files can be shared");
    }

    [Fact]
    public async Task CreateAsync_rejects_a_path_that_does_not_exist()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();

        var act = () => harness.Shares.CreateAsync(
            new CreateShareRequest(VirtualPath.Parse("/vol/missing.txt"), harness.Clock.UtcNow.AddDays(7), null, null), ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task CreateAsync_rejects_an_expiry_that_is_not_in_the_future()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();

        var act = () => harness.Shares.CreateAsync(
            new CreateShareRequest(VirtualPath.Parse(FilePath), harness.Clock.UtcNow, null, null), ct);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task CreateAsync_rejects_a_download_cap_below_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();

        var act = () => harness.Shares.CreateAsync(
            new CreateShareRequest(VirtualPath.Parse(FilePath), harness.Clock.UtcNow.AddDays(7), 0, null), ct);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task CreateAsync_rejects_an_empty_password()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();

        var act = () => harness.Shares.CreateAsync(
            new CreateShareRequest(VirtualPath.Parse(FilePath), harness.Clock.UtcNow.AddDays(7), null, ""), ct);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task ResolveAsync_returns_the_node_with_its_blob_and_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        var access = await harness.Shares.ResolveAsync(created.Token, null, ct);

        access.Share.Id.Should().Be(created.Share.Id);
        access.Info.Node.Id.Should().Be(created.Share.NodeId);
        access.Info.Node.Path.Should().Be(FilePath);
        access.Info.Blob.Should().NotBeNull();
        access.Info.Partition.Should().NotBeNull();
        access.Info.Blob!.Size.Should().Be(FileContent.Length);
    }

    [Fact]
    public async Task ResolveAsync_rejects_a_malformed_token_without_asking_the_repository()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var spy = new CountingShareRepository(harness.Index);
        var service = NewServiceOver(harness, spy);

        var act = () => service.ResolveAsync("not-a-share-token", null, ct);

        (await act.Should().ThrowAsync<NotFoundException>()).Which.Message.Should().Be("share not found");
        spy.TokenLookups.Should().Be(0);
    }

    [Fact]
    public async Task ResolveAsync_rejects_a_well_formed_token_that_matches_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var (token, _) = ShareToken.Create();

        var act = () => harness.Shares.ResolveAsync(token, null, ct);

        (await act.Should().ThrowAsync<NotFoundException>()).Which.Message.Should().Be("share not found");
    }

    [Fact]
    public async Task ResolveAsync_hides_a_revoked_share()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        await harness.Shares.RevokeAsync(created.Share.Id, ct);

        var act = () => harness.Shares.ResolveAsync(created.Token, null, ct);
        (await act.Should().ThrowAsync<NotFoundException>()).Which.Message.Should().Be("share not found");
    }

    [Fact]
    public async Task ResolveAsync_hides_an_expired_share()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        harness.Clock.Advance(TimeSpan.FromDays(7));

        var act = () => harness.Shares.ResolveAsync(created.Token, null, ct);
        (await act.Should().ThrowAsync<NotFoundException>()).Which.Message.Should().Be("share not found");
    }

    [Fact]
    public async Task ResolveAsync_hides_an_exhausted_share()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness, maxDownloads: 1);

        (await harness.Shares.TryConsumeAsync(created.Share, ct)).Should().BeTrue();

        var act = () => harness.Shares.ResolveAsync(created.Token, null, ct);
        (await act.Should().ThrowAsync<NotFoundException>()).Which.Message.Should().Be("share not found");
    }

    [Fact]
    public async Task ResolveAsync_hides_a_share_whose_file_is_in_the_trash_and_works_again_once_restored()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        await harness.Namespace.DeleteAsync(VirtualPath.Parse(FilePath), recursive: false, permanent: false, ct);

        var act = () => harness.Shares.ResolveAsync(created.Token, null, ct);
        (await act.Should().ThrowAsync<NotFoundException>()).Which.Message.Should().Be("share not found");

        await harness.Trash.RestoreAsync(new RestoreRequest(created.Share.NodeId), ct);

        var access = await harness.Shares.ResolveAsync(created.Token, null, ct);
        access.Info.Node.Id.Should().Be(created.Share.NodeId);
        access.Info.Node.Path.Should().Be(FilePath);
    }

    [Fact]
    public async Task ResolveAsync_follows_the_node_when_the_file_moves()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        await harness.Namespace.MoveAsync(VirtualPath.Parse(FilePath), VirtualPath.Parse("/vol/b.txt"), overwrite: false, ct);

        var access = await harness.Shares.ResolveAsync(created.Token, null, ct);

        access.Info.Node.Id.Should().Be(created.Share.NodeId);
        access.Info.Node.Path.Should().Be("/vol/b.txt");
    }

    [Fact]
    public async Task ResolveAsync_hides_a_share_whose_node_is_missing()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        harness.Index.Nodes[created.Share.NodeId].State = NodeState.Missing;

        var act = () => harness.Shares.ResolveAsync(created.Token, null, ct);
        (await act.Should().ThrowAsync<NotFoundException>()).Which.Message.Should().Be("share not found");
    }

    [Fact]
    public async Task ResolveAsync_hides_a_share_whose_file_holds_no_blob()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        // An index inconsistency, forced directly because nothing the services do can produce it. The point
        // is what an anonymous caller is told: the same "gone" as every other dead end, not a description of
        // the inconsistency and not the user's path.
        harness.Index.Nodes[created.Share.NodeId].BlobId = null;

        var act = () => harness.Shares.ResolveAsync(created.Token, null, ct);
        (await act.Should().ThrowAsync<NotFoundException>()).Which.Message.Should().Be("share not found");
    }

    [Fact]
    public async Task ResolveAsync_demands_the_password_when_one_is_set()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness, password: "hunter2");

        var act = () => harness.Shares.ResolveAsync(created.Token, null, ct);

        await act.Should().ThrowAsync<UnauthorizedException>();
        harness.Lockout.IsLocked(created.Share.Id, out _).Should().BeFalse();
    }

    [Fact]
    public async Task ResolveAsync_counts_a_wrong_password_as_a_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness, password: "hunter2");

        var act = () => harness.Shares.ResolveAsync(created.Token, "wrong", ct);
        await act.Should().ThrowAsync<UnauthorizedException>();

        // One failure short of the lock: the tenth attempt in a row is what trips it, so nine more must.
        for (var i = 0; i < 8; i++)
        {
            await act.Should().ThrowAsync<UnauthorizedException>();
        }

        harness.Lockout.IsLocked(created.Share.Id, out _).Should().BeFalse();
        await act.Should().ThrowAsync<UnauthorizedException>();
        harness.Lockout.IsLocked(created.Share.Id, out _).Should().BeTrue();
    }

    [Fact]
    public async Task ResolveAsync_accepts_the_right_password_and_clears_the_failures()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness, password: "hunter2");
        var wrong = () => harness.Shares.ResolveAsync(created.Token, "wrong", ct);

        for (var i = 0; i < 5; i++)
        {
            await wrong.Should().ThrowAsync<UnauthorizedException>();
        }

        var access = await harness.Shares.ResolveAsync(created.Token, "hunter2", ct);
        access.Info.Node.Path.Should().Be(FilePath);

        // The counter was reset, so five more wrong answers still do not reach ten.
        for (var i = 0; i < 5; i++)
        {
            await wrong.Should().ThrowAsync<UnauthorizedException>();
        }

        harness.Lockout.IsLocked(created.Share.Id, out _).Should().BeFalse();
    }

    [Fact]
    public async Task ResolveAsync_rate_limits_after_ten_wrong_passwords_even_with_the_right_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness, password: "hunter2");
        var wrong = () => harness.Shares.ResolveAsync(created.Token, "wrong", ct);

        for (var i = 0; i < 10; i++)
        {
            await wrong.Should().ThrowAsync<UnauthorizedException>();
        }

        var act = () => harness.Shares.ResolveAsync(created.Token, "hunter2", ct);

        var thrown = await act.Should().ThrowAsync<RateLimitedException>();
        thrown.Which.RetryAfter.Should().Be(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task ResolveAsync_answers_the_lockout_before_it_looks_at_the_state()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness, password: "hunter2");
        var wrong = () => harness.Shares.ResolveAsync(created.Token, "wrong", ct);

        for (var i = 0; i < 10; i++)
        {
            await wrong.Should().ThrowAsync<UnauthorizedException>();
        }

        // The share is now BOTH locked out and revoked. A locked-out guesser must not be able to read the
        // difference between "still there" and "gone" off the answer (FS §10), so the lockout wins.
        await harness.Shares.RevokeAsync(created.Share.Id, ct);

        var act = () => harness.Shares.ResolveAsync(created.Token, "hunter2", ct);
        await act.Should().ThrowAsync<RateLimitedException>();
    }

    [Fact]
    public async Task ResolveAsync_ignores_a_password_supplied_for_a_share_that_has_none()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        var access = await harness.Shares.ResolveAsync(created.Token, "anything", ct);

        access.Info.Node.Path.Should().Be(FilePath);
    }

    [Fact]
    public async Task TryConsumeAsync_grants_exactly_the_download_cap()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness, maxDownloads: 1);

        (await harness.Shares.TryConsumeAsync(created.Share, ct)).Should().BeTrue();
        created.Share.Downloads.Should().Be(1);
        created.Share.LastAccessAt.Should().Be(harness.Clock.UtcNow);

        (await harness.Shares.TryConsumeAsync(created.Share, ct)).Should().BeFalse();
        created.Share.Downloads.Should().Be(1);
        harness.Index.Shares[created.Share.Id].Downloads.Should().Be(1);
    }

    [Fact]
    public async Task TryConsumeAsync_never_refuses_an_uncapped_share()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        for (var i = 0; i < 5; i++)
        {
            (await harness.Shares.TryConsumeAsync(created.Share, ct)).Should().BeTrue();
        }

        created.Share.Downloads.Should().Be(5);
        harness.Index.Shares[created.Share.Id].Downloads.Should().Be(5);
    }

    [Fact]
    public async Task ListAsync_returns_the_newest_first_with_the_state_computed()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var first = await CreateShareAsync(harness);
        var second = await CreateShareAsync(harness);

        var page = await harness.Shares.ListAsync(null, 10, ct);

        page.Items.Select(i => i.Share.Id).Should().Equal(second.Share.Id, first.Share.Id);
        page.Items.Should().OnlyContain(i => i.State == ShareState.Active);
        page.Items.Should().OnlyContain(i => i.Node != null);
    }

    /// <summary>Was an N+1: one <c>GetByIdAsync</c> per row, sequentially awaited. A page's nodes come back in
    /// one batched <c>GetByIdsAsync</c> call instead.</summary>
    [Fact]
    public async Task ListAsync_looks_up_every_share_s_node_in_one_batched_call()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        await CreateShareAsync(harness);
        await CreateShareAsync(harness);
        await CreateShareAsync(harness);

        var countingNodes = new CountingNodeRepository(harness.Index);
        var service = new ShareService(
            harness.Index, countingNodes, harness.Index, harness.Index, harness.PasswordHasher, harness.Lockout,
            harness.Clock, NullLogger<ShareService>.Instance);

        var page = await service.ListAsync(null, 10, ct);

        page.Items.Should().HaveCount(3);
        countingNodes.SingleLookups.Should().Be(0, "ListAsync must not fetch one share's node at a time");
        countingNodes.BatchLookups.Should().Be(1, "one repository call for the whole page, not one per share");
    }

    [Fact]
    public async Task ListAsync_reports_every_state_a_share_can_be_in()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var active = await CreateShareAsync(harness);
        var revoked = await CreateShareAsync(harness);
        var expired = await CreateShareAsync(harness, expiresIn: TimeSpan.FromHours(1));
        var exhausted = await CreateShareAsync(harness, maxDownloads: 1);

        await harness.Shares.RevokeAsync(revoked.Share.Id, ct);
        (await harness.Shares.TryConsumeAsync(exhausted.Share, ct)).Should().BeTrue();
        harness.Clock.Advance(TimeSpan.FromHours(2));

        var byId = (await harness.Shares.ListAsync(null, 10, ct)).Items.ToDictionary(i => i.Share.Id, i => i.State);

        byId[active.Share.Id].Should().Be(ShareState.Active);
        byId[revoked.Share.Id].Should().Be(ShareState.Revoked);
        byId[expired.Share.Id].Should().Be(ShareState.Expired);
        byId[exhausted.Share.Id].Should().Be(ShareState.Exhausted);
    }

    [Fact]
    public async Task ListAsync_reports_a_trashed_file_as_dangling_and_still_returns_its_node()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        await harness.Namespace.DeleteAsync(VirtualPath.Parse(FilePath), recursive: false, permanent: false, ct);

        var info = (await harness.Shares.ListAsync(null, 10, ct)).Items.Single();

        info.State.Should().Be(ShareState.Dangling);
        info.Node.Should().NotBeNull();
        info.Node!.Id.Should().Be(created.Share.NodeId);
    }

    [Fact]
    public async Task GetAsync_returns_one_share_and_rejects_an_unknown_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        var info = await harness.Shares.GetAsync(created.Share.Id, ct);
        info.Share.Id.Should().Be(created.Share.Id);
        info.State.Should().Be(ShareState.Active);

        var act = () => harness.Shares.GetAsync("sh_nope", ct);
        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task RevokeAsync_is_idempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();
        var created = await CreateShareAsync(harness);

        var first = await harness.Shares.RevokeAsync(created.Share.Id, ct);
        first.State.Should().Be(ShareState.Revoked);
        first.Share.RevokedAt.Should().Be(harness.Clock.UtcNow);

        harness.Clock.Advance(TimeSpan.FromHours(1));
        var second = await harness.Shares.RevokeAsync(created.Share.Id, ct);

        second.Share.RevokedAt.Should().Be(first.Share.RevokedAt);
        second.State.Should().Be(ShareState.Revoked);
    }

    [Fact]
    public async Task RevokeAsync_rejects_an_unknown_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await NewHarnessAsync();

        var act = () => harness.Shares.RevokeAsync("sh_nope", ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public void StateOf_prefers_revoked_over_every_other_reason_a_share_is_gone()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var share = new Share
        {
            Id = "sh_1",
            TokenHash = "hash",
            NodeId = "n_1",
            ExpiresAt = now.AddHours(-1),
            MaxDownloads = 1,
            Downloads = 1,
            CreatedAt = now.AddDays(-1),
            RevokedAt = now.AddMinutes(-5),
        };

        ShareService.StateOf(share, null, now).Should().Be(ShareState.Revoked);

        share.RevokedAt = null;
        ShareService.StateOf(share, null, now).Should().Be(ShareState.Expired);

        share.ExpiresAt = now.AddHours(1);
        ShareService.StateOf(share, null, now).Should().Be(ShareState.Exhausted);

        share.Downloads = 0;
        ShareService.StateOf(share, null, now).Should().Be(ShareState.Dangling);
    }

    [Fact]
    public void StateOf_treats_an_expiry_exactly_at_now_as_expired()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var share = new Share { Id = "sh_1", TokenHash = "hash", NodeId = "n_1", ExpiresAt = now, CreatedAt = now };

        // The repository's conditional update requires expires_at > now; StateOf has to agree, or a share
        // could read Active and then be refused its body.
        ShareService.StateOf(share, null, now).Should().Be(ShareState.Expired);
    }

    private static async Task<ServiceTestHarness> NewHarnessAsync()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, FilePath, FileContent);
        return harness;
    }

    private static Task<CreatedShare> CreateShareAsync(
        ServiceTestHarness harness,
        int? maxDownloads = null,
        string? password = null,
        TimeSpan? expiresIn = null) =>
        harness.Shares.CreateAsync(
            new CreateShareRequest(
                VirtualPath.Parse(FilePath),
                harness.Clock.UtcNow + (expiresIn ?? TimeSpan.FromDays(7)),
                maxDownloads,
                password),
            TestContext.Current.CancellationToken);

    private static ShareService NewServiceOver(ServiceTestHarness harness, IShareRepository shares) =>
        new(shares, harness.Index, harness.Index, harness.Index, harness.PasswordHasher, harness.Lockout,
            harness.Clock, NullLogger<ShareService>.Instance);

    /// <summary>Counts the one lookup a malformed token must never reach.</summary>
    private sealed class CountingShareRepository(IShareRepository inner) : IShareRepository
    {
        public int TokenLookups { get; private set; }

        public Task AddAsync(Share share, CancellationToken ct) => inner.AddAsync(share, ct);

        public Task<Share?> GetByIdAsync(string id, CancellationToken ct) => inner.GetByIdAsync(id, ct);

        public Task<Share?> GetByTokenHashAsync(string tokenHash, CancellationToken ct)
        {
            TokenLookups++;
            return inner.GetByTokenHashAsync(tokenHash, ct);
        }

        public Task<Page<Share>> ListAsync(string? cursor, int limit, CancellationToken ct) =>
            inner.ListAsync(cursor, limit, ct);

        public Task UpdateAsync(Share share, CancellationToken ct) => inner.UpdateAsync(share, ct);

        public Task<bool> TryConsumeDownloadAsync(string id, DateTimeOffset now, CancellationToken ct) =>
            inner.TryConsumeDownloadAsync(id, now, ct);
    }

    /// <summary>Counts single-row vs. batched node lookups, so <c>ListAsync</c>'s N+1 fix stays fixed.
    /// Everything but the two lookup members is a plain pass-through.</summary>
    private sealed class CountingNodeRepository(INodeRepository inner) : INodeRepository
    {
        public int SingleLookups { get; private set; }

        public int BatchLookups { get; private set; }

        public Task<Node?> GetByIdAsync(string id, CancellationToken ct)
        {
            SingleLookups++;
            return inner.GetByIdAsync(id, ct);
        }

        public Task<IReadOnlyList<Node>> GetByIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
        {
            BatchLookups++;
            return inner.GetByIdsAsync(ids, ct);
        }

        public Task<Node?> GetLiveByPathAsync(VirtualPath path, CancellationToken ct) => inner.GetLiveByPathAsync(path, ct);

        public Task<IReadOnlyList<Node>> GetLiveByPathsAsync(IReadOnlyCollection<VirtualPath> paths, CancellationToken ct) =>
            inner.GetLiveByPathsAsync(paths, ct);

        public Task<Page<Node>> ListChildrenAsync(string? parentId, string? cursor, int limit, CancellationToken ct) =>
            inner.ListChildrenAsync(parentId, cursor, limit, ct);

        public Task<Page<Node>> ListSubtreeAsync(VirtualPath root, string? cursor, int limit, CancellationToken ct) =>
            inner.ListSubtreeAsync(root, cursor, limit, ct);

        public Task<IReadOnlyList<Node>> ListLiveByPathRangeAsync(
            NodeKind kind, string fromInclusive, string? toExclusive, int limit, CancellationToken ct) =>
            inner.ListLiveByPathRangeAsync(kind, fromInclusive, toExclusive, limit, ct);

        public Task<int> CountLiveFilesUnderAsync(VirtualPath root, CancellationToken ct) =>
            inner.CountLiveFilesUnderAsync(root, ct);

        public Task<long> SumLiveFileBytesUnderAsync(VirtualPath root, CancellationToken ct) =>
            inner.SumLiveFileBytesUnderAsync(root, ct);

        public Task<IReadOnlyList<string>> ListPartitionIdsUnderAsync(VirtualPath root, CancellationToken ct) =>
            inner.ListPartitionIdsUnderAsync(root, ct);

        public Task<bool> HasLiveChildrenAsync(string nodeId, CancellationToken ct) => inner.HasLiveChildrenAsync(nodeId, ct);

        public Task<IReadOnlyList<Node>> ListLiveByBlobAsync(string blobId, CancellationToken ct) =>
            inner.ListLiveByBlobAsync(blobId, ct);

        public Task<IReadOnlyList<Node>> ListByBlobAsync(string blobId, CancellationToken ct) => inner.ListByBlobAsync(blobId, ct);

        public Task<Page<Node>> ListTrashedAsync(string? cursor, int limit, string? pathPrefix, CancellationToken ct) =>
            inner.ListTrashedAsync(cursor, limit, pathPrefix, ct);

        public Task<IReadOnlyList<Node>> ListTrashedOlderThanAsync(DateTimeOffset cutoff, int limit, CancellationToken ct) =>
            inner.ListTrashedOlderThanAsync(cutoff, limit, ct);

        public Task<Node?> GetTrashedByIdAsync(string id, CancellationToken ct) => inner.GetTrashedByIdAsync(id, ct);

        public Task AddAsync(Node node, CancellationToken ct) => inner.AddAsync(node, ct);

        public Task UpdateAsync(Node node, CancellationToken ct) => inner.UpdateAsync(node, ct);

        public Task DeleteAsync(string id, CancellationToken ct) => inner.DeleteAsync(id, ct);

        public Task RewriteSubtreePathsAsync(VirtualPath oldRoot, VirtualPath newRoot, CancellationToken ct) =>
            inner.RewriteSubtreePathsAsync(oldRoot, newRoot, ct);

        public IAsyncEnumerable<Node> StreamLiveFilesUnderAsync(VirtualPath root, string? afterPath, CancellationToken ct) =>
            inner.StreamLiveFilesUnderAsync(root, afterPath, ct);
    }
}
