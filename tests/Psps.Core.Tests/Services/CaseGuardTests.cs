using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>M11.2's Core case guard (FS §15, DS §7.5, ADR-0025). A partition whose adapter does not set
/// <see cref="AdapterCapabilities.CaseSensitive"/> treats <c>report.txt</c> and <c>Report.txt</c> as one
/// name, while ps-ps' own tree keeps them apart. A move, a copy or a folder move whose target differs only by
/// letter case from a DIFFERENT live sibling on that same partition is refused with a
/// <see cref="ConflictException"/> BEFORE any provider call, read from the index alone. An upload compares
/// every path segment against the provider's own spelling, not only the leaf.
///
/// <para>The default <see cref="InMemoryAdapter"/> advertises no <see cref="AdapterCapabilities.CaseSensitive"/>,
/// so every partition here is a case-insensitive one unless a fact says otherwise.</para></summary>
public sealed class CaseGuardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static VirtualPath P(string path) => VirtualPath.Parse(path);

    // ------------------------------------------------------------ move

    [Fact]
    public async Task A_move_onto_a_case_sibling_on_the_same_partition_is_a_conflict_and_touches_no_provider()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/docs/Report.txt", "R"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/docs/notes.txt", "n"u8.ToArray());
        var adapter = harness.AdapterFor(partition);
        var callsBefore = adapter.Calls.Count;

        var act = () => harness.Namespace.MoveAsync(P("/docs/notes.txt"), P("/docs/report.txt"), overwrite: false, Ct);

        await act.Should().ThrowAsync<ConflictException>();
        adapter.Calls.Should().HaveCount(callsBefore, "the guard answers from the index, before any provider call");
        (await harness.Namespace.StatAsync(P("/docs/notes.txt"), Ct)).Node.Path.Should().Be("/docs/notes.txt");
        (await harness.Namespace.StatAsync(P("/docs/Report.txt"), Ct)).Node.Path.Should().Be("/docs/Report.txt");
        adapter.Objects.Keys.Should().Contain(["docs/Report.txt", "docs/notes.txt"]);
    }

    [Fact]
    public async Task A_move_with_overwrite_onto_a_case_sibling_is_still_a_conflict_and_trashes_nothing()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/docs/Report.txt", "R"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/docs/notes.txt", "n"u8.ToArray());
        var adapter = harness.AdapterFor(partition);
        var callsBefore = adapter.Calls.Count;

        var act = () => harness.Namespace.MoveAsync(P("/docs/notes.txt"), P("/docs/report.txt"), overwrite: true, Ct);

        await act.Should().ThrowAsync<ConflictException>();
        adapter.Calls.Should().HaveCount(callsBefore);
        harness.Index.Nodes.Values.Should().NotContain(n => n.State == Domain.NodeState.Trashed);
    }

    [Fact]
    public async Task A_case_only_rename_of_the_node_itself_is_allowed()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/docs/a.txt", "a"u8.ToArray());

        var moved = await harness.Namespace.MoveNodeAsync(P("/docs/a.txt"), P("/docs/A.txt"), overwrite: false, Ct);

        moved.Node.Path.Should().Be("/docs/A.txt");
        harness.AdapterFor(partition).Objects.Keys.Should().Contain("docs/A.txt").And.NotContain("docs/a.txt");
    }

    /// <summary>The adapter contract has no folder move: a folder move moves its files one by one, and a
    /// case-insensitive provider resolves <c>vol/A</c> to the existing <c>vol/a</c>, so the provider folder
    /// would keep its old spelling while the index says <c>/vol/A</c> — and every later upload into it would
    /// then be refused by the segment guard. So a case-only rename of a FOLDER with content on a
    /// case-insensitive partition is refused before anything changes (ADR-0025).</summary>
    [Fact]
    public async Task A_case_only_rename_of_a_folder_with_content_on_a_case_insensitive_partition_is_refused()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a/f.txt", "f"u8.ToArray());
        var adapter = harness.AdapterFor(partition);
        var callsBefore = adapter.Calls.Count;

        var act = () => harness.Namespace.MoveAsync(P("/vol/a"), P("/vol/A"), overwrite: false, Ct);

        await act.Should().ThrowAsync<ConflictException>();
        adapter.Calls.Should().HaveCount(callsBefore);
        harness.Index.Jobs.Should().BeEmpty("no folder-move job is enqueued");
        harness.Index.Nodes.Values.Should().Contain(n => n.Path == "/vol/a/f.txt" && n.State == Domain.NodeState.Live);
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path.StartsWith("/vol/A", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_case_only_rename_of_an_empty_folder_is_allowed()
    {
        using var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await harness.Namespace.EnsureFolderAsync(P("/vol/a/sub"), Ct);

        var moved = await harness.MoveAndRunAsync("/vol/a", "/vol/A", overwrite: false, Ct);

        moved.Node.Path.Should().Be("/vol/A");
        (await harness.Namespace.StatAsync(P("/vol/A/sub"), Ct)).Node.Path.Should().Be("/vol/A/sub");
    }

    [Fact]
    public async Task A_case_only_rename_of_a_folder_whose_content_is_only_on_case_sensitive_partitions_is_allowed()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        harness.AdapterFor(partition).Capabilities |= AdapterCapabilities.CaseSensitive;
        await TestSupport.UploadAsync(harness, "/vol/a/f.txt", "f"u8.ToArray());

        var moved = await harness.MoveAndRunAsync("/vol/a", "/vol/A", overwrite: false, Ct);

        moved.Node.Path.Should().Be("/vol/A");
        (await harness.Namespace.StatAsync(P("/vol/A/f.txt"), Ct)).Node.Path.Should().Be("/vol/A/f.txt");
        harness.AdapterFor(partition).Objects.Keys.Should().Contain("vol/A/f.txt");
    }

    /// <summary>The regression the refusal exists to prevent, on a fake that really matches names
    /// case-insensitively: the rename is refused, and uploads into the folder under its original spelling
    /// keep working.</summary>
    [Fact]
    public async Task After_a_refused_case_only_folder_rename_uploads_into_the_original_folder_keep_working()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        adapter.MatchesNamesCaseInsensitively = true;
        await TestSupport.UploadAsync(harness, "/vol/a/f.txt", "f"u8.ToArray());

        var rename = () => harness.Namespace.MoveAsync(P("/vol/a"), P("/vol/A"), overwrite: false, Ct);
        await rename.Should().ThrowAsync<ConflictException>();

        var put = await TestSupport.UploadAsync(harness, "/vol/a/new.txt", "n"u8.ToArray());

        put.Node.Node.Path.Should().Be("/vol/a/new.txt");
        adapter.Objects.Keys.Should().Contain(["vol/a/f.txt", "vol/a/new.txt"]);
    }

    [Fact]
    public async Task A_case_sibling_on_a_different_partition_is_not_a_conflict()
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1"), new FakeAdapterFactory("fake2"));
        var p1 = harness.AddPartition("p1", provider: "fake1");
        harness.AddPartition("p2", provider: "fake2");
        await TestSupport.UploadAsync(harness, "/docs/Report.txt", "R"u8.ToArray(), partitionOverride: "p2");
        await TestSupport.UploadAsync(harness, "/docs/notes.txt", "n"u8.ToArray(), partitionOverride: "p1");

        var moved = await harness.Namespace.MoveNodeAsync(P("/docs/notes.txt"), P("/docs/report.txt"), overwrite: false, Ct);

        moved.Node.Path.Should().Be("/docs/report.txt");
        moved.Partition!.Id.Should().Be(p1.Id);
        harness.AdapterFor(p1).Objects.Keys.Should().Contain("docs/report.txt");
    }

    [Fact]
    public async Task A_move_into_a_case_variant_of_an_existing_folder_is_a_conflict()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/sub/x.txt", "x"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/notes.txt", "n"u8.ToArray());
        var adapter = harness.AdapterFor(partition);
        var callsBefore = adapter.Calls.Count;

        var act = () => harness.Namespace.MoveAsync(P("/vol/notes.txt"), P("/vol/Sub/notes.txt"), overwrite: false, Ct);

        await act.Should().ThrowAsync<ConflictException>("every segment of the target is compared, not only the leaf");
        adapter.Calls.Should().HaveCount(callsBefore);
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path == "/vol/Sub", "nothing is created in the index either");
    }

    // ------------------------------------------------------------ copy

    [Fact]
    public async Task A_copy_onto_a_case_sibling_on_the_same_partition_is_a_conflict_and_touches_no_provider()
    {
        using var harness = new ServiceTestHarness();
        harness.DisableDedup();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/docs/Report.txt", "R"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/docs/notes.txt", "n"u8.ToArray());
        var adapter = harness.AdapterFor(partition);
        var callsBefore = adapter.Calls.Count;

        var act = () => harness.Namespace.CopyAsync(P("/docs/notes.txt"), P("/docs/report.txt"), overwrite: false, Ct);

        await act.Should().ThrowAsync<ConflictException>();
        adapter.Calls.Should().HaveCount(callsBefore);
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path == "/docs/report.txt");
    }

    [Fact]
    public async Task A_copy_onto_a_case_variant_of_its_own_source_is_a_conflict()
    {
        using var harness = new ServiceTestHarness();
        harness.DisableDedup();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/docs/a.txt", "a"u8.ToArray());
        var adapter = harness.AdapterFor(partition);
        var callsBefore = adapter.Calls.Count;

        var act = () => harness.Namespace.CopyAsync(P("/docs/a.txt"), P("/docs/A.txt"), overwrite: false, Ct);

        await act.Should().ThrowAsync<ConflictException>("a copy keeps its source, so the two would share one provider name");
        adapter.Calls.Should().HaveCount(callsBefore);
    }

    // ------------------------------------------------------------ folder move / folder copy

    [Fact]
    public async Task A_folder_move_onto_a_case_sibling_folder_is_a_conflict_and_touches_no_provider()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a/f.txt", "f"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/b/g.txt", "g"u8.ToArray());
        var adapter = harness.AdapterFor(partition);
        var callsBefore = adapter.Calls.Count;

        var act = () => harness.Namespace.MoveAsync(P("/vol/a"), P("/vol/B"), overwrite: false, Ct);

        await act.Should().ThrowAsync<ConflictException>();
        adapter.Calls.Should().HaveCount(callsBefore);
        harness.Index.Jobs.Should().BeEmpty("no folder-move job is enqueued");
        (await harness.Namespace.StatAsync(P("/vol/a/f.txt"), Ct)).Node.Path.Should().Be("/vol/a/f.txt");
    }

    [Fact]
    public async Task A_folder_copy_onto_a_case_sibling_folder_is_a_conflict()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a/f.txt", "f"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/b/g.txt", "g"u8.ToArray());
        var adapter = harness.AdapterFor(partition);
        var callsBefore = adapter.Calls.Count;

        var act = () => harness.Namespace.CopyAsync(P("/vol/a"), P("/vol/B"), overwrite: false, Ct);

        await act.Should().ThrowAsync<ConflictException>();
        adapter.Calls.Should().HaveCount(callsBefore);
        harness.Index.Jobs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_folder_move_beside_a_case_sibling_whose_files_are_on_another_partition_is_allowed()
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1"), new FakeAdapterFactory("fake2"));
        harness.AddPartition("p1", provider: "fake1");
        harness.AddPartition("p2", provider: "fake2");
        await TestSupport.UploadAsync(harness, "/vol/a/f.txt", "f"u8.ToArray(), partitionOverride: "p1");
        await TestSupport.UploadAsync(harness, "/vol/b/g.txt", "g"u8.ToArray(), partitionOverride: "p2");

        var moved = await harness.MoveAndRunAsync("/vol/a", "/vol/B", overwrite: false, Ct);

        moved.Node.Path.Should().Be("/vol/B");
    }

    // ------------------------------------------------------------ CaseSensitive passes through

    [Fact]
    public async Task With_CaseSensitive_set_a_move_onto_a_case_sibling_passes_through()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        harness.AdapterFor(partition).Capabilities |= AdapterCapabilities.CaseSensitive;
        await TestSupport.UploadAsync(harness, "/docs/Report.txt", "R"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/docs/notes.txt", "n"u8.ToArray());

        var moved = await harness.Namespace.MoveNodeAsync(P("/docs/notes.txt"), P("/docs/report.txt"), overwrite: false, Ct);

        moved.Node.Path.Should().Be("/docs/report.txt");
        harness.AdapterFor(partition).Objects.Keys.Should().Contain(["docs/Report.txt", "docs/report.txt"]);
    }

    [Fact]
    public async Task With_CaseSensitive_set_a_copy_onto_a_case_sibling_passes_through()
    {
        using var harness = new ServiceTestHarness();
        harness.DisableDedup();
        var partition = harness.AddPartition("p1");
        harness.AdapterFor(partition).Capabilities |= AdapterCapabilities.CaseSensitive;
        await TestSupport.UploadAsync(harness, "/docs/Report.txt", "R"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/docs/notes.txt", "n"u8.ToArray());

        var copied = await harness.Namespace.CopyNodeAsync(P("/docs/notes.txt"), P("/docs/report.txt"), overwrite: false, Ct);

        copied.Node.Path.Should().Be("/docs/report.txt");
    }

    [Fact]
    public async Task With_CaseSensitive_set_a_folder_move_onto_a_case_sibling_passes_through()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        harness.AdapterFor(partition).Capabilities |= AdapterCapabilities.CaseSensitive;
        await TestSupport.UploadAsync(harness, "/vol/a/f.txt", "f"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/b/g.txt", "g"u8.ToArray());

        var moved = await harness.MoveAndRunAsync("/vol/a", "/vol/B", overwrite: false, Ct);

        moved.Node.Path.Should().Be("/vol/B");
    }

    // ------------------------------------------------------------ upload segments

    [Fact]
    public async Task An_upload_under_a_case_variant_of_an_existing_folder_is_refused_before_any_folder_is_created()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        adapter.MatchesNamesCaseInsensitively = true;
        await TestSupport.UploadAsync(harness, "/vol/docs/a.txt", "a"u8.ToArray());
        var callsBefore = adapter.Calls.Count;

        var act = () => TestSupport.UploadAsync(harness, "/vol/Docs/new.txt", "n"u8.ToArray());

        await act.Should().ThrowAsync<ConflictException>("the folder segment is compared, not only the leaf");
        var calls = adapter.Calls.Skip(callsBefore).ToList();
        calls.Should().NotContain(c => c.StartsWith("ensure-folder", StringComparison.Ordinal));
        calls.Should().NotContain(c => c.StartsWith("put", StringComparison.Ordinal) || c.StartsWith("begin-upload", StringComparison.Ordinal));
        adapter.Objects.Keys.Should().Equal("vol/docs/a.txt");
    }

    [Fact]
    public async Task An_upload_under_the_exact_spelling_of_an_existing_folder_goes_through()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        adapter.MatchesNamesCaseInsensitively = true;
        await TestSupport.UploadAsync(harness, "/vol/docs/a.txt", "a"u8.ToArray());

        await TestSupport.UploadAsync(harness, "/vol/docs/new.txt", "n"u8.ToArray());

        adapter.Objects.Keys.Should().Contain("vol/docs/new.txt");
    }

    [Fact]
    public async Task With_CaseSensitive_set_an_upload_under_a_case_variant_folder_passes_through()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        adapter.MatchesNamesCaseInsensitively = true;
        adapter.Capabilities |= AdapterCapabilities.CaseSensitive;
        await TestSupport.UploadAsync(harness, "/vol/docs/a.txt", "a"u8.ToArray());

        await TestSupport.UploadAsync(harness, "/vol/Docs/new.txt", "n"u8.ToArray());

        adapter.Objects.Keys.Should().Contain("vol/Docs/new.txt");
    }
}
