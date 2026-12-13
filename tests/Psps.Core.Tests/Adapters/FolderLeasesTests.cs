using FluentAssertions;
using Psps.Core.Adapters;
using Psps.Core.Paths;

namespace Psps.Core.Tests.Adapters;

/// <summary>The per-adapter folder lease behind ADR-0024: shared leases on a folder and its ancestors for
/// writes, one exclusive lease on the folder itself for <c>DeleteFolderIfEmptyAsync</c>.
///
/// <para>Every wait here is released by the test itself (a lease disposed), never by the clock; the one
/// timeout that is the thing under test expires while a holder deliberately never lets go, and
/// <see cref="HangGuard"/> only stops a broken build from hanging the run.</para></summary>
public sealed class FolderLeasesTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    /// <summary>Long enough that an exclusive under test never gives up on its own before the test releases it.</summary>
    private static readonly TimeSpan Patient = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProviderPath P(string value) => ProviderPath.Parse(value);

    [Fact]
    public async Task Shared_leases_on_the_same_folder_coexist()
    {
        var leases = new FolderLeases();

        using var first = await leases.AcquireSharedAsync(P("/a/b"), Ct).WaitAsync(HangGuard, Ct);
        var second = leases.AcquireSharedAsync(P("/a/b"), Ct);

        second.IsCompletedSuccessfully.Should().BeTrue("a second writer into the same folder never waits for the first");
        (await second).Dispose();
    }

    [Fact]
    public async Task An_exclusive_waits_for_the_shared_holders_on_its_folder()
    {
        var leases = new FolderLeases();
        var shared = await leases.AcquireSharedAsync(P("/a"), Ct);

        var exclusive = leases.TryAcquireExclusiveAsync(P("/a"), Patient, Ct);
        exclusive.IsCompleted.Should().BeFalse("a writer is still inside /a");

        shared.Dispose();

        using var granted = await exclusive.WaitAsync(HangGuard, Ct);
        granted.Should().NotBeNull();
    }

    [Fact]
    public async Task A_waiting_exclusive_blocks_new_shared_leases_on_its_folder()
    {
        var leases = new FolderLeases();
        var early = await leases.AcquireSharedAsync(P("/a"), Ct);
        var exclusive = leases.TryAcquireExclusiveAsync(P("/a"), Patient, Ct);

        var late = leases.AcquireSharedAsync(P("/a"), Ct);
        late.IsCompleted.Should().BeFalse("an exclusive is queued on /a, so a new writer must not overtake it");

        early.Dispose();
        var granted = await exclusive.WaitAsync(HangGuard, Ct);
        granted.Should().NotBeNull();
        late.IsCompleted.Should().BeFalse("the exclusive now holds /a");

        granted!.Dispose();
        (await late.WaitAsync(HangGuard, Ct)).Dispose();
        leases.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_held_exclusive_blocks_new_shared_leases_until_it_is_released()
    {
        var leases = new FolderLeases();
        var exclusive = await leases.TryAcquireExclusiveAsync(P("/a"), Patient, Ct).WaitAsync(HangGuard, Ct);
        exclusive.Should().NotBeNull();

        var shared = leases.AcquireSharedAsync(P("/a/f"), Ct);
        shared.IsCompleted.Should().BeFalse();

        exclusive!.Dispose();
        (await shared.WaitAsync(HangGuard, Ct)).Dispose();
    }

    [Fact]
    public async Task A_shared_lease_holds_every_ancestor_of_its_folder()
    {
        var leases = new FolderLeases();
        var shared = await leases.AcquireSharedAsync(P("/a/b/c"), Ct);

        var onA = leases.TryAcquireExclusiveAsync(P("/a"), Patient, Ct);
        var onAB = leases.TryAcquireExclusiveAsync(P("/a/b"), Patient, Ct);
        var onABC = leases.TryAcquireExclusiveAsync(P("/a/b/c"), Patient, Ct);

        onA.IsCompleted.Should().BeFalse();
        onAB.IsCompleted.Should().BeFalse();
        onABC.IsCompleted.Should().BeFalse();

        shared.Dispose();

        foreach (var exclusive in new[] { onA, onAB, onABC })
        {
            using var granted = await exclusive.WaitAsync(HangGuard, Ct);
            granted.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task An_exclusive_on_a_sibling_folder_does_not_wait()
    {
        var leases = new FolderLeases();
        using var shared = await leases.AcquireSharedAsync(P("/a/b/c"), Ct);

        var sibling = leases.TryAcquireExclusiveAsync(P("/a/x"), Patient, Ct);
        var descendant = leases.TryAcquireExclusiveAsync(P("/a/b/c/d"), Patient, Ct);

        sibling.IsCompletedSuccessfully.Should().BeTrue("/a/x is not an ancestor of /a/b/c");
        descendant.IsCompletedSuccessfully.Should().BeTrue("a shared lease holds ancestors, never descendants");
        (await sibling).Should().NotBeNull();
        (await descendant).Should().NotBeNull();
        (await sibling)!.Dispose();
        (await descendant)!.Dispose();
    }

    [Fact]
    public async Task A_lease_on_the_root_holds_nothing()
    {
        var leases = new FolderLeases();
        using var shared = await leases.AcquireSharedAsync(ProviderPath.Root, Ct);

        leases.Count.Should().Be(0, "the partition root is never deleted, so a lease on it has nothing to protect");
    }

    [Fact]
    public async Task An_exclusive_that_times_out_returns_null_and_acquires_nothing()
    {
        var leases = new FolderLeases();
        var shared = await leases.AcquireSharedAsync(P("/a"), Ct);

        var exclusive = await leases.TryAcquireExclusiveAsync(P("/a"), TimeSpan.FromMilliseconds(50), Ct).WaitAsync(HangGuard, Ct);

        exclusive.Should().BeNull("the writer never left /a within the wait");

        // Nothing is held on /a's behalf any more: a new writer gets straight in, and once the original writer
        // leaves, a fresh exclusive is granted at once.
        var late = leases.AcquireSharedAsync(P("/a"), Ct);
        late.IsCompletedSuccessfully.Should().BeTrue("a timed-out exclusive must stop blocking new writers");
        (await late).Dispose();
        shared.Dispose();

        using var granted = await leases.TryAcquireExclusiveAsync(P("/a"), Patient, Ct).WaitAsync(HangGuard, Ct);
        granted.Should().NotBeNull();
    }

    [Fact]
    public async Task A_zero_timeout_answers_at_once_when_the_folder_is_busy()
    {
        var leases = new FolderLeases();
        using var shared = await leases.AcquireSharedAsync(P("/a"), Ct);

        var exclusive = leases.TryAcquireExclusiveAsync(P("/a"), TimeSpan.Zero, Ct);

        exclusive.IsCompletedSuccessfully.Should().BeTrue();
        (await exclusive).Should().BeNull();
    }

    [Fact]
    public async Task A_second_exclusive_on_the_same_folder_waits_for_the_first()
    {
        var leases = new FolderLeases();
        var first = await leases.TryAcquireExclusiveAsync(P("/a"), Patient, Ct);

        var second = leases.TryAcquireExclusiveAsync(P("/a"), Patient, Ct);
        second.IsCompleted.Should().BeFalse();

        first!.Dispose();
        using var granted = await second.WaitAsync(HangGuard, Ct);
        granted.Should().NotBeNull();
    }

    [Fact]
    public async Task Cancelling_a_waiting_shared_lease_leaves_nothing_behind()
    {
        var leases = new FolderLeases();
        var exclusive = await leases.TryAcquireExclusiveAsync(P("/a"), Patient, Ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var shared = leases.AcquireSharedAsync(P("/a/b"), cts.Token);
        await cts.CancelAsync();

        var act = () => shared.WaitAsync(HangGuard, Ct);
        await act.Should().ThrowAsync<OperationCanceledException>();

        exclusive!.Dispose();
        leases.Count.Should().Be(0);
    }

    [Fact]
    public async Task Cancelling_a_waiting_exclusive_unblocks_the_writers_it_held_back()
    {
        var leases = new FolderLeases();
        var early = await leases.AcquireSharedAsync(P("/a"), Ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var exclusive = leases.TryAcquireExclusiveAsync(P("/a"), Patient, cts.Token);
        var late = leases.AcquireSharedAsync(P("/a"), Ct);
        late.IsCompleted.Should().BeFalse();

        await cts.CancelAsync();

        var act = () => exclusive.WaitAsync(HangGuard, Ct);
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await late.WaitAsync(HangGuard, Ct)).Dispose();
        early.Dispose();
        leases.Count.Should().Be(0);
    }

    /// <summary>A request whose caller has already gone must not be granted a lease nobody will release: on a
    /// free folder the grant would otherwise happen without ever looking at the token.</summary>
    [Fact]
    public async Task A_shared_request_with_a_cancelled_token_acquires_nothing()
    {
        var leases = new FolderLeases();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await cts.CancelAsync();

        var act = () => leases.AcquireSharedAsync(P("/a/b"), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        leases.Count.Should().Be(0);
        var exclusive = leases.TryAcquireExclusiveAsync(P("/a"), TimeSpan.Zero, Ct);
        exclusive.IsCompletedSuccessfully.Should().BeTrue("nothing holds /a, so an exclusive is granted at once");
        using var granted = await exclusive;
        granted.Should().NotBeNull();
    }

    [Fact]
    public async Task An_exclusive_request_with_a_cancelled_token_acquires_nothing()
    {
        var leases = new FolderLeases();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await cts.CancelAsync();

        var act = () => leases.TryAcquireExclusiveAsync(P("/a"), Patient, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        leases.Count.Should().Be(0);
        var shared = leases.AcquireSharedAsync(P("/a/b"), Ct);
        shared.IsCompletedSuccessfully.Should().BeTrue("no exclusive holds /a, so a writer is granted at once");
        (await shared).Dispose();
    }

    [Theory]
    [InlineData(new[] { 0, 1, 2 })]
    [InlineData(new[] { 2, 1, 0 })]
    [InlineData(new[] { 1, 0, 2 })]
    [InlineData(new[] { 2, 0, 1 })]
    public async Task Leases_release_in_any_order_and_leave_no_entry_behind(int[] order)
    {
        var leases = new FolderLeases();
        var held = new[]
        {
            await leases.AcquireSharedAsync(P("/a/b/c"), Ct),
            await leases.AcquireSharedAsync(P("/a/b"), Ct),
            (await leases.TryAcquireExclusiveAsync(P("/a/x"), Patient, Ct))!,
        };
        leases.Count.Should().BeGreaterThan(0);

        foreach (var index in order)
        {
            held[index].Dispose();
        }

        leases.Count.Should().Be(0, "an entry with no holder and no waiter is removed");
        using var granted = await leases.TryAcquireExclusiveAsync(P("/a"), TimeSpan.Zero, Ct);
        granted.Should().NotBeNull("nothing holds /a once every lease is gone");
    }

    [Fact]
    public async Task Disposing_a_lease_twice_releases_it_once()
    {
        var leases = new FolderLeases();
        var first = await leases.AcquireSharedAsync(P("/a"), Ct);
        using var second = await leases.AcquireSharedAsync(P("/a"), Ct);

        first.Dispose();
        first.Dispose();

        var exclusive = leases.TryAcquireExclusiveAsync(P("/a"), TimeSpan.Zero, Ct);
        (await exclusive).Should().BeNull("the second writer still holds /a; a double dispose must not release it too");
    }

    [Fact]
    public async Task Keys_compare_ordinally()
    {
        var leases = new FolderLeases();
        using var shared = await leases.AcquireSharedAsync(P("/A/b"), Ct);

        using var other = await leases.TryAcquireExclusiveAsync(P("/a"), TimeSpan.Zero, Ct);

        other.Should().NotBeNull("provider paths are compared ordinally, so /a is not /A");
    }
}
