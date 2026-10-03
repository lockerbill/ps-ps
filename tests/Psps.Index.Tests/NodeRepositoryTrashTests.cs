using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

/// <summary>The three trash queries FS §7's listing and purge rest on, against real SQLite: newest-first
/// ordering with a stable keyset cursor, the <c>trash_original_path</c> prefix filter, and the
/// <c>trashed_at &lt; cutoff</c> page the bulk purge walks.</summary>
public sealed class NodeRepositoryTrashTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static readonly DateTimeOffset Base = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static Node NewTrashed(string prefix, string name, int minutesOld) =>
        new()
        {
            Id = Id.New(Id.Node),
            ParentId = null,
            Name = name,
            Kind = NodeKind.File,
            Path = $"{prefix}/{name}",
            State = NodeState.Trashed,
            Mtime = Base,
            CreatedAt = Base,
            UpdatedAt = Base,
            TrashedAt = Base.AddMinutes(-minutesOld),
            TrashOriginalPath = $"{prefix}/{name}",
            TrashReason = "delete",
        };

    [Fact]
    public async Task ListTrashedAsync_orders_newest_first_and_pages_with_a_stable_cursor()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var prefix = "/trash-order";

        var newest = NewTrashed(prefix, "c.txt", 1);
        var middle = NewTrashed(prefix, "b.txt", 2);
        var oldest = NewTrashed(prefix, "a.txt", 3);
        foreach (var node in new[] { middle, oldest, newest })
        {
            await repo.AddAsync(node, CancellationToken.None);
        }

        var first = await repo.ListTrashedAsync(null, 2, prefix + "/", CancellationToken.None);
        first.Items.Select(n => n.Id).Should().Equal(newest.Id, middle.Id);
        first.NextCursor.Should().NotBeNull();

        var second = await repo.ListTrashedAsync(first.NextCursor, 2, prefix + "/", CancellationToken.None);
        second.Items.Select(n => n.Id).Should().Equal(oldest.Id);
        second.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task ListTrashedAsync_filters_on_the_original_path_and_ignores_live_nodes()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var mine = NewTrashed("/trash-filter", "a.txt", 1);
        var other = NewTrashed("/trash-elsewhere", "a.txt", 1);
        var live = NewTrashed("/trash-filter", "live.txt", 1);
        live.State = NodeState.Live;
        live.TrashedAt = null;
        live.TrashOriginalPath = null;

        foreach (var node in new[] { mine, other, live })
        {
            await repo.AddAsync(node, CancellationToken.None);
        }

        var page = await repo.ListTrashedAsync(null, 50, "/trash-filter/", CancellationToken.None);

        page.Items.Select(n => n.Id).Should().Equal(mine.Id);
    }

    /// <summary>The prefix filter counts characters the way SQLite's <c>substr</c> does: a name outside the BMP
    /// is one character there and two UTF-16 code units in C#.</summary>
    [Fact]
    public async Task ListTrashedAsync_filters_on_an_original_path_named_outside_the_BMP()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var mine = NewTrashed("/trash-\U0001F4C1", "a.txt", 1);
        await repo.AddAsync(mine, CancellationToken.None);

        var page = await repo.ListTrashedAsync(null, 50, "/trash-\U0001F4C1/", CancellationToken.None);

        page.Items.Select(n => n.Id).Should().Equal(mine.Id);
    }

    [Fact]
    public async Task ListTrashedOlderThanAsync_returns_only_entries_past_the_cutoff_oldest_first()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var ancient = NewTrashed("/trash-cutoff", "ancient.txt", 120);
        var old = NewTrashed("/trash-cutoff", "old.txt", 90);
        var fresh = NewTrashed("/trash-cutoff", "fresh.txt", 5);
        foreach (var node in new[] { old, fresh, ancient })
        {
            await repo.AddAsync(node, CancellationToken.None);
        }

        var due = await repo.ListTrashedOlderThanAsync(Base.AddMinutes(-60), 50, CancellationToken.None);

        due.Where(n => n.Path.StartsWith("/trash-cutoff/", StringComparison.Ordinal))
            .Select(n => n.Id)
            .Should().Equal(ancient.Id, old.Id);
    }

    [Fact]
    public async Task RewriteSubtreePathsAsync_leaves_a_trashed_node_s_path_snapshot_alone()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var folder = new Node
        {
            Id = Id.New(Id.Node),
            ParentId = null,
            Name = "trash-rewrite",
            Kind = NodeKind.Folder,
            Path = "/trash-rewrite",
            State = NodeState.Live,
            Mtime = Base,
            CreatedAt = Base,
            UpdatedAt = Base,
        };
        await repo.AddAsync(folder, CancellationToken.None);

        var live = NewTrashed("/trash-rewrite", "live.txt", 1);
        live.State = NodeState.Live;
        live.TrashedAt = null;
        live.TrashOriginalPath = null;
        live.ParentId = folder.Id;
        var trashed = NewTrashed("/trash-rewrite", "gone.txt", 1);
        await repo.AddAsync(live, CancellationToken.None);
        await repo.AddAsync(trashed, CancellationToken.None);

        await repo.RewriteSubtreePathsAsync(
            Psps.Core.Paths.VirtualPath.Parse("/trash-rewrite"),
            Psps.Core.Paths.VirtualPath.Parse("/trash-moved"),
            CancellationToken.None);

        (await repo.GetByIdAsync(live.Id, CancellationToken.None))!.Path.Should().Be("/trash-moved/live.txt");
        var after = (await repo.GetByIdAsync(trashed.Id, CancellationToken.None))!;
        after.Path.Should().Be("/trash-rewrite/gone.txt", "a trashed node's path is a snapshot, not a place in the tree");
        after.TrashOriginalPath.Should().Be("/trash-rewrite/gone.txt");
    }

    [Fact]
    public async Task GetTrashedByIdAsync_returns_null_for_a_live_node()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var trashed = NewTrashed("/trash-byid", "t.txt", 1);
        var live = NewTrashed("/trash-byid", "l.txt", 1);
        live.State = NodeState.Live;
        live.TrashedAt = null;
        await repo.AddAsync(trashed, CancellationToken.None);
        await repo.AddAsync(live, CancellationToken.None);

        (await repo.GetTrashedByIdAsync(trashed.Id, CancellationToken.None)).Should().NotBeNull();
        (await repo.GetTrashedByIdAsync(live.Id, CancellationToken.None)).Should().BeNull();
        (await repo.GetTrashedByIdAsync("n_missing", CancellationToken.None)).Should().BeNull();
    }
}
