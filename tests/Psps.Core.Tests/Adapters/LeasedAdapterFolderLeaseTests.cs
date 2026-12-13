using FluentAssertions;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Paths;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Adapters;

/// <summary>The race ADR-0024 closes. Drive, OneDrive and Dropbox delete a folder recursively, so an adapter's
/// <c>DeleteFolderIfEmptyAsync</c> is "list, and delete if the listing was empty" — and anything that lands in
/// the folder between the two calls goes with it. <see cref="LeasedAdapter"/> makes writers into a folder and
/// the empty-folder delete of that folder (or of an ancestor) take turns.
///
/// <para><see cref="RecursiveFolderAdapter"/> behaves like those providers: its delete lists, parks on a gate
/// the test opens, and then removes everything under the folder. Every ordering here is forced by gates;
/// "has not reached the adapter yet" is checked the moment the call returns, which is deterministic because
/// the fake records a call synchronously on entry — without the lease, the call would already be in the log.</para></summary>
public sealed class LeasedAdapterFolderLeaseTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProviderPath P(string value) => ProviderPath.Parse(value);

    [Fact]
    public async Task A_put_arriving_during_an_empty_folder_delete_waits_until_the_delete_has_finished()
    {
        var fake = new RecursiveFolderAdapter();
        fake.HoldDeletes();
        var leased = new LeasedAdapter(fake);

        var delete = leased.DeleteFolderIfEmptyAsync(P("a"), Ct);
        await fake.DeleteListed.WaitAsync(HangGuard, Ct);

        var put = leased.PutAsync(P("a/f.txt"), Stream.Null, 0, new PutOptions(), Ct);

        fake.Log.Should().NotContain(entry => entry.StartsWith("put", StringComparison.Ordinal), "the delete has listed /a and not yet removed it");
        put.IsCompleted.Should().BeFalse();

        fake.ReleaseDeletes();
        await delete.WaitAsync(HangGuard, Ct);
        await put.WaitAsync(HangGuard, Ct);

        fake.Log.Should().Equal("delete-list a", "delete-remove a", "put a/f.txt");
        fake.Exists("a/f.txt").Should().BeTrue("the put landed after the folder was gone, so nothing removed it");
    }

    [Theory]
    [InlineData("put", "a/f.txt")]
    [InlineData("put", "a/deep/er/f.txt")]
    [InlineData("move", "a/f.txt")]
    [InlineData("copy", "a/f.txt")]
    [InlineData("ensure", "a/sub")]
    public async Task A_delete_arriving_while_a_write_is_in_flight_waits_and_then_finds_the_folder_occupied(string operation, string target)
    {
        var fake = new RecursiveFolderAdapter();
        fake.HoldWrites();
        var leased = new LeasedAdapter(fake);

        var write = Write(leased, operation, P(target));
        await fake.WriteStarted.WaitAsync(HangGuard, Ct);

        var delete = leased.DeleteFolderIfEmptyAsync(P("a"), Ct);

        fake.Log.Should().NotContain(entry => entry.StartsWith("delete", StringComparison.Ordinal), "a write into /a is still in flight");
        delete.IsCompleted.Should().BeFalse();

        fake.ReleaseWrites();
        await write.WaitAsync(HangGuard, Ct);
        await delete.WaitAsync(HangGuard, Ct);

        fake.Log.Should().Equal($"{operation} {target}", "delete-list a", "delete-skip a");
        fake.Exists(target).Should().BeTrue();
    }

    [Fact]
    public async Task A_session_begun_under_the_folder_holds_it_until_CompleteAsync()
    {
        var fake = new RecursiveFolderAdapter();
        var leased = new LeasedAdapter(fake);

        var session = await leased.BeginUploadAsync(P("a/big.bin"), null, new PutOptions(), Ct);
        await using (session.ConfigureAwait(false))
        {
            var delete = leased.DeleteFolderIfEmptyAsync(P("a"), Ct);
            delete.IsCompleted.Should().BeFalse("an upload session into /a is open");

            await session.CompleteAsync(new CompleteOptions(), Ct);
            await delete.WaitAsync(HangGuard, Ct);
        }

        fake.Log.Should().Equal("begin a/big.bin", "complete a/big.bin", "delete-list a", "delete-skip a");
        fake.Exists("a/big.bin").Should().BeTrue();
    }

    [Fact]
    public async Task Disposing_a_session_without_completing_it_releases_the_folder()
    {
        var fake = new RecursiveFolderAdapter();
        var leased = new LeasedAdapter(fake, folderDeleteWait: TimeSpan.Zero);

        var session = await leased.BeginUploadAsync(P("a/big.bin"), null, new PutOptions(), Ct);
        await session.DisposeAsync();

        await leased.DeleteFolderIfEmptyAsync(P("a"), Ct).WaitAsync(HangGuard, Ct);

        fake.Log.Should().Contain("delete-list a", "a disposed session holds nothing, so even a zero wait gets in");
    }

    [Fact]
    public async Task A_resumed_session_holds_its_folder_and_every_ancestor_until_it_is_aborted()
    {
        var fake = new RecursiveFolderAdapter();
        var leased = new LeasedAdapter(fake);

        string state;
        var begun = await leased.BeginUploadAsync(P("a/b/big.bin"), null, new PutOptions(), Ct);
        await using (begun.ConfigureAwait(false))
        {
            state = begun.Serialize();
        }

        var resumed = await leased.ResumeUploadAsync(state, Ct);
        await using (resumed.ConfigureAwait(false))
        {
            fake.Log.Should().Contain("resume fake:a/b/big.bin", "the adapter is handed back exactly the state it serialised");
            resumed.Serialize().Should().Be(state, "a resumed session serialises in the same wrapped form");

            var delete = leased.DeleteFolderIfEmptyAsync(P("a"), Ct);
            delete.IsCompleted.Should().BeFalse("the resumed session writes into /a/b, under /a");

            await resumed.AbortAsync(Ct);
            await delete.WaitAsync(HangGuard, Ct);
        }

        fake.Log.Should().EndWith(["abort a/b/big.bin", "delete-list a", "delete-remove a"]);
    }

    [Fact]
    public async Task A_state_the_wrapper_did_not_write_is_passed_through_unchanged()
    {
        var fake = new RecursiveFolderAdapter();
        var leased = new LeasedAdapter(fake, folderDeleteWait: TimeSpan.Zero);

        // A row written before ADR-0024: the adapter's own state, with no target path around it.
        var resumed = await leased.ResumeUploadAsync("fake:a/legacy.bin", Ct);
        await using (resumed.ConfigureAwait(false))
        {
            fake.Log.Should().Contain("resume fake:a/legacy.bin");
            resumed.Serialize().Should().Be("fake:a/legacy.bin");

            await leased.DeleteFolderIfEmptyAsync(P("a"), Ct).WaitAsync(HangGuard, Ct);
        }

        fake.Log.Should().Contain("delete-list a", "a session whose target is unknown can take no folder lease");
    }

    [Fact]
    public async Task A_delete_that_times_out_waiting_answers_without_calling_the_inner_adapter()
    {
        var fake = new RecursiveFolderAdapter();
        var leased = new LeasedAdapter(fake, folderDeleteWait: TimeSpan.FromMilliseconds(50));

        var session = await leased.BeginUploadAsync(P("a/x.bin"), null, new PutOptions(), Ct);
        await using (session.ConfigureAwait(false))
        {
            await leased.DeleteFolderIfEmptyAsync(P("a"), Ct).WaitAsync(HangGuard, Ct);

            fake.Log.Should().NotContain(entry => entry.StartsWith("delete", StringComparison.Ordinal), "a timed-out delete is a no-op, the same answer as a folder that is not empty");
        }

        // The timed-out wait left nothing behind: once the session is gone the folder is free again.
        await leased.DeleteFolderIfEmptyAsync(P("a"), Ct).WaitAsync(HangGuard, Ct);
        fake.Log.Should().Contain("delete-list a");
    }

    [Theory]
    [InlineData("b/f.txt")]
    [InlineData("f.txt")]
    [InlineData("ab/f.txt")]
    public async Task A_write_outside_the_folder_being_deleted_does_not_wait(string target)
    {
        var fake = new RecursiveFolderAdapter();
        fake.HoldDeletes();
        var leased = new LeasedAdapter(fake);

        var delete = leased.DeleteFolderIfEmptyAsync(P("a"), Ct);
        await fake.DeleteListed.WaitAsync(HangGuard, Ct);

        await leased.PutAsync(P(target), Stream.Null, 0, new PutOptions(), Ct).WaitAsync(HangGuard, Ct);

        fake.ReleaseDeletes();
        await delete.WaitAsync(HangGuard, Ct);
        fake.Exists(target).Should().BeTrue();
    }

    [Fact]
    public async Task A_move_leases_its_destination_only()
    {
        var fake = new RecursiveFolderAdapter();
        fake.HoldWrites();
        var leased = new LeasedAdapter(fake);

        // The ref names the source ("src/f.txt"), which the wrapper cannot read: a move takes a child OUT of
        // its source folder, and that can only make the delete's listing say "not empty" when it soon would
        // be — a folder left behind, never content lost.
        var move = leased.MoveAsync(new ProviderRef("src/f.txt"), P("dst/f.txt"), Ct);
        await fake.WriteStarted.WaitAsync(HangGuard, Ct);

        var sourceDelete = leased.DeleteFolderIfEmptyAsync(P("src"), Ct);
        sourceDelete.IsCompleted.Should().BeTrue("the move's source folder is not leased");

        var destinationDelete = leased.DeleteFolderIfEmptyAsync(P("dst"), Ct);
        destinationDelete.IsCompleted.Should().BeFalse();

        fake.ReleaseWrites();
        await move.WaitAsync(HangGuard, Ct);
        await destinationDelete.WaitAsync(HangGuard, Ct);
        fake.Exists("dst/f.txt").Should().BeTrue();
    }

    [Fact]
    public async Task An_atomic_adapters_empty_folder_delete_does_not_wait_behind_an_in_flight_put_in_the_same_folder()
    {
        var fake = new RecursiveFolderAdapter(AdapterCapabilities.AtomicEmptyFolderDelete);
        fake.HoldWrites();
        var leased = new LeasedAdapter(fake);

        var put = leased.PutAsync(P("a/f.txt"), Stream.Null, 0, new PutOptions(), Ct);
        await fake.WriteStarted.WaitAsync(HangGuard, Ct);

        var delete = leased.DeleteFolderIfEmptyAsync(P("a"), Ct);

        delete.IsCompleted.Should().BeTrue("an adapter whose empty-folder delete cannot lose content takes no folder lease");
        fake.Log.Should().Contain("delete-list a");

        fake.ReleaseWrites();
        await put.WaitAsync(HangGuard, Ct);
    }

    [Fact]
    public async Task A_non_atomic_adapters_empty_folder_delete_still_waits_behind_an_in_flight_put_in_the_same_folder()
    {
        var fake = new RecursiveFolderAdapter();
        fake.HoldWrites();
        var leased = new LeasedAdapter(fake);

        var put = leased.PutAsync(P("a/f.txt"), Stream.Null, 0, new PutOptions(), Ct);
        await fake.WriteStarted.WaitAsync(HangGuard, Ct);

        var delete = leased.DeleteFolderIfEmptyAsync(P("a"), Ct);

        delete.IsCompleted.Should().BeFalse("a list-then-delete adapter must not list while a write into the folder is in flight");
        fake.Log.Should().NotContain("delete-list a");

        fake.ReleaseWrites();
        await put.WaitAsync(HangGuard, Ct);
        await delete.WaitAsync(HangGuard, Ct);
        fake.Log.Should().Equal("put a/f.txt", "delete-list a", "delete-skip a");
    }

    [Fact]
    public async Task An_atomic_adapters_writes_are_never_held_back_by_an_empty_folder_delete_on_their_chain()
    {
        var fake = new RecursiveFolderAdapter(AdapterCapabilities.AtomicEmptyFolderDelete);
        fake.HoldDeletes();
        var leased = new LeasedAdapter(fake);

        var delete = leased.DeleteFolderIfEmptyAsync(P("bucket"), Ct);
        await fake.DeleteListed.WaitAsync(HangGuard, Ct);

        await leased.PutAsync(P("bucket/f.txt"), Stream.Null, 0, new PutOptions(), Ct).WaitAsync(HangGuard, Ct);
        await leased.PutAsync(P("bucket/deep/f.txt"), Stream.Null, 0, new PutOptions(), Ct).WaitAsync(HangGuard, Ct);

        fake.ReleaseDeletes();
        await delete.WaitAsync(HangGuard, Ct);
    }

    [Fact]
    public async Task An_atomic_adapters_session_state_is_not_wrapped_and_an_envelope_written_earlier_still_resumes()
    {
        var fake = new RecursiveFolderAdapter(AdapterCapabilities.AtomicEmptyFolderDelete);
        var leased = new LeasedAdapter(fake, folderDeleteWait: TimeSpan.Zero);

        var begun = await leased.BeginUploadAsync(P("a/big.bin"), null, new PutOptions(), Ct);
        await using (begun.ConfigureAwait(false))
        {
            begun.Serialize().Should().Be("fake:a/big.bin", "the envelope only exists to feed a folder lease this adapter never takes");

            await leased.DeleteFolderIfEmptyAsync(P("a"), Ct).WaitAsync(HangGuard, Ct);
            fake.Log.Should().Contain("delete-list a", "an open session holds no folder on an atomic adapter");
        }

        // A row an earlier build persisted for this adapter, envelope and all: unwrapped, handed back verbatim.
        var persisted = LeasedAdapter.SessionState.Wrap(P("a/old.bin"), "fake:a/old.bin");
        var resumed = await leased.ResumeUploadAsync(persisted, Ct);
        await using (resumed.ConfigureAwait(false))
        {
            fake.Log.Should().Contain("resume fake:a/old.bin");
            resumed.Serialize().Should().Be("fake:a/old.bin");

            await leased.DeleteFolderIfEmptyAsync(P("a"), Ct).WaitAsync(HangGuard, Ct);
            fake.Log.Where(entry => entry == "delete-list a").Should().HaveCount(2);
        }
    }

    /// <summary>ADR-0032: between two requests of a multi-request upload no session object holds the folder,
    /// and on Drive, OneDrive and Dropbox the upload's temporary object does not exist until completion. So the
    /// folder lists as empty; the <c>uploads</c> table is what says an upload still means to land in it.</summary>
    [Fact]
    public async Task A_delete_between_two_requests_of_an_open_upload_leaves_the_folder()
    {
        var fake = new RecursiveFolderAdapter();
        var open = new FakeOpenUploads("a");
        var leased = new LeasedAdapter(fake, openUploads: open, partitionId: "p_1");

        // Request 1 began the session and let it go; nothing holds the folder now.
        var session = await leased.BeginUploadAsync(P("a/big.bin"), null, new PutOptions(), Ct);
        await session.DisposeAsync();

        await leased.DeleteFolderIfEmptyAsync(P("a"), Ct).WaitAsync(HangGuard, Ct);

        open.Asked.Should().Equal(("p_1", "a"));
        fake.Log.Should().NotContain(entry => entry.StartsWith("delete", StringComparison.Ordinal), "an open upload is still writing into /a");
        leased.FolderLeaseCount.Should().Be(0, "the exclusive lease is released when the probe says no");
    }

    [Fact]
    public async Task A_delete_with_no_open_upload_under_it_proceeds()
    {
        var fake = new RecursiveFolderAdapter();
        var open = new FakeOpenUploads("b");
        var leased = new LeasedAdapter(fake, openUploads: open, partitionId: "p_1");

        await leased.DeleteFolderIfEmptyAsync(P("a"), Ct).WaitAsync(HangGuard, Ct);

        open.Asked.Should().Equal(("p_1", "a"));
        fake.Log.Should().Equal("delete-list a", "delete-remove a");
    }

    [Fact]
    public async Task An_adapter_with_AtomicEmptyFolderDelete_never_asks()
    {
        var fake = new RecursiveFolderAdapter(AdapterCapabilities.AtomicEmptyFolderDelete);
        var open = new FakeOpenUploads("a");
        var leased = new LeasedAdapter(fake, openUploads: open, partitionId: "p_1");

        await leased.DeleteFolderIfEmptyAsync(P("a"), Ct).WaitAsync(HangGuard, Ct);

        open.Asked.Should().BeEmpty("a delete that cannot take content with it needs no probe");
        fake.Log.Should().Equal("delete-list a", "delete-remove a");
    }

    /// <summary>A real adapter's state is often JSON itself, quotes and escapes included. The envelope carries
    /// it as a string, so what comes back out must be exactly what went in.</summary>
    [Fact]
    public void An_envelope_around_a_JSON_adapter_state_round_trips_verbatim()
    {
        const string adapterState = """{"v":1,"uri":"https://x/y?a=\"b\""}""";

        var wrapped = LeasedAdapter.SessionState.Wrap(P("a/big.bin"), adapterState);
        var (target, unwrapped) = LeasedAdapter.SessionState.Unwrap(wrapped);

        target.Should().Be(P("a/big.bin"));
        unwrapped.Should().Be(adapterState);
        System.Text.Encoding.UTF8.GetBytes(unwrapped).Should().Equal(System.Text.Encoding.UTF8.GetBytes(adapterState));
    }

    /// <summary>An adapter's own state may be a two-property JSON object too. Only exactly the envelope's two
    /// names are the envelope; anything else is the adapter's and is handed back untouched.</summary>
    [Theory]
    [InlineData("""{"uri":"https://x/y","offset":"5"}""")]
    [InlineData("""{"folderLeaseTarget":"a/big.bin","state":"x"}""")]
    [InlineData("""{"target":"a/big.bin","adapterState":"x"}""")]
    public void A_JSON_adapter_state_that_is_not_the_envelope_is_passed_through(string adapterState)
    {
        var (target, unwrapped) = LeasedAdapter.SessionState.Unwrap(adapterState);

        target.Should().BeNull();
        unwrapped.Should().BeSameAs(adapterState);
    }

    [Fact]
    public async Task An_empty_folder_delete_of_the_root_never_reaches_the_adapter()
    {
        var fake = new RecursiveFolderAdapter();
        var leased = new LeasedAdapter(fake);

        await leased.DeleteFolderIfEmptyAsync(ProviderPath.Root, Ct).WaitAsync(HangGuard, Ct);

        fake.Log.Should().BeEmpty("the partition root is never deleted, and never a lease key (ADR-0024)");
        leased.FolderLeaseCount.Should().Be(0);
    }

    [Fact]
    public async Task A_delete_that_times_out_logs_it_at_debug()
    {
        var fake = new RecursiveFolderAdapter();
        var log = new CapturingLogger<LeasedAdapterFolderLeaseTests>();
        var leased = new LeasedAdapter(fake, folderDeleteWait: TimeSpan.FromMilliseconds(20), log: log, partitionName: "drive-1");

        var session = await leased.BeginUploadAsync(P("a/x.bin"), null, new PutOptions(), Ct);
        await using (session.ConfigureAwait(false))
        {
            await leased.DeleteFolderIfEmptyAsync(P("a"), Ct).WaitAsync(HangGuard, Ct);
        }

        log.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Debug && entry.Message.Contains("drive-1", StringComparison.Ordinal));
    }

    private static Task Write(LeasedAdapter leased, string operation, ProviderPath target) => operation switch
    {
        "put" => leased.PutAsync(target, Stream.Null, 0, new PutOptions(), Ct),
        "move" => leased.MoveAsync(new ProviderRef("elsewhere/source.txt"), target, Ct),
        "copy" => leased.CopyAsync(new ProviderRef("elsewhere/source.txt"), target, Ct),
        "ensure" => leased.EnsureFolderAsync(target, Ct),
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    /// <summary>Answers "yes" for <paramref name="openFolders"/> and anything under them, and records each
    /// question.</summary>
    private sealed class FakeOpenUploads(params string[] openFolders) : IOpenUploads
    {
        private readonly List<(string PartitionId, string Folder)> _asked = [];

        public IReadOnlyList<(string PartitionId, string Folder)> Asked
        {
            get
            {
                lock (_asked)
                {
                    return [.. _asked];
                }
            }
        }

        public Task<bool> AnyUnderAsync(string partitionId, ProviderPath folder, CancellationToken ct)
        {
            lock (_asked)
            {
                _asked.Add((partitionId, folder.Value));
            }

            return Task.FromResult(openFolders.Any(open =>
                string.Equals(open, folder.Value, StringComparison.Ordinal) ||
                open.StartsWith(folder.Value + "/", StringComparison.Ordinal)));
        }
    }

    /// <summary>A provider whose folder delete is recursive, like Drive, OneDrive and Dropbox: it lists the
    /// folder, parks on <see cref="HoldDeletes"/>' gate, and then — if the listing was empty — removes
    /// everything under the folder, including whatever arrived in between. Writes (put, move, copy, ensure)
    /// record themselves on entry and can be parked on <see cref="HoldWrites"/>' gate before they land.</summary>
    private sealed class RecursiveFolderAdapter(AdapterCapabilities capabilities = AdapterCapabilities.None) : IStorageAdapter
    {
        private readonly Lock _gate = new();
        private readonly HashSet<string> _entries = new(StringComparer.Ordinal);
        private readonly List<string> _log = [];
        private TaskCompletionSource _deleteGate = Completed();
        private TaskCompletionSource _writeGate = Completed();

        public TaskCompletionSource DeleteListedSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task DeleteListed => DeleteListedSource.Task;

        public TaskCompletionSource WriteStartedSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WriteStarted => WriteStartedSource.Task;

        public IReadOnlyList<string> Log
        {
            get
            {
                lock (_gate)
                {
                    return [.. _log];
                }
            }
        }

        public AdapterCapabilities Capabilities => capabilities;

        public void HoldDeletes() => _deleteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseDeletes() => _deleteGate.TrySetResult();

        public void HoldWrites() => _writeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseWrites() => _writeGate.TrySetResult();

        public bool Exists(string path)
        {
            lock (_gate)
            {
                return _entries.Contains(path);
            }
        }

        public async Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
        {
            bool empty;
            lock (_gate)
            {
                _log.Add($"delete-list {folder.Value}");
                empty = !_entries.Any(entry => IsUnder(entry, folder.Value));
            }

            DeleteListedSource.TrySetResult();
            await _deleteGate.Task.ConfigureAwait(false);

            lock (_gate)
            {
                if (empty)
                {
                    // Recursive, like the real thing: whatever landed since the listing goes too.
                    _entries.RemoveWhere(entry => IsUnder(entry, folder.Value));
                    _log.Add($"delete-remove {folder.Value}");
                }
                else
                {
                    _log.Add($"delete-skip {folder.Value}");
                }
            }
        }

        public async Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
        {
            await LandAsync("put", path).ConfigureAwait(false);
            return new PutResult(new ProviderRef(path.Value), length, null, null, null, null);
        }

        public async Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
        {
            await LandAsync("move", to).ConfigureAwait(false);
            return new TransferResult(new ProviderRef(to.Value));
        }

        public async Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
        {
            await LandAsync("copy", to).ConfigureAwait(false);
            return new TransferResult(new ProviderRef(to.Value));
        }

        public Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct) => LandAsync("ensure", folder);

        public Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct)
        {
            Record($"begin {path.Value}");
            return Task.FromResult<IUploadSession>(new Session(this, path.Value));
        }

        public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct)
        {
            Record($"resume {serializedState}");
            return Task.FromResult<IUploadSession>(new Session(this, serializedState["fake:".Length..]));
        }

        public Task DeleteAsync(ProviderRef @ref, CancellationToken ct) => throw new NotSupportedException();

        public Task<HealthResult> CheckHealthAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static TaskCompletionSource Completed()
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.SetResult();
            return source;
        }

        private static bool IsUnder(string entry, string folder) =>
            entry.StartsWith(folder + "/", StringComparison.Ordinal);

        private void Record(string entry)
        {
            lock (_gate)
            {
                _log.Add(entry);
            }
        }

        private void Add(string path)
        {
            lock (_gate)
            {
                _entries.Add(path);
            }
        }

        /// <summary>Records the write on entry (synchronously), then waits at the write gate, then lands it.</summary>
        private async Task LandAsync(string operation, ProviderPath target)
        {
            Record($"{operation} {target.Value}");
            WriteStartedSource.TrySetResult();
            await _writeGate.Task.ConfigureAwait(false);
            Add(target.Value);
        }

        private sealed class Session(RecursiveFolderAdapter owner, string path) : IUploadSession
        {
            public long BytesAccepted => 0;

            public int NextPartNumber => 1;

            public bool SupportsUnorderedParts => false;

            public Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct) =>
                throw new NotSupportedException();

            public Task RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct) => Task.CompletedTask;

            public Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct)
            {
                owner.Record($"complete {path}");
                owner.Add(path);
                return Task.FromResult(new PutResult(new ProviderRef(path), 0, null, null, null, null));
            }

            public Task AbortAsync(CancellationToken ct)
            {
                owner.Record($"abort {path}");
                return Task.CompletedTask;
            }

            public string Serialize() => $"fake:{path}";

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
