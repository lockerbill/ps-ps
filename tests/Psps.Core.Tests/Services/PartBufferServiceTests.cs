using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Services;

using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>The bounded disk buffer for out-of-order parts (DS §6.3): budget accounting against the persisted
/// <c>upload_parts</c> sum plus in-flight writes, and orphan cleanup.</summary>
public sealed class PartBufferServiceTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "psps-tests", Ulid.NewString());
    private readonly InMemoryIndex _index = new();
    private readonly FakePspsSettings _settings = new();

    private PartBufferService NewService() => new(_dataDir, _settings, _index);

    [Fact]
    public void Root_is_the_partbuf_directory_under_the_data_dir()
    {
        NewService().Root.Should().Be(Path.Combine(_dataDir, "partbuf"));
    }

    [Fact]
    public async Task TryReserveAsync_counts_the_persisted_buffered_sum_and_the_inflight_bytes()
    {
        _settings.Current.Upload.PartBufferBytes = 100;
        await SeedBufferedPartAsync("u_1", 1, 60);

        var service = NewService();
        var ct = TestContext.Current.CancellationToken;

        (await service.TryReserveAsync(30, ct)).Should().BeTrue();
        service.InflightBytes.Should().Be(30);

        (await service.TryReserveAsync(20, ct)).Should().BeFalse("60 persisted + 30 in flight + 20 exceeds the 100 byte budget");
        (await service.TryReserveAsync(10, ct)).Should().BeTrue();
        service.InflightBytes.Should().Be(40);

        service.Release(30);
        service.InflightBytes.Should().Be(10);
        (await service.TryReserveAsync(30, ct)).Should().BeTrue("releasing put the space back");
    }

    [Fact]
    public async Task TryReserveAsync_survives_a_restart_because_the_budget_is_persisted()
    {
        _settings.Current.Upload.PartBufferBytes = 100;
        await SeedBufferedPartAsync("u_1", 1, 90);

        // A brand-new instance has no in-memory counter at all; the upload_parts rows are the truth.
        (await NewService().TryReserveAsync(20, TestContext.Current.CancellationToken)).Should().BeFalse();
        (await NewService().TryReserveAsync(10, TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    [Fact]
    public async Task A_zero_budget_never_buffers()
    {
        _settings.Current.Upload.PartBufferBytes = 0;

        (await NewService().TryReserveAsync(1, TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task A_part_larger_than_the_whole_budget_is_refused()
    {
        _settings.Current.Upload.PartBufferBytes = 100;

        (await NewService().TryReserveAsync(101, TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    /// <summary>The <c>psps_part_buffer_bytes</c> gauge reads persisted + in-flight. Recording a part moves it
    /// from one to the other: the row is written, then the reservation released. A reader between the two
    /// would see the part twice, so the record and the release run under the budget gate and
    /// <see cref="PartBufferService.CurrentBytesAsync"/> reads under the same gate.</summary>
    [Fact]
    public async Task A_recorded_part_is_never_counted_twice()
    {
        _settings.Current.Upload.PartBufferBytes = 100;
        var service = NewService();
        var ct = TestContext.Current.CancellationToken;
        (await service.TryReserveAsync(40, ct)).Should().BeTrue();
        (await service.TryReserveAsync(10, ct)).Should().BeTrue("a second part still being written");

        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recording = service.RecordBufferedAsync(
            40,
            async token =>
            {
                await SeedBufferedPartAsync("u_1", 2, 40);
                written.SetResult();
                await proceed.Task.WaitAsync(token);
            },
            ct);

        await written.Task.WaitAsync(ct);
        var current = service.CurrentBytesAsync(ct);
        await Task.Delay(50, ct);
        current.IsCompleted.Should().BeFalse("the read waits for the record and its release to finish together");

        proceed.SetResult();
        await recording;

        (await current).Should().Be(50, "40 persisted + 10 in flight; the recorded part is not also counted in flight");
        service.InflightBytes.Should().Be(10);
    }

    [Fact]
    public async Task A_failed_record_still_releases_its_reservation()
    {
        _settings.Current.Upload.PartBufferBytes = 100;
        var service = NewService();
        var ct = TestContext.Current.CancellationToken;
        (await service.TryReserveAsync(40, ct)).Should().BeTrue();

        var act = () => service.RecordBufferedAsync(40, _ => throw new IOException("disk full"), ct);

        await act.Should().ThrowAsync<IOException>();
        service.InflightBytes.Should().Be(0);
        (await service.CurrentBytesAsync(ct)).Should().Be(0);
    }

    [Fact]
    public async Task DeleteUploadFilesAsync_removes_one_uploads_directory_and_leaves_the_others()
    {
        var service = NewService();
        WritePart(service, "u_1", 1);
        WritePart(service, "u_2", 1);

        await service.DeleteUploadFilesAsync("u_1", TestContext.Current.CancellationToken);

        File.Exists(service.PathFor("u_1", 1)).Should().BeFalse();
        File.Exists(service.PathFor("u_2", 1)).Should().BeTrue();

        // Idempotent: a session that never buffered anything must not fail its abort.
        await service.DeleteUploadFilesAsync("u_never", TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CleanOrphansAsync_removes_only_the_directories_whose_upload_row_is_gone()
    {
        var service = NewService();
        WritePart(service, "u_live", 1);
        WritePart(service, "u_dead", 3);
        await SeedUploadAsync("u_live");

        var removed = await service.CleanOrphansAsync(TestContext.Current.CancellationToken);

        removed.Should().Be(1);
        File.Exists(service.PathFor("u_live", 1)).Should().BeTrue();
        Directory.Exists(Path.Combine(service.Root, "u_dead")).Should().BeFalse();
    }

    [Fact]
    public async Task CleanOrphansAsync_is_a_no_op_when_nothing_was_ever_buffered()
    {
        (await NewService().CleanOrphansAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dataDir))
            {
                Directory.Delete(_dataDir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void WritePart(PartBufferService service, string uploadId, int partNumber) =>
        File.WriteAllText(service.CreatePathFor(uploadId, partNumber), "part");

    private Task SeedBufferedPartAsync(string uploadId, int partNumber, long size) =>
        ((IUploadRepository)_index).UpsertPartAsync(
            new UploadPart { UploadId = uploadId, PartNumber = partNumber, Size = size, Md5 = "00", Status = "buffered" },
            TestContext.Current.CancellationToken);

    private Task SeedUploadAsync(string uploadId) =>
        ((IUploadRepository)_index).AddAsync(
            new Upload
            {
                Id = uploadId,
                Kind = "rest",
                Path = "/vol/dir/file.bin",
                PartitionId = "p_1",
                HashState = [1],
                ProviderSessionJson = "{}",
                ApiKeyId = "k_1",
                TempPath = "vol/dir/.psps-upload-x",
            },
            TestContext.Current.CancellationToken);
}
