using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>A provider that has forgotten a resumable session (<see cref="StorageSessionLostException"/>,
/// M7 task 1 step 3). Nothing can rescue such a session — the object is half-written and the provider will
/// not take another part for it — so every path tears it down completely and answers
/// <see cref="UploadExpiredException"/> (410 on REST, <c>NoSuchUpload</c> on S3), which is the one answer
/// that tells the client to start again.</summary>
public sealed class UploadSessionServiceSessionLostTests
{
    private const string FilePath = "/vol/dir/file.bin";

    private static BeginUploadRequest BeginRequest(long? size) =>
        new(VirtualPath.Parse(FilePath), size, null, null, null, null, false, "k_test", "rest");

    private static ServiceTestHarness NewHarness(out Partition partition)
    {
        var harness = new ServiceTestHarness();
        harness.Settings.Current.Upload.PartSize = 4;
        partition = harness.AddPartition("p1");
        return harness;
    }

    private static Func<string, ProviderPath, Exception?> LoseSessionOn(string operation) =>
        (op, _) => string.Equals(op, operation, StringComparison.Ordinal)
            ? new StorageSessionLostException("fake", "the upload session is gone")
            : null;

    private static Task<PartOutcome> WriteAsync(ServiceTestHarness harness, string uploadId, int partNumber, byte[] data) =>
        harness.Sessions.WritePartAsync(uploadId, partNumber, new MemoryStream(data), data.Length, TestContext.Current.CancellationToken);

    /// <summary>Everything a lost session must leave behind: no row, no reservation, no buffer files, and a
    /// best-effort attempt at the provider temporary.</summary>
    private static void AssertFullyDiscarded(ServiceTestHarness harness, Partition partition, string uploadId)
    {
        harness.Index.Uploads.Should().BeEmpty("the row cannot outlive a session nobody can resume");
        harness.Index.Reservations.Should().BeEmpty();
        harness.Index.Partitions[partition.Id].ReservedBytes.Should().Be(0);
        Directory.Exists(Path.Combine(harness.PartBuffer.Root, uploadId)).Should().BeFalse();
        harness.AdapterFor(partition).Objects.Keys.Should()
            .NotContain(k => k.Contains(".psps-upload-", StringComparison.Ordinal), "the temp object is discarded too");
    }

    [Fact]
    public async Task WritePartAsync_on_a_lost_session_expires_the_upload_and_cleans_everything_up()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition);
        var adapter = harness.AdapterFor(partition);

        var begun = await harness.Sessions.BeginAsync(BeginRequest(12), ct);

        // A buffered part first, so the teardown has a partbuf file to remove as well as a row.
        await WriteAsync(harness, begun.UploadId, 2, "bbbb"u8.ToArray());
        File.Exists(harness.PartBuffer.PathFor(begun.UploadId, 2)).Should().BeTrue();

        adapter.ThrowOn = LoseSessionOn("write-part");
        var act = () => WriteAsync(harness, begun.UploadId, 1, "aaaa"u8.ToArray());

        (await act.Should().ThrowAsync<UploadExpiredException>())
            .Which.Message.Should().Contain("start the upload again");
        AssertFullyDiscarded(harness, partition, begun.UploadId);
    }

    [Fact]
    public async Task A_lost_session_on_rehydration_expires_the_upload()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition);
        var adapter = harness.AdapterFor(partition);

        var begun = await harness.Sessions.BeginAsync(BeginRequest(8), ct);
        await WriteAsync(harness, begun.UploadId, 1, "aaaa"u8.ToArray());

        adapter.ThrowOn = LoseSessionOn("resume-upload");
        var act = () => WriteAsync(harness, begun.UploadId, 2, "bbbb"u8.ToArray());

        // Not UploadCorrupted, which is the OTHER thing a refused rehydration can mean: that says (409) the
        // recorded state no longer matches what the provider holds, while this says the session is simply
        // gone — 410, which S3 already renders as NoSuchUpload.
        (await act.Should().ThrowAsync<UploadExpiredException>()).Which.Should().NotBeAssignableTo<UploadCorruptedException>();
        AssertFullyDiscarded(harness, partition, begun.UploadId);
    }

    [Fact]
    public async Task CompleteAsync_on_a_lost_session_expires_the_upload_and_cleans_everything_up()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition);
        var adapter = harness.AdapterFor(partition);

        var begun = await harness.Sessions.BeginAsync(BeginRequest(4), ct);
        await WriteAsync(harness, begun.UploadId, 1, "aaaa"u8.ToArray());

        adapter.ThrowOn = LoseSessionOn("complete-upload");
        var act = () => harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        await act.Should().ThrowAsync<UploadExpiredException>();
        AssertFullyDiscarded(harness, partition, begun.UploadId);
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path == FilePath, "nothing was committed");
    }
}
