using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Server.Tests.S3;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary>M10.3's declared-size placement filter (FS §5.4 step 4a, §5.5), from the wire: a partition whose
/// adapter needs the upload's total length up front is filtered out of placement for any upload whose size is
/// unknown, exactly like a partition the free-space filter already removed — and when it is the only
/// candidate, the request gets the ordinary <c>InsufficientStorage</c> answer, naming the partition and the
/// reason. The fault is injected on a LocalFs partition through <see cref="FaultyAdapterControl"/>
/// (<see cref="FaultyAdapterSettings.AdditionalCapabilities"/>), so the mapping is exercised without a real
/// OneDrive account.</summary>
public sealed class UploadsUnknownSizeTests : IAsyncLifetime
{
    private const string Partition = "faulty-needs-length";

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        FaultyAdapterControl.Reset(Partition);
        FaultyAdapterControl.For(Partition).AdditionalCapabilities = AdapterCapabilities.RequiresUploadLength;

        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.RegisterFaultyLocalFs = true;
            options.CreateDefaultPartition = false;
            options.UseKestrel = true;
        });

        await _factory.AddPartitionAsync(Partition, "localfs-faulty");
    }

    public async ValueTask DisposeAsync()
    {
        FaultyAdapterControl.Reset(Partition);
        await _factory.DisposeAsync();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task POST_v1_uploads_without_a_size_against_the_only_candidate_is_507_naming_the_reason()
    {
        using var client = _factory.CreateClient();

        using var response = await client.BeginUploadAsync(new { path = "/vol/no-size.bin", size = (long?)null, overwrite = true }, Ct);

        response.StatusCode.Should().Be((HttpStatusCode)507);
        var envelope = await Envelope.ReadAsync(response, Ct);
        envelope.Code.Should().Be("InsufficientStorage");

        var rejected = envelope.Details!.Value.GetProperty("rejected").EnumerateArray().ToList();
        rejected.Should().ContainSingle();
        rejected[0].GetProperty("partition").GetString().Should().Be(Partition);
        rejected[0].GetProperty("reason").GetString().Should().Be("provider requires a declared upload size");
    }

    /// <summary>An S3 multipart upload never declares a total size (FS §5.5), so <c>CreateMultipartUpload</c>
    /// against a partition that requires one fails the same way every time — there is no size to ever send.
    /// S3 has no dedicated "insufficient storage" status, so the placement failure surfaces as the same
    /// <c>503 ServiceUnavailable</c> every other <see cref="Psps.Core.Errors.InsufficientStorageException"/>
    /// gets on this surface (FS §14.3). The per-partition reason is REST-only (it lives in the JSON envelope's
    /// <c>details.rejected</c>, which the S3 XML error body has no room for) — the REST fact above is what
    /// pins the reason text itself.</summary>
    [Fact]
    public async Task CreateMultipartUpload_against_the_only_candidate_is_ServiceUnavailable()
    {
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        using var s3 = S3TestClient.Create(_factory, accessKeyId, secret);
        await s3.PutBucketAsync("bucket", Ct);

        var act = () => s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = "bucket", Key = "big.bin" }, Ct);

        var thrown = (await act.Should().ThrowAsync<AmazonS3Exception>()).Which;
        thrown.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        thrown.ErrorCode.Should().Be("ServiceUnavailable");
        thrown.Message.Should().Contain("InsufficientStorage");
    }
}
