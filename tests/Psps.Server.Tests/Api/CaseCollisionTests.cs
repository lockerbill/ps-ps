using System.Net;
using System.Net.Http.Json;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Server.Tests.S3;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary>M11.2 over HTTP (FS §15, ADR-0025): a case-only collision answers <c>409 Conflict</c> and
/// changes nothing, and a <see cref="StorageConflictException"/> surfacing from an adapter — the backstop
/// behind Core's own guard — answers <c>409</c> on both surfaces, never <c>502</c>.
///
/// <para>The partition is a <c>localfs-faulty</c> one with <see cref="AdapterCapabilities.CaseSensitive"/>
/// suppressed, so the Core guard fires on every CI platform whatever the host filesystem's own case rules
/// (the same device <c>UploadsCaseGuardTests</c> uses). Kestrel, because the S3 facts go through the AWS SDK
/// (see <see cref="S3TestClient"/>).</para></summary>
public sealed class CaseCollisionTests : IAsyncLifetime
{
    private const string Partition = "faulty-case-collision";

    private PspsFactory _factory = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        FaultyAdapterControl.Reset(Partition);
        FaultyAdapterControl.For(Partition).SuppressedCapabilities = AdapterCapabilities.CaseSensitive;

        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.UseKestrel = true;
            options.RegisterFaultyLocalFs = true;
            options.CreateDefaultPartition = false;
        });

        await _factory.AddPartitionAsync(Partition, "localfs-faulty");
    }

    public async ValueTask DisposeAsync()
    {
        FaultyAdapterControl.Reset(Partition);
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task A_REST_move_onto_a_case_sibling_answers_409_Conflict_and_changes_nothing()
    {
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/Report.txt", TestData.RandomBytes(16, seed: 1), ct: Ct)) { }
        using (await client.PutContentAsync("/vol/notes.txt", TestData.RandomBytes(8, seed: 2), ct: Ct)) { }

        using var response = await client.PostAsJsonAsync("/v1/files/move", new { from = "/vol/notes.txt", to = "/vol/report.txt" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Envelope.ReadAsync(response, Ct)).Code.Should().Be("Conflict");
        (await client.GetBytesAsync("/vol/Report.txt", Ct)).Should().HaveCount(16);
        (await client.GetBytesAsync("/vol/notes.txt", Ct)).Should().HaveCount(8);
        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/report.txt"), Ct);
        stat.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_REST_case_only_rename_of_the_file_itself_succeeds()
    {
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/rename-me.txt", TestData.RandomBytes(12, seed: 3), ct: Ct)) { }

        using var response = await client.PostAsJsonAsync("/v1/files/move", new { from = "/vol/rename-me.txt", to = "/vol/Rename-Me.txt" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetBytesAsync("/vol/Rename-Me.txt", Ct)).Should().HaveCount(12);
    }

    [Fact]
    public async Task A_REST_case_only_rename_of_a_folder_with_content_answers_409_and_uploads_into_it_keep_working()
    {
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/dir/f.txt", TestData.RandomBytes(8, seed: 9), ct: Ct)) { }

        using var response = await client.PostAsJsonAsync("/v1/files/move", new { from = "/vol/dir", to = "/vol/Dir" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Envelope.ReadAsync(response, Ct)).Code.Should().Be("Conflict");
        (await client.GetBytesAsync("/vol/dir/f.txt", Ct)).Should().HaveCount(8);

        using var put = await client.PutContentAsync("/vol/dir/new.txt", TestData.RandomBytes(4, seed: 10), ct: Ct);
        put.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task An_adapter_StorageConflictException_answers_409_Conflict_on_REST_and_is_logged_at_Warning()
    {
        using var client = _factory.CreateClient();
        FaultyAdapterControl.For(Partition).FaultInjector = (op, _) =>
            op == FaultyAdapter.OpEnsureFolder
                ? new StorageConflictException("localfs-faulty", "create folder failed: nameAlreadyExists.")
                : null;
        var mark = _factory.Logs.Mark();

        try
        {
            using var response = await client.PutContentAsync("/stub/conflicted.bin", TestData.RandomBytes(8, seed: 4), ct: Ct);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict, "a provider name conflict is the client's to resolve, not a 502");
            var envelope = await Envelope.ReadAsync(response, Ct);
            envelope.Code.Should().Be("Conflict");
            envelope.Details!.Value.GetProperty("provider").GetString().Should().Be("localfs-faulty");
            _factory.Logs.WarningsSince(mark).Should().Contain(line => line.Contains("Provider conflict", StringComparison.Ordinal));
            _factory.Logs.TextSince(mark).Should().NotContain("Provider error for request");
        }
        finally
        {
            FaultyAdapterControl.For(Partition).FaultInjector = null;
        }
    }

    /// <summary>OneDrive answers <c>423 Locked</c> for an item somebody else holds (a checked-out SharePoint
    /// file). It surfaces as a <see cref="StorageConflictException"/> like a name conflict, but it is
    /// transient: the same request can succeed once the lock is released, so it is <c>retryable: true</c>
    /// (ADR-0031).</summary>
    [Fact]
    public async Task A_provider_lock_answers_409_with_retryable_true()
    {
        using var client = _factory.CreateClient();
        FaultyAdapterControl.For(Partition).FaultInjector = (op, _) =>
            op == FaultyAdapter.OpEnsureFolder
                ? new StorageConflictException("localfs-faulty", "create folder failed: locked.", providerStatus: 423)
                : null;

        try
        {
            using var response = await client.PutContentAsync("/stub/locked.bin", TestData.RandomBytes(8, seed: 5), ct: Ct);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var envelope = await Envelope.ReadAsync(response, Ct);
            envelope.Code.Should().Be("Conflict");
            envelope.Details!.Value.GetProperty("providerStatus").GetInt32().Should().Be(423);
            envelope.Details!.Value.GetProperty("retryable").GetBoolean().Should().BeTrue("a lock is released; a name conflict is not");
        }
        finally
        {
            FaultyAdapterControl.For(Partition).FaultInjector = null;
        }
    }

    [Fact]
    public async Task A_provider_name_conflict_still_answers_retryable_false()
    {
        using var client = _factory.CreateClient();
        FaultyAdapterControl.For(Partition).FaultInjector = (op, _) =>
            op == FaultyAdapter.OpEnsureFolder
                ? new StorageConflictException("localfs-faulty", "create folder failed: nameAlreadyExists.", providerStatus: 409)
                : null;

        try
        {
            using var response = await client.PutContentAsync("/stub/named.bin", TestData.RandomBytes(8, seed: 6), ct: Ct);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var envelope = await Envelope.ReadAsync(response, Ct);
            envelope.Details!.Value.GetProperty("providerStatus").GetInt32().Should().Be(409);
            envelope.Details!.Value.GetProperty("retryable").GetBoolean().Should().BeFalse();
        }
        finally
        {
            FaultyAdapterControl.For(Partition).FaultInjector = null;
        }
    }

    [Fact]
    public async Task An_adapter_StorageConflictException_answers_409_OperationAborted_on_S3()
    {
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        using var s3 = S3TestClient.Create(_factory, accessKeyId, secret);
        await s3.PutBucketAsync("stubs3", Ct);
        FaultyAdapterControl.For(Partition).FaultInjector = (op, _) =>
            op == FaultyAdapter.OpEnsureFolder
                ? new StorageConflictException("localfs-faulty", "create folder failed: nameAlreadyExists.")
                : null;

        try
        {
            var act = () => s3.PutObjectAsync(new PutObjectRequest { BucketName = "stubs3", Key = "conflicted.bin", ContentBody = "x" }, Ct);

            var error = (await act.Should().ThrowAsync<AmazonS3Exception>()).Which;
            error.StatusCode.Should().Be(HttpStatusCode.Conflict);
            error.ErrorCode.Should().Be("OperationAborted");
        }
        finally
        {
            FaultyAdapterControl.For(Partition).FaultInjector = null;
        }
    }

    // ------------------------------------------------------------ existing conflict paths are unchanged

    [Fact]
    public async Task A_REST_move_onto_an_existing_file_without_overwrite_still_answers_409_AlreadyExists()
    {
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/exists-a.txt", TestData.RandomBytes(4, seed: 5), ct: Ct)) { }
        using (await client.PutContentAsync("/vol/exists-b.txt", TestData.RandomBytes(4, seed: 6), ct: Ct)) { }

        using var response = await client.PostAsJsonAsync("/v1/files/move", new { from = "/vol/exists-a.txt", to = "/vol/exists-b.txt" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Envelope.ReadAsync(response, Ct)).Code.Should().Be("AlreadyExists");
    }

    [Fact]
    public async Task A_REST_put_with_if_none_match_star_on_an_existing_file_still_answers_412()
    {
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/inm.bin", TestData.RandomBytes(4, seed: 7), ct: Ct)) { }

        using var response = await client.PutContentAsync(
            "/vol/inm.bin",
            TestData.RandomBytes(4, seed: 8),
            req => req.Headers.IfNoneMatch.Add(System.Net.Http.Headers.EntityTagHeaderValue.Any),
            Ct);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        (await Envelope.ReadAsync(response, Ct)).Code.Should().Be("PreconditionFailed");
    }

    [Fact]
    public async Task An_S3_put_with_if_none_match_star_on_an_existing_key_still_answers_412()
    {
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        using var s3 = S3TestClient.Create(_factory, accessKeyId, secret);
        await s3.PutBucketAsync("inms3", Ct);
        await s3.PutObjectAsync(new PutObjectRequest { BucketName = "inms3", Key = "k.bin", ContentBody = "one" }, Ct);

        var request = new PutObjectRequest { BucketName = "inms3", Key = "k.bin", ContentBody = "two" };
        request.Headers["If-None-Match"] = "*";
        var act = () => s3.PutObjectAsync(request, Ct);

        var error = (await act.Should().ThrowAsync<AmazonS3Exception>()).Which;
        error.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        error.ErrorCode.Should().Be("PreconditionFailed");
    }
}
