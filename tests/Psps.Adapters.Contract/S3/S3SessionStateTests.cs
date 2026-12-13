using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using NSubstitute;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.S3;

/// <summary>The multipart session's own bookkeeping (DS §6.2, §7.2, ADR-0017) against a fake
/// <see cref="IAmazonS3"/>: what the serialised state has to agree with before a resume is allowed, what
/// <see cref="IUploadSession.RewindAsync"/> discards, and what <c>CompleteMultipartUpload</c> is sent.
///
/// <para>The fake behaves like S3 where it matters: it reads every part body it is given and answers with
/// that part's real MD5 as the ETag, and it derives the completed object's composite ETag from the part
/// ETags it was actually sent — so the session's own ETag checks are being exercised, not bypassed.</para></summary>
public sealed class S3SessionStateTests
{
    private static readonly ProviderPath Path = ProviderPath.Parse("dir/big.bin");

    /// <summary>Real S3 limits scaled down so a part can be 64 bytes instead of 5 MiB.</summary>
    private static readonly S3Limits SmallLimits = new(SingleRequestMax: 1L << 30, InternalPartSize: 1L << 20, CopyPartSize: 1L << 20, MinPartSize: 8);

    private static readonly S3ResilienceOptions NoResilience =
        new(MaxAttempts: 1, TimeSpan.Zero, TimeSpan.Zero, ConcurrencyLimit: 16, BreakerFailures: 1000, S3ErrorMappingTests.MinBreakDuration);

    [Fact]
    public async Task Serialized_state_round_trips_through_ResumeUploadAsync()
    {
        var fake = new FakeS3();
        await using var adapter = Adapter(fake);
        var parts = Payloads(64, 64);

        var session = await adapter.BeginUploadAsync(Path, totalLength: null, new PutOptions("text/plain"), CancellationToken.None);
        await WriteAsync(session, parts);
        var serialized = session.Serialize();
        await session.DisposeAsync();

        await using var resumed = await adapter.ResumeUploadAsync(serialized, CancellationToken.None);

        resumed.BytesAccepted.Should().Be(128);
        resumed.NextPartNumber.Should().Be(3);
        resumed.Serialize().Should().Be(serialized, "key, upload id, parts, running MD5 and content type all survive");
        await fake.Client.Received(1).ListPartsAsync(Arg.Any<ListPartsRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The point of carrying the MD5 state in the JSON: a resumed session finishes with the digest
    /// of the whole object without ever re-reading the parts it did not send.</summary>
    [Fact]
    public async Task A_resumed_session_finishes_with_the_digest_of_the_whole_object()
    {
        var fake = new FakeS3();
        await using var adapter = Adapter(fake);
        var parts = Payloads(64, 64, 48);

        var session = await adapter.BeginUploadAsync(Path, totalLength: null, new PutOptions(), CancellationToken.None);
        await WriteAsync(session, parts[..2]);
        var serialized = session.Serialize();
        await session.DisposeAsync();

        await using var resumed = await adapter.ResumeUploadAsync(serialized, CancellationToken.None);
        using (var content = new MemoryStream(parts[2]))
        {
            await resumed.WritePartAsync(3, content, parts[2].Length, CancellationToken.None);
        }

        var result = await resumed.CompleteAsync(new CompleteOptions(), CancellationToken.None);

        result.Size.Should().Be(176);
        result.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData([.. parts.SelectMany(p => p)])));
        result.ProviderHashKind.Should().Be("composite-etag");
    }

    [Fact]
    public async Task Resume_rejects_a_state_whose_part_sizes_do_not_add_up()
    {
        var serialized = await SerializedStateAsync(64, 64);
        var tampered = serialized.Replace("\"bytes\":128", "\"bytes\":129", StringComparison.Ordinal);

        await AssertResumeThrowsAsync<StorageException>(tampered, exactType: true);
    }

    [Fact]
    public async Task Resume_rejects_a_state_whose_next_part_does_not_follow_the_parts()
    {
        var serialized = await SerializedStateAsync(64, 64);
        var tampered = serialized.Replace("\"nextPart\":3", "\"nextPart\":4", StringComparison.Ordinal);

        await AssertResumeThrowsAsync<StorageException>(tampered, exactType: true);
    }

