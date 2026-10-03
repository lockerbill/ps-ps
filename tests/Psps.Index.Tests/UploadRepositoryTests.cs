using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

public sealed class UploadRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static Partition NewPartition(string id, string name) =>
        new()
        {
            Id = id,
            Name = name,
            Provider = "localfs",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private static Upload NewUpload(string partitionId, string? id = null) =>
        new()
        {
            Id = id ?? Id.New(Id.Upload),
            Kind = "rest",
            Path = "/a/b.txt",
            PartitionId = partitionId,
            DeclaredSize = 1024,
            ExpectedSha256 = null,
            ContentType = "text/plain",
            Mtime = null,
            UserMetaJson = null,
            PartSize = 256,
            NextPart = 1,
            BytesReceived = 0,
            HashState = [1, 2, 3, 4],
            ProviderSessionJson = "{}",
            Overwrite = false,
            ApiKeyId = "k_test",
            S3UploadId = null,
            TempPath = ".psps-upload-abc",
            ReservationId = null,
            CreatedAt = DateTimeOffset.UtcNow,
            LastActivityAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        };

    private async Task<Partition> SeedPartitionAsync(IServiceProvider services, string? name = null)
    {
        var partitions = services.GetRequiredService<IPartitionRepository>();
        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, name ?? $"upload-tests-{id}");
        await partitions.AddAsync(partition, CancellationToken.None);
        return partition;
    }

    [Fact]
    public async Task AddAsync_then_GetByIdAsync_roundtrips_every_field()
    {
        using var scope = fixture.CreateScope();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var upload = NewUpload(partition.Id);
        upload.Mtime = DateTimeOffset.UtcNow.AddMinutes(-5);
        upload.UserMetaJson = "{\"x\":\"y\"}";
        upload.ExpectedSha256 = "deadbeef";
        upload.ReservationId = Id.New(Id.Reservation);
        upload.HashState = [9, 8, 7, 6, 5];
        await repo.AddAsync(upload, CancellationToken.None);

        var fetched = await repo.GetByIdAsync(upload.Id, CancellationToken.None);

        fetched.Should().NotBeNull();
        fetched!.Kind.Should().Be("rest");
        fetched.Path.Should().Be("/a/b.txt");
        fetched.PartitionId.Should().Be(partition.Id);
        fetched.DeclaredSize.Should().Be(1024);
        fetched.ExpectedSha256.Should().Be("deadbeef");
        fetched.ContentType.Should().Be("text/plain");
        fetched.Mtime.Should().BeCloseTo(upload.Mtime.Value, TimeSpan.FromSeconds(1));
        fetched.UserMetaJson.Should().Be("{\"x\":\"y\"}");
        fetched.PartSize.Should().Be(256);
        fetched.NextPart.Should().Be(1);
        fetched.BytesReceived.Should().Be(0);
        fetched.HashState.Should().Equal(upload.HashState);
        fetched.ProviderSessionJson.Should().Be("{}");
        fetched.Overwrite.Should().BeFalse();
        fetched.ApiKeyId.Should().Be("k_test");
        fetched.S3UploadId.Should().BeNull();
        fetched.TempPath.Should().Be(".psps-upload-abc");
        fetched.ReservationId.Should().Be(upload.ReservationId);
    }

    [Fact]
    public async Task AddAsync_with_null_Mtime_roundtrips_as_null()
    {
        using var scope = fixture.CreateScope();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var upload = NewUpload(partition.Id);
        upload.Mtime = null;
        await repo.AddAsync(upload, CancellationToken.None);

        var fetched = await repo.GetByIdAsync(upload.Id, CancellationToken.None);
        fetched!.Mtime.Should().BeNull();
    }

    [Fact]
    public async Task UpdateAsync_writes_the_whole_row()
    {
        using var scope = fixture.CreateScope();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var upload = NewUpload(partition.Id);
        await repo.AddAsync(upload, CancellationToken.None);

        upload.NextPart = 3;
        upload.BytesReceived = 512;
        upload.HashState = [1, 1, 1];
        upload.ProviderSessionJson = "{\"n\":3}";
        upload.LastActivityAt = DateTimeOffset.UtcNow.AddMinutes(1);
        await repo.UpdateAsync(upload, CancellationToken.None);

        var fetched = await repo.GetByIdAsync(upload.Id, CancellationToken.None);
        fetched!.NextPart.Should().Be(3);
        fetched.BytesReceived.Should().Be(512);
        fetched.HashState.Should().Equal(1, 1, 1);
        fetched.ProviderSessionJson.Should().Be("{\"n\":3}");
    }

    [Fact]
    public async Task GetByIdAsync_returns_null_for_a_missing_id()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        (await repo.GetByIdAsync("u_does-not-exist", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task DeleteAsync_cascades_parts()
    {
        using var scope = fixture.CreateScope();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var upload = NewUpload(partition.Id);
        await repo.AddAsync(upload, CancellationToken.None);
        await repo.UpsertPartAsync(
            new UploadPart { UploadId = upload.Id, PartNumber = 1, Size = 256, Md5 = "aa", Status = "forwarded" },
            CancellationToken.None);
        await repo.UpsertPartAsync(
            new UploadPart { UploadId = upload.Id, PartNumber = 2, Size = 256, Md5 = "bb", Status = "buffered" },
            CancellationToken.None);

        (await repo.GetPartsAsync(upload.Id, CancellationToken.None)).Should().HaveCount(2);

        await repo.DeleteAsync(upload.Id, CancellationToken.None);

        (await repo.GetByIdAsync(upload.Id, CancellationToken.None)).Should().BeNull();
        (await repo.GetPartsAsync(upload.Id, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteAsync_of_a_missing_id_is_a_noop()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        await repo.DeleteAsync("u_does-not-exist", CancellationToken.None);
    }

    [Fact]
    public async Task ListByApiKeyAsync_returns_only_that_keys_uploads()
    {
        using var scope = fixture.CreateScope();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var keyId = $"k_{Guid.NewGuid():N}";
        var mine1 = NewUpload(partition.Id);
        mine1.ApiKeyId = keyId;
        var mine2 = NewUpload(partition.Id);
        mine2.ApiKeyId = keyId;
        var other = NewUpload(partition.Id);
        other.ApiKeyId = "k_other";

        await repo.AddAsync(mine1, CancellationToken.None);
        await repo.AddAsync(mine2, CancellationToken.None);
        await repo.AddAsync(other, CancellationToken.None);

        var mine = await repo.ListByApiKeyAsync(keyId, CancellationToken.None);
        mine.Select(u => u.Id).Should().BeEquivalentTo([mine1.Id, mine2.Id]);
    }

    [Fact]
    public async Task ListExpiredAsync_returns_only_rows_whose_expires_at_is_strictly_before_now()
    {
        using var scope = fixture.CreateScope();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var now = DateTimeOffset.UtcNow;

        var expired = NewUpload(partition.Id);
        expired.ExpiresAt = now.AddMinutes(-1);
        var boundary = NewUpload(partition.Id);
        boundary.ExpiresAt = now;
        var alive = NewUpload(partition.Id);
        alive.ExpiresAt = now.AddMinutes(1);

        await repo.AddAsync(expired, CancellationToken.None);
        await repo.AddAsync(boundary, CancellationToken.None);
        await repo.AddAsync(alive, CancellationToken.None);

        var result = await repo.ListExpiredAsync(now, CancellationToken.None);

        result.Select(u => u.Id).Should().Contain(expired.Id);
        result.Select(u => u.Id).Should().NotContain(boundary.Id);
        result.Select(u => u.Id).Should().NotContain(alive.Id);
    }

    [Fact]
    public async Task UpsertPartAsync_inserts_then_updates_status_and_buffer_file()
    {
        using var scope = fixture.CreateScope();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var upload = NewUpload(partition.Id);
        await repo.AddAsync(upload, CancellationToken.None);

        await repo.UpsertPartAsync(
            new UploadPart { UploadId = upload.Id, PartNumber = 1, Size = 256, Md5 = "aa", Status = "buffered", BufferFile = "1" },
            CancellationToken.None);

        var afterInsert = await repo.GetPartsAsync(upload.Id, CancellationToken.None);
        afterInsert.Should().ContainSingle();
        afterInsert[0].Status.Should().Be("buffered");
        afterInsert[0].BufferFile.Should().Be("1");

        await repo.UpsertPartAsync(
            new UploadPart { UploadId = upload.Id, PartNumber = 1, Size = 256, Md5 = "aa", Status = "forwarded", BufferFile = null },
            CancellationToken.None);

        var afterUpdate = await repo.GetPartsAsync(upload.Id, CancellationToken.None);
        afterUpdate.Should().ContainSingle();
        afterUpdate[0].Status.Should().Be("forwarded");
        afterUpdate[0].BufferFile.Should().BeNull();
    }

    [Fact]
    public async Task GetPartsAsync_orders_by_part_number_ascending()
    {
        using var scope = fixture.CreateScope();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var upload = NewUpload(partition.Id);
        await repo.AddAsync(upload, CancellationToken.None);

        foreach (var n in new[] { 3, 1, 2 })
        {
            await repo.UpsertPartAsync(
                new UploadPart { UploadId = upload.Id, PartNumber = n, Size = 10, Md5 = "x", Status = "forwarded" },
                CancellationToken.None);
        }

        var parts = await repo.GetPartsAsync(upload.Id, CancellationToken.None);
        parts.Select(p => p.PartNumber).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task SumBufferedBytesAsync_sums_only_buffered_parts_across_uploads()
    {
        using var scope = fixture.CreateScope();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var uploadA = NewUpload(partition.Id);
        var uploadB = NewUpload(partition.Id);
        await repo.AddAsync(uploadA, CancellationToken.None);
        await repo.AddAsync(uploadB, CancellationToken.None);

        await repo.UpsertPartAsync(
            new UploadPart { UploadId = uploadA.Id, PartNumber = 1, Size = 100, Md5 = "a", Status = "buffered" },
            CancellationToken.None);
        await repo.UpsertPartAsync(
            new UploadPart { UploadId = uploadA.Id, PartNumber = 2, Size = 50, Md5 = "b", Status = "forwarded" },
            CancellationToken.None);
        await repo.UpsertPartAsync(
            new UploadPart { UploadId = uploadB.Id, PartNumber = 1, Size = 25, Md5 = "c", Status = "buffered" },
            CancellationToken.None);

        (await repo.SumBufferedBytesAsync(CancellationToken.None)).Should().Be(125);
    }

    [Fact]
    public async Task GetByS3UploadIdAsync_finds_the_matching_upload()
    {
        using var scope = fixture.CreateScope();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var s3Id = $"s3-{Guid.NewGuid():N}";
        var upload = NewUpload(partition.Id);
        upload.Kind = "s3";
        upload.S3UploadId = s3Id;
        await repo.AddAsync(upload, CancellationToken.None);

        var fetched = await repo.GetByS3UploadIdAsync(s3Id, CancellationToken.None);
        fetched.Should().NotBeNull();
        fetched!.Id.Should().Be(upload.Id);

        (await repo.GetByS3UploadIdAsync("does-not-exist", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task AddAsync_with_a_duplicate_s3_upload_id_throws_AlreadyExistsException()
    {
        using var scope = fixture.CreateScope();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var s3Id = $"dup-{Guid.NewGuid():N}";
        var first = NewUpload(partition.Id);
        first.S3UploadId = s3Id;
        await repo.AddAsync(first, CancellationToken.None);

        var second = NewUpload(partition.Id);
        second.S3UploadId = s3Id;

        var act = () => repo.AddAsync(second, CancellationToken.None);
        await act.Should().ThrowAsync<AlreadyExistsException>();
    }

    /// <summary>The <c>psps_upload_sessions_active</c> gauge (DS §13): a session counts until it expires —
    /// one past its <c>expires_at</c> is only waiting for the cleanup job, and is no longer active.</summary>
    [Fact]
    public async Task CountActiveAsync_counts_the_sessions_that_have_not_expired()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var now = DateTimeOffset.UtcNow;
        var before = await repo.CountActiveAsync(now, CancellationToken.None);

        var live = NewUpload(partition.Id);
        live.ExpiresAt = now.AddHours(1);
        var expired = NewUpload(partition.Id);
        expired.ExpiresAt = now.AddMinutes(-1);
        await repo.AddAsync(live, CancellationToken.None);
        await repo.AddAsync(expired, CancellationToken.None);

        (await repo.CountActiveAsync(now, CancellationToken.None)).Should().Be(before + 1);
    }

    /// <summary>ADR-0032's probe: an exact prefix match on <c>temp_path</c>, the folder plus a slash, so a
    /// sibling whose name merely starts the same is not "under" it, and the SQL wildcards <c>%</c> and
    /// <c>_</c> in a name are just characters. Another partition's uploads never count.</summary>
    [Fact]
    public async Task AnyOpenUnderAsync_matches_only_temp_paths_under_the_folder()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IUploadRepository>();
        var partition = await SeedPartitionAsync(scope.ServiceProvider);
        var other = await SeedPartitionAsync(scope.ServiceProvider);

        async Task AddAsync(string partitionId, string tempPath)
        {
            var upload = NewUpload(partitionId);
            upload.TempPath = tempPath;
            await repo.AddAsync(upload, CancellationToken.None);
        }

        await AddAsync(partition.Id, "vol/a/x2/.psps-upload-1-f.bin");
        await AddAsync(partition.Id, "vol/p%q/.psps-upload-2-f.bin");
        await AddAsync(partition.Id, "vol/u_v/deep/.psps-upload-3-f.bin");
        await AddAsync(other.Id, "vol/elsewhere/.psps-upload-4-f.bin");
        await AddAsync(partition.Id, "vol/\U0001F4C1/.psps-upload-5-f.bin");

        async Task<bool> UnderAsync(string folder) =>
            await repo.AnyOpenUnderAsync(partition.Id, folder, CancellationToken.None);

        (await UnderAsync("vol/a/x2")).Should().BeTrue();
        (await UnderAsync("vol/a")).Should().BeTrue("a temp object at any depth below the folder counts");
        (await UnderAsync("vol")).Should().BeTrue();
        (await UnderAsync("vol/a/x")).Should().BeFalse("vol/a/x2 is a sibling of vol/a/x, not inside it");
        (await UnderAsync("vol/a/x2/.psps-upload-1-f.bin")).Should().BeFalse("the temp object itself is not a folder it lives under");

        (await UnderAsync("vol/p%q")).Should().BeTrue();
        (await UnderAsync("vol/p%")).Should().BeFalse("% is a literal character, not a wildcard");
        (await UnderAsync("vol/pXq")).Should().BeFalse();
        (await UnderAsync("vol/u_v/deep")).Should().BeTrue();
        (await UnderAsync("vol/u_v/dee_")).Should().BeFalse("_ is a literal character, not a wildcard");
        (await UnderAsync("VOL/A/X2")).Should().BeFalse("provider paths compare exactly, as the lease keys do");

        (await UnderAsync("vol/\U0001F4C1")).Should().BeTrue("a name outside the BMP is one character to SQLite but two UTF-16 code units");

        (await UnderAsync("vol/elsewhere")).Should().BeFalse("that upload belongs to another partition");
        (await repo.AnyOpenUnderAsync(other.Id, "vol/elsewhere", CancellationToken.None)).Should().BeTrue();
    }
}
