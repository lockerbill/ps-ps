using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Paths;

namespace Psps.Index.Tests;

public sealed class NodeRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static Node NewNode(string? parentId, string name, string path, NodeKind kind = NodeKind.Folder) =>
        new()
        {
            Id = Id.New(Id.Node),
            ParentId = parentId,
            Name = name,
            Kind = kind,
            Path = path,
            State = NodeState.Live,
            Mtime = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    [Fact]
    public async Task AddAsync_then_GetByIdAsync_and_GetLiveByPathAsync_return_the_node()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var node = NewNode(null, "vol-basic", "/vol-basic");
        await repo.AddAsync(node, CancellationToken.None);

        var byId = await repo.GetByIdAsync(node.Id, CancellationToken.None);
        var byPath = await repo.GetLiveByPathAsync(VirtualPath.Parse("/vol-basic"), CancellationToken.None);

        byId.Should().NotBeNull();
        byId!.Name.Should().Be("vol-basic");
        byPath.Should().NotBeNull();
        byPath!.Id.Should().Be(node.Id);
    }

    [Fact]
    public async Task GetLiveByPathsAsync_returns_only_the_matching_live_nodes()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var a = NewNode(null, "batch-a", "/batch-a");
        var b = NewNode(null, "batch-b", "/batch-b");
        await repo.AddAsync(a, CancellationToken.None);
        await repo.AddAsync(b, CancellationToken.None);

        var result = await repo.GetLiveByPathsAsync(
            [VirtualPath.Parse("/batch-a"), VirtualPath.Parse("/batch-b"), VirtualPath.Parse("/batch-missing")],
            CancellationToken.None);

        result.Select(n => n.Path).Should().BeEquivalentTo("/batch-a", "/batch-b");
    }

    [Fact]
    public async Task ListChildrenAsync_orders_by_BINARY_collation_uppercase_before_lowercase()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var parent = NewNode(null, "order-parent", "/order-parent");
        await repo.AddAsync(parent, CancellationToken.None);
        await repo.AddAsync(NewNode(parent.Id, "a", "/order-parent/a"), CancellationToken.None);
        await repo.AddAsync(NewNode(parent.Id, "B", "/order-parent/B"), CancellationToken.None);

        var page = await repo.ListChildrenAsync(parent.Id, cursor: null, limit: 10, CancellationToken.None);

        // Byte order (SQLite BINARY collation): 'B' (0x42) sorts before 'a' (0x61).
        page.Items.Select(n => n.Name).Should().Equal("B", "a");
    }

    [Fact]
    public async Task ListChildrenAsync_pages_with_a_cursor()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var parent = NewNode(null, "page-parent", "/page-parent");
        await repo.AddAsync(parent, CancellationToken.None);
        await repo.AddAsync(NewNode(parent.Id, "c1", "/page-parent/c1"), CancellationToken.None);
        await repo.AddAsync(NewNode(parent.Id, "c2", "/page-parent/c2"), CancellationToken.None);
        await repo.AddAsync(NewNode(parent.Id, "c3", "/page-parent/c3"), CancellationToken.None);

        var firstPage = await repo.ListChildrenAsync(parent.Id, cursor: null, limit: 2, CancellationToken.None);
        firstPage.Items.Select(n => n.Name).Should().Equal("c1", "c2");
        firstPage.NextCursor.Should().NotBeNull();

        var secondPage = await repo.ListChildrenAsync(parent.Id, firstPage.NextCursor, limit: 2, CancellationToken.None);
        secondPage.Items.Select(n => n.Name).Should().Equal("c3");
        secondPage.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task ListChildrenAsync_with_null_parentId_lists_volumes()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var volume = NewNode(null, "volumes-probe", "/volumes-probe");
        await repo.AddAsync(volume, CancellationToken.None);

        var page = await repo.ListChildrenAsync(parentId: null, cursor: null, limit: 1000, CancellationToken.None);

        page.Items.Select(n => n.Id).Should().Contain(volume.Id);
    }

    [Fact]
    public async Task ListSubtreeAsync_is_path_ordered_and_excludes_the_root_itself()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var root = NewNode(null, "subtree-root", "/subtree-root");
        var child = NewNode(root.Id, "a", "/subtree-root/a");
        var grandchild = NewNode(child.Id, "b", "/subtree-root/a/b", NodeKind.File);
        // A sibling volume that merely shares a prefix must never be mistaken for a descendant.
        var sibling = NewNode(null, "subtree-root2", "/subtree-root2");

        await repo.AddAsync(root, CancellationToken.None);
        await repo.AddAsync(child, CancellationToken.None);
        await repo.AddAsync(grandchild, CancellationToken.None);
        await repo.AddAsync(sibling, CancellationToken.None);

        var page = await repo.ListSubtreeAsync(VirtualPath.Parse("/subtree-root"), cursor: null, limit: 100, CancellationToken.None);

        page.Items.Select(n => n.Path).Should().Equal("/subtree-root/a", "/subtree-root/a/b");
    }

    [Fact]
    public async Task CountLiveFilesUnderAsync_counts_only_files_recursively()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var root = NewNode(null, "count-root", "/count-root");
        var folder = NewNode(root.Id, "sub", "/count-root/sub");
        var file1 = NewNode(root.Id, "f1", "/count-root/f1", NodeKind.File);
        var file2 = NewNode(folder.Id, "f2", "/count-root/sub/f2", NodeKind.File);

        await repo.AddAsync(root, CancellationToken.None);
        await repo.AddAsync(folder, CancellationToken.None);
        await repo.AddAsync(file1, CancellationToken.None);
        await repo.AddAsync(file2, CancellationToken.None);

        var count = await repo.CountLiveFilesUnderAsync(VirtualPath.Parse("/count-root"), CancellationToken.None);

        count.Should().Be(2);
    }

    /// <summary>The oracle for a folder job's <c>bytesTotal</c> (FS §16): one SUM over the subtree's live
    /// files, folders and trashed rows excluded, and an EF <c>SumAsync</c> that really translates.</summary>
    [Fact]
    public async Task SumLiveFileBytesUnderAsync_sums_only_live_files_recursively()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var root = NewNode(null, "bytes-root", "/bytes-root");
        var folder = NewNode(root.Id, "sub", "/bytes-root/sub");
        var file1 = NewNode(root.Id, "f1", "/bytes-root/f1", NodeKind.File);
        file1.Size = 40;
        var file2 = NewNode(folder.Id, "f2", "/bytes-root/sub/f2", NodeKind.File);
        file2.Size = 2;
        var trashed = NewNode(null, "f3", "/bytes-root/f3", NodeKind.File);
        trashed.Size = 1000;
        trashed.State = NodeState.Trashed;

        await repo.AddAsync(root, CancellationToken.None);
        await repo.AddAsync(folder, CancellationToken.None);
        await repo.AddAsync(file1, CancellationToken.None);
        await repo.AddAsync(file2, CancellationToken.None);
        await repo.AddAsync(trashed, CancellationToken.None);

        var bytes = await repo.SumLiveFileBytesUnderAsync(VirtualPath.Parse("/bytes-root"), CancellationToken.None);

        bytes.Should().Be(42);

        // An empty subtree is zero, not a NULL the provider cannot map onto a long.
        (await repo.SumLiveFileBytesUnderAsync(VirtualPath.Parse("/bytes-root/sub/f2"), CancellationToken.None))
            .Should().Be(0);
    }

    [Fact]
    public async Task HasLiveChildrenAsync_reflects_live_children_only()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var empty = NewNode(null, "haschild-empty", "/haschild-empty");
        var withChild = NewNode(null, "haschild-full", "/haschild-full");
        var child = NewNode(withChild.Id, "c", "/haschild-full/c", NodeKind.File);

        await repo.AddAsync(empty, CancellationToken.None);
        await repo.AddAsync(withChild, CancellationToken.None);
        await repo.AddAsync(child, CancellationToken.None);

        (await repo.HasLiveChildrenAsync(empty.Id, CancellationToken.None)).Should().BeFalse();
        (await repo.HasLiveChildrenAsync(withChild.Id, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task AddAsync_duplicate_live_path_throws_AlreadyExistsException()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        await repo.AddAsync(NewNode(null, "dup", "/dup-path"), CancellationToken.None);

        var act = () => repo.AddAsync(NewNode(null, "dup", "/dup-path"), CancellationToken.None);

        await act.Should().ThrowAsync<AlreadyExistsException>();
    }

    [Fact]
    public async Task RewriteSubtreePathsAsync_rewrites_root_and_descendant_paths_only()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var root = NewNode(null, "rwsrc", "/rwsrc");
        var child = NewNode(root.Id, "child", "/rwsrc/child", NodeKind.File);
        var sibling = NewNode(null, "rwsrc-other", "/rwsrc-other");

        await repo.AddAsync(root, CancellationToken.None);
        await repo.AddAsync(child, CancellationToken.None);
        await repo.AddAsync(sibling, CancellationToken.None);

        await repo.RewriteSubtreePathsAsync(VirtualPath.Parse("/rwsrc"), VirtualPath.Parse("/rwdst"), CancellationToken.None);

        var updatedRoot = await repo.GetByIdAsync(root.Id, CancellationToken.None);
        var updatedChild = await repo.GetByIdAsync(child.Id, CancellationToken.None);
        var updatedSibling = await repo.GetByIdAsync(sibling.Id, CancellationToken.None);

        updatedRoot!.Path.Should().Be("/rwdst");
        // The method rewrites only the path column; the caller updates Name/ParentId separately.
        updatedRoot.Name.Should().Be("rwsrc");
        updatedChild!.Path.Should().Be("/rwdst/child");
        updatedSibling!.Path.Should().Be("/rwsrc-other");
    }

    /// <summary>SQLite's <c>substr</c> counts characters; C#'s <see cref="string.Length"/> counts UTF-16 code
    /// units, and a name outside the BMP is one of the first but two of the second. Every subtree prefix and
    /// the prefix rewrite must count the way SQLite does, or a folder with such a name loses its
    /// descendants.</summary>
    [Fact]
    public async Task A_folder_named_outside_the_BMP_keeps_its_subtree_in_queries_and_moves()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        // Top-level folders are buckets (ADR-0010), so the astral name sits one level down.
        var volume = NewNode(null, "astral-vol", "/astral-vol");
        var root = NewNode(volume.Id, "\U0001F4C1", "/astral-vol/\U0001F4C1");
        var folder = NewNode(root.Id, "sub", "/astral-vol/\U0001F4C1/sub");
        var file = NewNode(folder.Id, "f.bin", "/astral-vol/\U0001F4C1/sub/f.bin", NodeKind.File);
        file.Size = 7;
        await repo.AddAsync(volume, CancellationToken.None);
        await repo.AddAsync(root, CancellationToken.None);
        await repo.AddAsync(folder, CancellationToken.None);
        await repo.AddAsync(file, CancellationToken.None);

        var path = VirtualPath.Parse("/astral-vol/\U0001F4C1");
        var page = await repo.ListSubtreeAsync(path, cursor: null, limit: 100, CancellationToken.None);
        page.Items.Select(n => n.Path).Should().Equal("/astral-vol/\U0001F4C1/sub", "/astral-vol/\U0001F4C1/sub/f.bin");
        (await repo.CountLiveFilesUnderAsync(path, CancellationToken.None)).Should().Be(1);
        (await repo.SumLiveFileBytesUnderAsync(path, CancellationToken.None)).Should().Be(7);

        await repo.RewriteSubtreePathsAsync(VirtualPath.Parse("/astral-vol/\U0001F4C1/sub"), VirtualPath.Parse("/astral-vol/\U0001F4C1/moved"), CancellationToken.None);

        (await repo.GetByIdAsync(folder.Id, CancellationToken.None))!.Path.Should().Be("/astral-vol/\U0001F4C1/moved");
        (await repo.GetByIdAsync(file.Id, CancellationToken.None))!.Path.Should().Be("/astral-vol/\U0001F4C1/moved/f.bin");

        await repo.RewriteSubtreePathsAsync(path, VirtualPath.Parse("/astral-vol/plain"), CancellationToken.None);

        (await repo.GetByIdAsync(root.Id, CancellationToken.None))!.Path.Should().Be("/astral-vol/plain");
        (await repo.GetByIdAsync(file.Id, CancellationToken.None))!.Path.Should().Be("/astral-vol/plain/moved/f.bin");
    }

    [Fact]
    public async Task StreamLiveFilesUnderAsync_streams_files_in_path_order()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();

        var root = NewNode(null, "stream-root", "/stream-root");
        await repo.AddAsync(root, CancellationToken.None);
        await repo.AddAsync(NewNode(root.Id, "z", "/stream-root/z", NodeKind.File), CancellationToken.None);
        await repo.AddAsync(NewNode(root.Id, "a", "/stream-root/a", NodeKind.File), CancellationToken.None);
        await repo.AddAsync(NewNode(root.Id, "m", "/stream-root/m", NodeKind.File), CancellationToken.None);

        var paths = new List<string>();
        await foreach (var node in repo.StreamLiveFilesUnderAsync(VirtualPath.Parse("/stream-root"), null, CancellationToken.None))
        {
            paths.Add(node.Path);
        }

        paths.Should().Equal("/stream-root/a", "/stream-root/m", "/stream-root/z");
    }
}