    [Fact]
    public async Task Resume_rejects_a_state_from_a_future_version()
    {
        var serialized = await SerializedStateAsync(64, 64);
        var tampered = serialized.Replace("\"v\":1", "\"v\":2", StringComparison.Ordinal);

        await AssertResumeThrowsAsync<StorageException>(tampered, exactType: true);
    }

    /// <summary>A gone upload id is not corruption — Core abandons the session rather than failing the
    /// caller — so it has to arrive as <see cref="StorageNotFoundException"/> and nothing else.</summary>
    [Fact]
    public async Task Resume_of_an_upload_the_provider_has_forgotten_throws_StorageNotFoundException()
    {
        var serialized = await SerializedStateAsync(64, 64);
        var fake = new FakeS3 { ListPartsFailure = S3ErrorMappingTests.S3Failure("NoSuchUpload", 404) };
        await using var adapter = Adapter(fake);

        var act = async () => await adapter.ResumeUploadAsync(serialized, CancellationToken.None);

        await act.Should().ThrowAsync<StorageNotFoundException>();
    }

    /// <summary>ADR-0017's crash window: the provider holds a part the index never recorded. Rewinding to
    /// the recorded boundary must really discard it — the re-sent part 3 here is a different length, and the
    /// completed object has to be the one built from the re-sent bytes.</summary>
    [Fact]
    public async Task RewindAsync_to_a_recorded_part_boundary_drops_the_trailing_parts()
    {
        var fake = new FakeS3();
        await using var adapter = Adapter(fake);
        var parts = Payloads(64, 64, 64);
        var replacement = Payloads(32)[0];

        await using var session = await adapter.BeginUploadAsync(Path, totalLength: null, new PutOptions(), CancellationToken.None);
        await WriteAsync(session, parts);

        await session.RewindAsync(128, 3, CancellationToken.None);

        session.BytesAccepted.Should().Be(128);
        session.NextPartNumber.Should().Be(3);

        using (var content = new MemoryStream(replacement))
        {
            await session.WritePartAsync(3, content, replacement.Length, CancellationToken.None);
        }

        var result = await session.CompleteAsync(new CompleteOptions(), CancellationToken.None);

        result.Size.Should().Be(160);
        result.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData([.. parts[0], .. parts[1], .. replacement])));
        fake.Completions.Should().ContainSingle();
        fake.Completions[0].PartETags.Should().HaveCount(3);
        fake.Completions[0].PartETags[2].ETag.Should().Be(Convert.ToHexStringLower(MD5.HashData(replacement)));
    }

    /// <summary>The deliberate narrowing on a resumed session, pinned so nobody widens it by accident: the
    /// state JSON carries exactly one MD5 export — the one at <c>bytes</c> — so a resumed session can only
    /// rewind to that position, even though an earlier boundary is a perfectly good prefix-sum of its
    /// <c>parts</c>. Unreachable in practice: Core writes <c>provider_session_json</c>,
    /// <c>bytes_received</c> and <c>next_part</c> in one transaction and rewinds to exactly the serialised
    /// position, which is the no-op the second half of this test covers. Serialising an MD5 export per part
    /// would cost ~120 bytes per part on every session row to reach a case S3 cannot produce.</summary>
    [Fact]
    public async Task A_resumed_session_can_only_rewind_to_its_serialised_position()
    {
        var fake = new FakeS3();
        await using var adapter = Adapter(fake);
        var parts = Payloads(64, 64, 64);

        var live = await adapter.BeginUploadAsync(Path, totalLength: null, new PutOptions(), CancellationToken.None);
        await WriteAsync(live, parts);
        var serialized = live.Serialize();
        await live.DisposeAsync();

        await using var resumed = await adapter.ResumeUploadAsync(serialized, CancellationToken.None);

        var earlier = async () => await resumed.RewindAsync(128, 3, CancellationToken.None);

        var thrown = (await earlier.Should().ThrowAsync<StorageException>()).Which;
        thrown.GetType().Should().Be(typeof(StorageException));
        thrown.Message.Should().Contain("resumed upload can only rewind to its serialised position");
        thrown.Message.Should().Contain("192");

        // The position Core actually asks for is the serialised one, and there the rewind is a no-op.
        await resumed.RewindAsync(resumed.BytesAccepted, resumed.NextPartNumber, CancellationToken.None);

        resumed.BytesAccepted.Should().Be(192);
        resumed.NextPartNumber.Should().Be(4);
        resumed.Serialize().Should().Be(serialized);
    }

    [Fact]
    public async Task RewindAsync_to_a_position_that_is_not_a_part_boundary_throws()
    {
        var fake = new FakeS3();
        await using var adapter = Adapter(fake);

        await using var session = await adapter.BeginUploadAsync(Path, totalLength: null, new PutOptions(), CancellationToken.None);
        await WriteAsync(session, Payloads(64, 64));

        var act = async () => await session.RewindAsync(100, 2, CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.GetType().Should().Be(typeof(StorageException));
    }

    [Fact]
    public async Task CompleteAsync_sends_the_part_ETags_in_part_order()
    {
        var fake = new FakeS3();
        await using var adapter = Adapter(fake);
        var parts = Payloads(64, 48, 32);

        await using var session = await adapter.BeginUploadAsync(Path, totalLength: null, new PutOptions(), CancellationToken.None);
        await WriteAsync(session, parts);

        var result = await session.CompleteAsync(new CompleteOptions(), CancellationToken.None);

        fake.Completions.Should().ContainSingle();
        var sent = fake.Completions[0];
        sent.UploadId.Should().Be(FakeS3.UploadId);
        sent.PartETags.Select(p => p.PartNumber).Should().Equal(1, 2, 3);
        sent.PartETags.Select(p => p.ETag).Should().Equal(parts.Select(p => Convert.ToHexStringLower(MD5.HashData(p))));

        result.ProviderHash.Should().Be(CompositeETag.Compute([.. parts.Select(MD5.HashData)]));
        result.ProviderHashKind.Should().Be("composite-etag");
    }

    [Fact]
    public async Task CompleteAsync_rejects_a_composite_ETag_that_does_not_match_the_parts()
    {
        var fake = new FakeS3 { CompositeETagOverride = "\"ffffffffffffffffffffffffffffffff-9\"" };
        await using var adapter = Adapter(fake);

        await using var session = await adapter.BeginUploadAsync(Path, totalLength: null, new PutOptions(), CancellationToken.None);
        await WriteAsync(session, Payloads(64, 64));

        var act = async () => await session.CompleteAsync(new CompleteOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("ETag");
    }

    /// <summary>Aborting is idempotent: an upload the provider has already dropped is not an error, or a
    /// failed upload could never be cleaned up.</summary>
    [Fact]
    public async Task AbortAsync_swallows_NoSuchUpload()
    {
        var fake = new FakeS3 { AbortFailure = S3ErrorMappingTests.S3Failure("NoSuchUpload", 404) };
        await using var adapter = Adapter(fake);

        await using var session = await adapter.BeginUploadAsync(Path, totalLength: null, new PutOptions(), CancellationToken.None);
        await WriteAsync(session, Payloads(64));

        var act = async () => await session.AbortAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    /// <summary>An abort that did not reach the provider must not be remembered as done: the multipart
    /// upload would stay open (billed, holding its parts) while every retry returned silently.</summary>
    [Fact]
    public async Task A_failed_abort_leaves_the_session_abortable()
    {
        var fake = new FakeS3 { AbortFailure = S3ErrorMappingTests.S3Failure("SlowDown", 503) };
        await using var adapter = Adapter(fake);

        await using var session = await adapter.BeginUploadAsync(Path, totalLength: null, new PutOptions(), CancellationToken.None);
        await WriteAsync(session, Payloads(64));

        var failing = async () => await session.AbortAsync(CancellationToken.None);
        await failing.Should().ThrowAsync<StorageRateLimitedException>();

        fake.AbortFailure = null;
        await session.AbortAsync(CancellationToken.None);

        await fake.Client.Received(2).AbortMultipartUploadAsync(Arg.Any<AbortMultipartUploadRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Serialising a finished session would hand Core a row pointing at an upload id the provider
    /// has already dropped.</summary>
    [Fact]
    public async Task Serialize_after_CompleteAsync_throws_like_every_other_member()
    {
        var fake = new FakeS3();
        await using var adapter = Adapter(fake);

        await using var session = await adapter.BeginUploadAsync(Path, totalLength: null, new PutOptions(), CancellationToken.None);
        await WriteAsync(session, Payloads(64));
        await session.CompleteAsync(new CompleteOptions(), CancellationToken.None);

        var act = session.Serialize;

        act.Should().Throw<StorageException>().WithMessage("*completed or aborted*");
    }

    private static S3Adapter Adapter(FakeS3 fake) =>
        new(fake.Client, "bucket", "ps-ps/", 1L << 40, storageClass: null, SmallLimits, NoResilience);

    private static byte[][] Payloads(params int[] sizes) =>
        [.. sizes.Select((size, index) =>
        {
            var bytes = new byte[size];
            for (var i = 0; i < size; i++)
            {
                bytes[i] = (byte)((i * 31) + 7 + index);
            }

            return bytes;
        })];

    private static async Task WriteAsync(IUploadSession session, IReadOnlyList<byte[]> parts)
    {
        for (var i = 0; i < parts.Count; i++)
        {
            using var content = new MemoryStream(parts[i]);
            await session.WritePartAsync(i + 1, content, parts[i].Length, CancellationToken.None);
        }
    }

    private static async Task<string> SerializedStateAsync(params int[] sizes)
    {
        var fake = new FakeS3();
        await using var adapter = Adapter(fake);
        await using var session = await adapter.BeginUploadAsync(Path, totalLength: null, new PutOptions(), CancellationToken.None);
        await WriteAsync(session, Payloads(sizes));
        return session.Serialize();
    }

    private static async Task AssertResumeThrowsAsync<T>(string state, bool exactType)
        where T : StorageException
    {
        var fake = new FakeS3();
        await using var adapter = Adapter(fake);

        var act = async () => await adapter.ResumeUploadAsync(state, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<T>()).Which;
        if (exactType)
        {
            thrown.GetType().Should().Be(typeof(T));
        }

        await fake.Client.DidNotReceive().ListPartsAsync(Arg.Any<ListPartsRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The provider half of a multipart upload, faked closely enough that the session's own
    /// integrity checks still mean something.</summary>
    private sealed class FakeS3
    {
        public const string UploadId = "upl-01J000000000000000000000";

        public FakeS3()
        {
            Client = Substitute.For<IAmazonS3>();

            Client.InitiateMultipartUploadAsync(Arg.Any<InitiateMultipartUploadRequest>(), Arg.Any<CancellationToken>())
                .Returns<Task<InitiateMultipartUploadResponse>>(_ => Task.FromResult(new InitiateMultipartUploadResponse { UploadId = UploadId }));

            Client.UploadPartAsync(Arg.Any<UploadPartRequest>(), Arg.Any<CancellationToken>())
                .Returns<Task<UploadPartResponse>>(call =>
                {
                    var request = call.Arg<UploadPartRequest>();
                    var body = ReadToEnd(request.InputStream);
                    return Task.FromResult(new UploadPartResponse
                    {
                        PartNumber = request.PartNumber,
                        ETag = '"' + Convert.ToHexStringLower(MD5.HashData(body)) + '"',
                    });
                });

            Client.ListPartsAsync(Arg.Any<ListPartsRequest>(), Arg.Any<CancellationToken>())
                .Returns<Task<ListPartsResponse>>(_ => ListPartsFailure is { } failure
                    ? throw failure
                    : Task.FromResult(new ListPartsResponse { UploadId = UploadId }));

            Client.CompleteMultipartUploadAsync(Arg.Any<CompleteMultipartUploadRequest>(), Arg.Any<CancellationToken>())
                .Returns<Task<CompleteMultipartUploadResponse>>(call =>
                {
                    var request = call.Arg<CompleteMultipartUploadRequest>();
                    Completions.Add(request);
                    var composite = CompositeETagOverride
                        ?? '"' + CompositeETag.Compute([.. request.PartETags.Select(p => Convert.FromHexString(p.ETag.Trim('"')))]) + '"';
                    return Task.FromResult(new CompleteMultipartUploadResponse { ETag = composite });
                });

            Client.AbortMultipartUploadAsync(Arg.Any<AbortMultipartUploadRequest>(), Arg.Any<CancellationToken>())
                .Returns<Task<AbortMultipartUploadResponse>>(_ => AbortFailure is { } failure
                    ? throw failure
                    : Task.FromResult(new AbortMultipartUploadResponse()));
        }

        public IAmazonS3 Client { get; }

        public List<CompleteMultipartUploadRequest> Completions { get; } = [];

        public Exception? ListPartsFailure { get; init; }

        public Exception? AbortFailure { get; set; }

        public string? CompositeETagOverride { get; init; }

        private static byte[] ReadToEnd(Stream stream)
        {
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
    }
}
