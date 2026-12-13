using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Psps.Server.Tests.Fakes;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>ADR-0032: the folder lease covers an upload, not just a session object. A REST resumable upload
/// resumes its provider session per request and lets it go at the end of each one, so between two parts
/// nothing holds the folder. On a provider whose empty-folder delete is "list, then delete recursively" and
/// whose upload temporary does not exist until completion (Drive, OneDrive, Dropbox), a file delete that
/// empties the folder in that gap would remove the folder, and the rest of the upload with it.
///
/// <para>The partition is <see cref="RecursiveFolderDeleteLocalFsAdapterFactory"/>: LocalFs underneath, with
/// that providers' empty-folder delete on top (real LocalFs keeps its temp file in the folder from the first
/// byte, so it cannot show the gap).</para></summary>
public sealed class FolderGapTests : IAsyncLifetime
{
    private const string Partition = "gap-recursive";
    private const int PartSize = 1024 * 1024;

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.CreateDefaultPartition = false;
            options.ExtraConfig["Upload:PartSize"] = PartSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
            options.ConfigureServices = services =>
                services.ReplaceAdapterFactory(new RecursiveFolderDeleteLocalFsAdapterFactory());
        });

        await _factory.AddPartitionAsync(Partition, "localfs-recursive");
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task A_REST_resumable_upload_survives_its_folder_emptying_between_parts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using (var other = await client.PutContentAsync("/vol/new/other.txt", TestData.RandomBytes(32, seed: 3201), ct: ct))
        {
            other.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        var payload = TestData.RandomBytes(PartSize + 512, seed: 3202);
        var session = await UploadsApiTests.BeginAsync(client, "/vol/new/f.bin", payload.Length, ct);

        using (var part1 = await client.PutPartAsync(session.UploadId, 1, payload[..PartSize], ct))
        {
            part1.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // The only other file in /vol/new goes to the trash, and its cleanup offers the now-"empty" folder.
        using (var delete = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/new/other.txt"), ct))
        {
            delete.IsSuccessStatusCode.Should().BeTrue();
        }

        using (var part2 = await client.PutPartAsync(session.UploadId, 2, payload[PartSize..], ct))
        {
            part2.StatusCode.Should().Be(HttpStatusCode.OK, "the upload's folder must still be there between its parts");
        }

        using (var complete = await client.CompleteUploadAsync(session.UploadId, Convert.ToHexStringLower(SHA256.HashData(payload)), ct))
        {
            complete.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        (await client.GetBytesAsync("/vol/new/f.bin", ct)).Should().Equal(payload);
    }
}
