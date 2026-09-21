using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract;

/// <summary>Behaviour every <see cref="IStorageAdapter"/> must satisfy (DS §5, §14). Concrete
/// providers (LocalFs here; S3/Live later) subclass this and supply a fresh adapter per test plus a
/// way to read the raw bytes an adapter wrote, to prove the on-disk/provider layout mirrors the
/// virtual tree. Never assume <see cref="AdapterCapabilities.CaseSensitive"/> either way: it depends
/// on the host filesystem.</summary>
public abstract class StorageAdapterContractTests
{
    /// <summary>A fresh adapter instance, pointed at the shared per-class fixture root. Each test
    /// creates and disposes its own.</summary>
    protected abstract Task<IStorageAdapter> CreateAdapterAsync();

    /// <summary>Reads the raw bytes at <paramref name="path"/> straight from the provider (bypassing
    /// the adapter), or null if nothing is there. Used to prove mirror layout.</summary>
    protected abstract Task<byte[]?> ReadRawAsync(ProviderPath path);

    /// <summary>When non-null, the capacity the concrete adapter's fixture config sets, asserted by
    /// <see cref="GetQuotaAsync_returns_capacity_when_configured"/>.</summary>
    protected virtual long? ConfiguredCapacityBytes => null;

    /// <summary>Every test uses a distinct top-level segment so facts sharing one per-class fixture
    /// directory (see <see cref="AdapterFixture"/>) never collide.</summary>
    protected static ProviderPath UniquePath(string relative) =>
        ProviderPath.Parse($"t-{Guid.NewGuid():N}/{relative}");

