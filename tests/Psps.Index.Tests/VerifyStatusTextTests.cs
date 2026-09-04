using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

/// <summary>DS §3.2 spells <c>blobs.verify_status</c> with hyphens ("size-mismatch", "hash-mismatch"). The
/// generic lowercase-name enum mapping would store "sizemismatch", which nothing else in the system (or any
/// hand-written query against the index snapshot) would recognise.</summary>
public sealed class VerifyStatusTextTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    [Theory]
    [InlineData(VerifyStatus.Ok, "ok")]
    [InlineData(VerifyStatus.Missing, "missing")]
    [InlineData(VerifyStatus.SizeMismatch, "size-mismatch")]
    [InlineData(VerifyStatus.HashMismatch, "hash-mismatch")]
    [InlineData(VerifyStatus.Unverifiable, "unverifiable")]
    public async Task VerifyStatus_round_trips_through_its_DS_spelling(VerifyStatus status, string expectedText)
    {
        var ct = TestContext.Current.CancellationToken;
        var blobId = Id.New(Id.Blob);

        using (var scope = fixture.CreateScope())
        {
            var nodes = scope.ServiceProvider.GetRequiredService<INodeRepository>();
            var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
            var blobs = scope.ServiceProvider.GetRequiredService<IBlobRepository>();

            var partitionId = Id.New(Id.Partition);
            var nodeId = Id.New(Id.Node);
            var now = DateTimeOffset.UtcNow;

            await partitions.AddAsync(
                new Partition
                {
                    Id = partitionId,
                    Name = $"verify-{expectedText}",
                    Provider = "localfs",
                    CreatedAt = now,
                    UpdatedAt = now,
                },
                ct);

            await nodes.AddAsync(
                new Node
                {
                    Id = nodeId,
                    Name = $"verify-{expectedText}.txt",
                    Kind = NodeKind.File,
                    Path = $"/verify/{expectedText}.txt",
                    State = NodeState.Live,
                    Mtime = now,
                    CreatedAt = now,
                    UpdatedAt = now,
                },
                ct);

            await blobs.AddAsync(
                new Blob
                {
                    Id = blobId,
                    Sha256 = new string('a', 64),
                    Md5 = new string('0', 32),
                    Size = 10,
                    ETag = "\"etag\"",
                    PartitionId = partitionId,
                    ProviderRef = "{}",
                    HolderNodeId = nodeId,
                    CreatedAt = now,
                    VerifyStatus = status,
                    VerifyDetail = "download returned 4 of 10 bytes",
                },
                ct);
        }

        var connection = await IndexInitializer.OpenConnectionAsync(fixture.DataDir, ct);
        await using (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT verify_status FROM blobs WHERE id = $id";
            command.Parameters.AddWithValue("$id", blobId);

            (await command.ExecuteScalarAsync(ct)).Should().Be(expectedText);
        }

        using (var scope = fixture.CreateScope())
        {
            var blobs = scope.ServiceProvider.GetRequiredService<IBlobRepository>();
            (await blobs.GetByIdAsync(blobId, ct))!.VerifyStatus.Should().Be(status);
        }
    }
}