    private static async Task<PutResult> PutTextAsync(IStorageAdapter adapter, ProviderPath path, string text, DateTimeOffset? mtime = null)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        using var stream = new MemoryStream(bytes);
        return await adapter.PutAsync(path, stream, bytes.Length, new PutOptions(Mtime: mtime), CancellationToken.None);
    }

    private static async Task<List<ObjectInfo>> CollectAsync(IAsyncEnumerable<ObjectInfo> source)
    {
        var list = new List<ObjectInfo>();
        await foreach (var item in source)
        {
            list.Add(item);
        }

        return list;
    }

    [Fact]
    public async Task Put_then_stat_returns_size_and_md5()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("file.txt");
        const string content = "hello world";

        var putResult = await PutTextAsync(adapter, path, content);

        putResult.Size.Should().Be(Encoding.UTF8.GetByteCount(content));
        putResult.Md5.Should().MatchRegex("^[0-9a-f]{32}$");

        var stat = await adapter.StatAsync(path, CancellationToken.None);
        stat.Should().NotBeNull();
        stat!.IsFolder.Should().BeFalse();
        stat.Size.Should().Be(putResult.Size);
    }

    [Fact]
    public async Task Put_creates_parent_folders()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("deep/nested/folder/file.txt");

        await PutTextAsync(adapter, path, "x");

        var parentStat = await adapter.StatAsync(path.Parent, CancellationToken.None);
        parentStat.Should().NotBeNull();
        parentStat!.IsFolder.Should().BeTrue();
    }

    [Fact]
    public async Task Put_same_path_twice_overwrites()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("overwrite.txt");

        await PutTextAsync(adapter, path, "first content, longer than the second");
        var second = await PutTextAsync(adapter, path, "second");

        var stat = await adapter.StatAsync(path, CancellationToken.None);
        stat!.Size.Should().Be(second.Size);

        var raw = await ReadRawAsync(path);
        raw.Should().NotBeNull();
        Encoding.UTF8.GetString(raw!).Should().Be("second");
    }

    [Fact]
    public async Task Stat_missing_returns_null()
    {
        await using var adapter = await CreateAdapterAsync();

        var stat = await adapter.StatAsync(UniquePath("nope.txt"), CancellationToken.None);

        stat.Should().BeNull();
    }

    [Fact]
    public async Task List_non_recursive_returns_sorted_folders_and_files()
    {
        await using var adapter = await CreateAdapterAsync();
        var root = UniquePath("listing");
        await PutTextAsync(adapter, root.Combine("b.txt"), "b");
        await PutTextAsync(adapter, root.Combine("a.txt"), "a");
        await adapter.EnsureFolderAsync(root.Combine("zzz"), CancellationToken.None);
        await adapter.EnsureFolderAsync(root.Combine("mid"), CancellationToken.None);

        var entries = await CollectAsync(adapter.ListAsync(root, recursive: false, CancellationToken.None));
        var names = entries.Select(e => e.Path.Name).ToList();

        names.Should().Equal(names.OrderBy(n => n, StringComparer.Ordinal));
        names.Should().Contain(["a.txt", "b.txt", "mid", "zzz"]);
        entries.Single(e => e.Path.Name == "mid").IsFolder.Should().BeTrue();
        entries.Single(e => e.Path.Name == "a.txt").IsFolder.Should().BeFalse();
    }

    [Fact]
    public async Task List_recursive_returns_all_files_with_full_provider_paths()
    {
        await using var adapter = await CreateAdapterAsync();
        var root = UniquePath("listing-recursive");
        await PutTextAsync(adapter, root.Combine("top.txt"), "t");
        await PutTextAsync(adapter, root.Combine("sub").Combine("nested.txt"), "n");

        var entries = await CollectAsync(adapter.ListAsync(root, recursive: true, CancellationToken.None));
        var filePaths = entries.Where(e => !e.IsFolder).Select(e => e.Path.Value).ToList();

        filePaths.Should().Contain(root.Combine("top.txt").Value);
        filePaths.Should().Contain(root.Combine("sub").Combine("nested.txt").Value);
    }

    [Theory]
    [InlineData("café.txt")] // NFC precomposed 'é'
    [InlineData("文件.txt")] // CJK
    [InlineData("😀.txt")] // emoji (surrogate pair, U+1F600)
    public async Task Unicode_names_round_trip(string name)
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath(name);

        await PutTextAsync(adapter, path, "content");

        var stat = await adapter.StatAsync(path, CancellationToken.None);
        stat.Should().NotBeNull();

        var entries = await CollectAsync(adapter.ListAsync(path.Parent, recursive: false, CancellationToken.None));
        entries.Select(e => e.Path.Name).Should().Contain(name);
    }

    [Fact]
    public async Task OpenReadAsync_reads_full_content()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("range-full.txt");
        const string content = "abcdefghijklmnopqrstuvwxyz";
        var put = await PutTextAsync(adapter, path, content);

        await using var stream = await adapter.OpenReadAsync(put.Ref, null, CancellationToken.None);
        using var reader = new StreamReader(stream);

        (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be(content);
    }

    [Fact]
    public async Task OpenReadAsync_supports_byte_ranges()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("range-partial.txt");
        const string content = "abcdefghijklmnopqrstuvwxyz";
        var put = await PutTextAsync(adapter, path, content);

        // "0-9" style range.
        await using (var stream = await adapter.OpenReadAsync(put.Ref, new ByteRange(0, 9), CancellationToken.None))
        using (var reader = new StreamReader(stream))
        {
            (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be("abcdefghij");
        }

        // "10-" style range (End null = to end of object; adapters never see suffix ranges like
        // "-5" — Core converts those to a Start/End pair before calling the adapter).
        await using (var stream = await adapter.OpenReadAsync(put.Ref, new ByteRange(10, null), CancellationToken.None))
        using (var reader = new StreamReader(stream))
        {
            (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be("klmnopqrstuvwxyz");
        }
    }

    [Fact]
    public async Task OpenReadAsync_on_missing_ref_throws_StorageNotFoundException()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("gone.txt");
        var put = await PutTextAsync(adapter, path, "gone");
        await adapter.DeleteAsync(put.Ref, CancellationToken.None);

        var act = async () => await adapter.OpenReadAsync(put.Ref, null, CancellationToken.None);

        await act.Should().ThrowAsync<StorageNotFoundException>();
    }

    [Fact]
    public async Task Move_renames_and_old_path_is_gone()
    {
        await using var adapter = await CreateAdapterAsync();
        var from = UniquePath("move-src.txt");
        var to = UniquePath("move-dst.txt");
        var put = await PutTextAsync(adapter, from, "move me");

        var newRef = await adapter.MoveAsync(put.Ref, to, CancellationToken.None);

        newRef.Should().NotBeNull();
        (await adapter.StatAsync(from, CancellationToken.None)).Should().BeNull();
        (await adapter.StatAsync(to, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task MoveAsync_onto_existing_object_overwrites()
    {
        await using var adapter = await CreateAdapterAsync();
        var from = UniquePath("move-over-src.txt");
        var to = UniquePath("move-over-dst.txt");
        var put = await PutTextAsync(adapter, from, "new content");
        await PutTextAsync(adapter, to, "old content, will be replaced");

        await adapter.MoveAsync(put.Ref, to, CancellationToken.None);

        var raw = await ReadRawAsync(to);
        raw.Should().NotBeNull();
        Encoding.UTF8.GetString(raw!).Should().Be("new content");
        (await adapter.StatAsync(from, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Copy_keeps_source()
    {
        await using var adapter = await CreateAdapterAsync();
        var from = UniquePath("copy-src.txt");
        var to = UniquePath("copy-dst.txt");
        var put = await PutTextAsync(adapter, from, "copy me");

        await adapter.CopyAsync(put.Ref, to, CancellationToken.None);

        (await adapter.StatAsync(from, CancellationToken.None)).Should().NotBeNull();
        (await adapter.StatAsync(to, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Delete_is_idempotent_and_stat_becomes_null()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("delete-me.txt");
        var put = await PutTextAsync(adapter, path, "bye");

        await adapter.DeleteAsync(put.Ref, CancellationToken.None);
        (await adapter.StatAsync(path, CancellationToken.None)).Should().BeNull();

        var act = async () => await adapter.DeleteAsync(put.Ref, CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task EnsureFolderAsync_is_idempotent_under_concurrency()
    {
        await using var adapter = await CreateAdapterAsync();
        var folder = UniquePath("concurrent-folder");

        var act = async () => await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => adapter.EnsureFolderAsync(folder, CancellationToken.None)));

        await act.Should().NotThrowAsync();

        var stat = await adapter.StatAsync(folder, CancellationToken.None);
        stat.Should().NotBeNull();
        stat!.IsFolder.Should().BeTrue();
    }

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_removes_empty_leaves_non_empty()
    {
        await using var adapter = await CreateAdapterAsync();
        var emptyFolder = UniquePath("empty-folder");
        var fullFolder = UniquePath("full-folder");
        await adapter.EnsureFolderAsync(emptyFolder, CancellationToken.None);
        await PutTextAsync(adapter, fullFolder.Combine("file.txt"), "x");

        await adapter.DeleteFolderIfEmptyAsync(emptyFolder, CancellationToken.None);
        await adapter.DeleteFolderIfEmptyAsync(fullFolder, CancellationToken.None);

        (await adapter.StatAsync(emptyFolder, CancellationToken.None)).Should().BeNull();
        (await adapter.StatAsync(fullFolder, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_missing_folder_does_not_throw()
    {
        await using var adapter = await CreateAdapterAsync();

        var act = async () => await adapter.DeleteFolderIfEmptyAsync(UniquePath("never-existed"), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    /// <summary>DS §5: on an adapter that does NOT report <see cref="AdapterCapabilities.CaseSensitive"/>,
    /// <c>StatAsync</c> of a path spelled differently in case from what was written still finds the object —
    /// that is what "case-insensitive" means to the provider — and reports it back under the STORED spelling,
    /// not the one asked for. This is the fact <c>UploadPreparer</c>'s case-only-sibling guard (DS §7.5) relies
    /// on to work at all: without it, the guard could never tell a same-named overwrite from a colliding
    /// sibling. Skipped for an adapter that sets the flag, where the two spellings are simply two different
    /// objects (or one of them doesn't exist).</summary>
    [Fact]
    public async Task StatAsync_of_a_differently_cased_path_reports_the_stored_spelling_when_case_insensitive()
    {
        await using var adapter = await CreateAdapterAsync();
        if (adapter.Capabilities.HasFlag(AdapterCapabilities.CaseSensitive))
        {
            Assert.Skip("this adapter is case-sensitive: differently-cased paths never collide, so there is no stored spelling to reconcile");
        }

        var path = UniquePath("Casing").Combine("Report.TXT");
        await PutTextAsync(adapter, path, "case me");

        var requested = path.Parent.Combine("report.txt");
        var stat = await adapter.StatAsync(requested, CancellationToken.None);

        stat.Should().NotBeNull("a case-insensitive provider matches the object regardless of the case asked for");
        stat!.Path.Name.Should().Be("Report.TXT", "DS §5: the provider's own spelling, not the one requested");
    }

    [Fact]
    public async Task Capabilities_include_RangeRead()
    {
        await using var adapter = await CreateAdapterAsync();

        adapter.Capabilities.Should().HaveFlag(AdapterCapabilities.RangeRead);
    }

    [Fact]
    public async Task GetQuotaAsync_returns_capacity_when_configured()
    {
        if (ConfiguredCapacityBytes is null)
        {
            return; // this concrete adapter's fixture config doesn't set a fixed capacity
        }

        await using var adapter = await CreateAdapterAsync();

        var quota = await adapter.GetQuotaAsync(CancellationToken.None);

        quota.CapacityBytes.Should().Be(ConfiguredCapacityBytes);
    }

    [Fact]
    public async Task Put_writes_mirrored_provider_layout()
    {
        await using var adapter = await CreateAdapterAsync();
        // Deliberately not using UniquePath: this proves the literal mirror layout from the brief
        // ("a/b.txt"); safe because no other test in this suite writes that exact path.
        var path = ProviderPath.Parse("a/b.txt");

        await PutTextAsync(adapter, path, "layout");

        var raw = await ReadRawAsync(path);
        raw.Should().NotBeNull();
        Encoding.UTF8.GetString(raw!).Should().Be("layout");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    public async Task ResumeUploadAsync_with_corrupt_state_throws_StorageException(string corruptState)
    {
        await using var adapter = await CreateAdapterAsync();

        var act = async () => await adapter.ResumeUploadAsync(corruptState, CancellationToken.None);

        await act.Should().ThrowAsync<StorageException>();
    }

    [Fact]
    public async Task PutAsync_propagates_content_stream_faults_and_leaves_no_file_behind()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("throwing-source.txt");

        var act = async () => await adapter.PutAsync(path, new ThrowingStream(), 10, new PutOptions(), CancellationToken.None);

        // The adapter must let the caller's own exception type through unchanged, not relabel it as
        // a localfs StorageException (or worse, StorageQuotaExceededException on an HResult collision).
        await act.Should().ThrowAsync<ThrowingStreamException>();
        (await ReadRawAsync(path)).Should().BeNull();
    }

    [Fact]
    public async Task PutAsync_reads_the_content_stream_to_end_of_stream()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("eof.txt");
        var bytes = Encoding.UTF8.GetBytes("read me to the end");
        var content = new EofRecordingStream(bytes);

        await adapter.PutAsync(path, content, bytes.Length, new PutOptions(), CancellationToken.None);

        // Core's HashingStream finalises the blob hash on the zero-length read; an adapter that stops at
        // `length` would leave every uploaded blob unhashed.
        content.ReadToEof.Should().BeTrue();
    }

    [Fact]
    public async Task PutAsync_that_reports_a_provider_hash_also_reports_its_kind()
    {
        await using var adapter = await CreateAdapterAsync();

        var putResult = await PutTextAsync(adapter, UniquePath("hash-kind.txt"), "hash me");

        // ADR-0016: Core stores the kind verbatim, so a hash without a kind is unusable to the scrub.
        if (putResult.ProviderHash is not null)
        {
            putResult.ProviderHashKind.Should().NotBeNull();
        }
        else
        {
            putResult.ProviderHashKind.Should().BeNull();
        }
    }

    [Fact]
    public async Task BeginUploadAsync_starts_at_part_one_and_AbortAsync_removes_temp_file()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("upload-temp.txt");

        await using var session = await adapter.BeginUploadAsync(path, 5, new PutOptions(), CancellationToken.None);
        session.NextPartNumber.Should().Be(1);

        await session.AbortAsync(CancellationToken.None);

        var raw = await ReadRawAsync(path);
        raw.Should().BeNull();
    }

    /// <summary>Odd sizes (not multiples of the MD5 block size) so a real block-boundary split lands
    /// mid-block across the resume, not conveniently at a boundary.</summary>
    private static readonly byte[][] ResumableParts =
    [
        Encoding.UTF8.GetBytes("part-one, an odd length"),
        Encoding.UTF8.GetBytes("the second part is a little longer than the first one"),
        Encoding.UTF8.GetBytes("3rd!"),
        Encoding.UTF8.GetBytes("the fourth and final part, written after resume"),
    ];

    /// <summary>Providers that reject small non-final multipart parts (S3: 5 MiB) override this; the resumable round-trip
    /// pads parts 1–3 to at least this size. 0 = no padding.</summary>
    protected virtual int MinNonFinalPartSize => 0;

    /// <summary><see cref="ResumableParts"/> grown to whatever the provider's minimum non-final part size demands.
    /// The odd tail is kept at the end of every padded part, so the block-boundary property above survives.</summary>
    protected byte[][] ResumablePartsForProvider() => MinNonFinalPartSize == 0
        ? ResumableParts
        : [.. ResumableParts.Select((p, i) => i < 3 ? Pad(p, MinNonFinalPartSize) : p)];

    private static byte[] Pad(byte[] tail, int min)
    {
        var filler = new byte[min];
        for (var i = 0; i < min; i++)
        {
            filler[i] = (byte)((i * 31) + 7);
        }

        return [.. filler, .. tail];
    }

    [Fact]
    public async Task Resumable_upload_round_trips_through_serialize_and_resume_with_correct_md5_and_size()
    {
        var parts = ResumablePartsForProvider();
        var path = UniquePath("resumable.bin");
        var totalLength = parts.Sum(p => (long)p.Length);
        string serialized;

        await using (var adapter = await CreateAdapterAsync())
        {
            var session = await adapter.BeginUploadAsync(path, totalLength, new PutOptions(), CancellationToken.None);
            for (var i = 0; i < 3; i++)
            {
                using var content = new MemoryStream(parts[i]);
                await session.WritePartAsync(i + 1, content, parts[i].Length, CancellationToken.None);
            }

            serialized = session.Serialize();
            await session.DisposeAsync();
        }

        await using var resumedAdapter = await CreateAdapterAsync();
        await using var resumedSession = await resumedAdapter.ResumeUploadAsync(serialized, CancellationToken.None);
        resumedSession.NextPartNumber.Should().Be(4);

        using (var content = new MemoryStream(parts[3]))
        {
            await resumedSession.WritePartAsync(4, content, parts[3].Length, CancellationToken.None);
        }

        var result = await resumedSession.CompleteAsync(new CompleteOptions(), CancellationToken.None);

        var expectedMd5 = Convert.ToHexStringLower(MD5.HashData(parts.SelectMany(p => p).ToArray()));
        result.Md5.Should().Be(expectedMd5);
        result.Size.Should().Be(totalLength);

        var stat = await resumedAdapter.StatAsync(path, CancellationToken.None);
        stat.Should().NotBeNull();
        stat!.Size.Should().Be(totalLength);
    }

    /// <summary>ADR-0017's crash window, at the adapter level: the provider holds one part more than the
    /// serialised state records. Resuming must survive that, and <see cref="IUploadSession.RewindAsync"/>
    /// must discard the unrecorded part so the same part number can be re-sent with different bytes — really
    /// discard them, which is why the re-sent part here is SHORTER than the one it replaces.</summary>
    [Fact]
    public async Task RewindAsync_to_an_earlier_part_boundary_drops_the_trailing_part()
    {
        var parts = ResumablePartsForProvider();
        var path = UniquePath("rewind.bin");
        await using var adapter = await CreateAdapterAsync();
        var session = await adapter.BeginUploadAsync(path, parts.Sum(p => (long)p.Length), new PutOptions(), CancellationToken.None);
        for (var i = 0; i < 2; i++)
        {
            using var c = new MemoryStream(parts[i]);
            await session.WritePartAsync(i + 1, c, parts[i].Length, CancellationToken.None);
        }

        var recorded = parts[0].Length + parts[1].Length;
        var serialized = session.Serialize();                       // index position: 2 parts

        // The unrecorded part is deliberately the LONGER of the two candidates, and the part re-sent after
        // the rewind is the shorter one: only a rewind that really shrinks the object — rather than one that
        // merely moves a write cursor and lets the resend overwrite in place — can produce the expected
        // bytes, because the resend is too short to cover what the discarded part left behind.
        using (var c = new MemoryStream(parts[3]))
        {
            await session.WritePartAsync(3, c, parts[3].Length, CancellationToken.None);   // "unrecorded" part
        }

        await session.DisposeAsync();

        var rewound = await adapter.ResumeUploadAsync(serialized, CancellationToken.None);
        await rewound.RewindAsync(recorded, 3, CancellationToken.None);
        rewound.BytesAccepted.Should().Be(recorded);
        rewound.NextPartNumber.Should().Be(3);

        // Released so the raw read below can observe the object: a session may hold the provider handle
        // exclusively (LocalFs does).
        await rewound.DisposeAsync();

        // What the provider still holds must be exactly the recorded prefix — the rewind has to discard the
        // trailing bytes, not just rewind a write position. Providers whose in-progress multipart object is
        // not readable at the path yet (S3) return null and are covered by the resend below instead.
        var afterRewind = await ReadRawAsync(path);
        if (afterRewind is not null)
        {
            afterRewind.Length.Should().Be(recorded, "the rewind must shrink the object, not just move a cursor");
        }

        // Resuming the same recorded state again puts the session back where the rewind left it, and the
        // second rewind is the idempotent no-op case (the provider already holds exactly that many bytes).
        await using var resumed = await adapter.ResumeUploadAsync(serialized, CancellationToken.None);
        await resumed.RewindAsync(recorded, 3, CancellationToken.None);
        using (var c = new MemoryStream(parts[2]))
        {
            await resumed.WritePartAsync(3, c, parts[2].Length, CancellationToken.None);
        }

        var result = await resumed.CompleteAsync(new CompleteOptions(), CancellationToken.None);

        var expected = parts[0].Concat(parts[1]).Concat(parts[2]).ToArray();
        result.Size.Should().Be(expected.Length);
        result.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(expected)));
        (await ReadRawAsync(path)).Should().Equal(expected);
    }

    [Fact]
    public async Task RewindAsync_beyond_what_the_provider_holds_throws_StorageException()
    {
        var parts = ResumablePartsForProvider();
        var path = UniquePath("rewind-short.bin");
        await using var adapter = await CreateAdapterAsync();
        var session = await adapter.BeginUploadAsync(path, parts.Sum(p => (long)p.Length), new PutOptions(), CancellationToken.None);
        using (var c = new MemoryStream(parts[0]))
        {
            await session.WritePartAsync(1, c, parts[0].Length, CancellationToken.None);
        }

        var serialized = session.Serialize();
        await session.DisposeAsync();
        await using var resumed = await adapter.ResumeUploadAsync(serialized, CancellationToken.None);
        var act = async () => await resumed.RewindAsync(parts[0].Length + 1, 2, CancellationToken.None);

        await act.Should().ThrowAsync<StorageException>();
    }

    [Fact]
    public async Task AbortAsync_after_writing_parts_removes_the_object()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("resumable-abort.bin");

        var session = await adapter.BeginUploadAsync(path, ResumableParts[0].Length + ResumableParts[1].Length, new PutOptions(), CancellationToken.None);
        using (var content = new MemoryStream(ResumableParts[0]))
        {
            await session.WritePartAsync(1, content, ResumableParts[0].Length, CancellationToken.None);
        }

        await session.AbortAsync(CancellationToken.None);

        (await ReadRawAsync(path)).Should().BeNull();
    }

    [Fact]
    public async Task ResumeUploadAsync_with_tampered_bytes_value_throws_StorageException()
    {
        var parts = ResumablePartsForProvider();
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("resumable-tampered.bin");

        var session = await adapter.BeginUploadAsync(path, parts[0].Length, new PutOptions(), CancellationToken.None);
        using (var content = new MemoryStream(parts[0]))
        {
            await session.WritePartAsync(1, content, parts[0].Length, CancellationToken.None);
        }

        var serialized = session.Serialize();
        await session.DisposeAsync();

        var tampered = serialized.Replace(
            $"\"bytes\":{parts[0].Length}",
            $"\"bytes\":{parts[0].Length + 1}",
            StringComparison.Ordinal);
        tampered.Should().NotBe(serialized, "the test fixture must actually change the bytes field");

        await using var resumedAdapter = await CreateAdapterAsync();
        var act = async () => await resumedAdapter.ResumeUploadAsync(tampered, CancellationToken.None);

        await act.Should().ThrowAsync<StorageException>();
    }

    [Fact]
    public async Task WritePartAsync_out_of_order_throws_StorageException()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("resumable-out-of-order.bin");

        await using var session = await adapter.BeginUploadAsync(path, ResumableParts[0].Length + ResumableParts[1].Length, new PutOptions(), CancellationToken.None);
        using var content = new MemoryStream(ResumableParts[1]);

        var act = async () => await session.WritePartAsync(2, content, ResumableParts[1].Length, CancellationToken.None);

        await act.Should().ThrowAsync<StorageException>();
    }

    [Fact]
    public async Task WritePartAsync_with_a_short_content_stream_throws_and_the_session_is_retryable()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("resumable-short-part.bin");
        var declaredLength = ResumableParts[0].Length + 5; // longer than what the stream actually holds

        await using var session = await adapter.BeginUploadAsync(path, declaredLength, new PutOptions(), CancellationToken.None);

        using (var shortContent = new MemoryStream(ResumableParts[0]))
        {
            var act = async () => await session.WritePartAsync(1, shortContent, declaredLength, CancellationToken.None);
            await act.Should().ThrowAsync<StorageException>();
        }

        // Retry the same part number with the correct length: the session must still be usable, and
        // the rolled-back MD5 state must yield the correct digest.
        using (var retryContent = new MemoryStream(ResumableParts[0]))
        {
            await session.WritePartAsync(1, retryContent, ResumableParts[0].Length, CancellationToken.None);
        }

        var result = await session.CompleteAsync(new CompleteOptions(), CancellationToken.None);

        result.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(ResumableParts[0])));
        result.Size.Should().Be(ResumableParts[0].Length);
    }

    [Fact]
    public async Task WritePartAsync_content_stream_fault_propagates_unchanged_and_the_session_is_retryable()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("resumable-throwing-part.bin");

        await using var session = await adapter.BeginUploadAsync(path, ResumableParts[0].Length, new PutOptions(), CancellationToken.None);

        var act = async () => await session.WritePartAsync(1, new ThrowingStream(), ResumableParts[0].Length, CancellationToken.None);
        await act.Should().ThrowAsync<ThrowingStreamException>();

        using var retryContent = new MemoryStream(ResumableParts[0]);
        await session.WritePartAsync(1, retryContent, ResumableParts[0].Length, CancellationToken.None);

        var result = await session.CompleteAsync(new CompleteOptions(), CancellationToken.None);

        result.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(ResumableParts[0])));
        result.Size.Should().Be(ResumableParts[0].Length);
    }
}
