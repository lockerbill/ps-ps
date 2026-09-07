using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using NSubstitute;
using Polly.CircuitBreaker;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.S3;

/// <summary>The DS §5.4 error table, pinned against a fake <see cref="IAmazonS3"/>: no network, no Docker,
/// so the mapping is proved independently of whatever MinIO happens to answer.
///
/// <para>Every case also asserts the hygiene rule from CLAUDE.md: a mapped exception never carries the
/// request's credentials — not in <see cref="Exception.Message"/>, not in
/// <see cref="StorageException.ProviderMessage"/>, and not in <see cref="Exception.ToString"/> (which prints
/// the inner exception too, and is exactly what a logger writes). The fake's failures therefore carry a
/// realistic AWS signature-failure body, which echoes the signed request back at the caller.</para></summary>
public sealed class S3ErrorMappingTests
{
    /// <summary>The adapter itself never sees credentials — it is handed a configured client — so the only
    /// route by which one can reach a mapped exception is the provider's own message. These are the strings
    /// planted in it.</summary>
    private const string LeakKey = "AKIA-LEAKTEST";
    private const string LeakSecret = "sekrit-LEAKTEST";

    private const string CredentialEcho =
        "The request signature we calculated does not match the signature you provided. " +
        "Authorization: AWS4-HMAC-SHA256 Credential=" + LeakKey + "/20260907/us-east-1/s3/aws4_request, " +
        "SignedHeaders=host;x-amz-date, Signature=deadbeef (secretAccessKey=" + LeakSecret + ")";

    /// <summary>One attempt, no backoff, a breaker that cannot trip inside a single test: the mapping is
    /// what is under test here, not the pipeline.</summary>
    /// <summary>Polly validates <c>BreakDuration</c> against a 500 ms floor, so that is the shortest a
    /// fast-running resilience test can use.</summary>
    internal static readonly TimeSpan MinBreakDuration = TimeSpan.FromMilliseconds(500);

    private static readonly S3ResilienceOptions NoResilience =
        new(MaxAttempts: 1, TimeSpan.Zero, TimeSpan.Zero, ConcurrencyLimit: 16, BreakerFailures: 1000, MinBreakDuration);

    [Theory]
    [InlineData("NoSuchKey", 404, typeof(StorageNotFoundException), "NoSuchKey")]
    [InlineData("AccessDenied", 403, typeof(StorageAuthException), "AccessDenied")]
    [InlineData("InvalidAccessKeyId", 403, typeof(StorageAuthException), "InvalidAccessKeyId")]
    [InlineData("SignatureDoesNotMatch", 403, typeof(StorageAuthException), "SignatureDoesNotMatch")]
    [InlineData("SlowDown", 503, typeof(StorageRateLimitedException), "SlowDown")]
    [InlineData("", 429, typeof(StorageRateLimitedException), "429")]
    [InlineData("NoSuchBucket", 404, typeof(StorageUnavailableException), "bucket")]
    [InlineData("InternalError", 500, typeof(StorageUnavailableException), "InternalError")]
    [InlineData("RequestTimeout", 400, typeof(StorageUnavailableException), "RequestTimeout")]
    // Clock skew is not transient: every retry re-signs with the same wrong clock, so it is a plain
    // StorageException (not retryable) rather than "unavailable".
    [InlineData("RequestTimeTooSkewed", 403, typeof(StorageException), "RequestTimeTooSkewed")]
    [InlineData("QuotaExceeded", 403, typeof(StorageQuotaExceededException), "QuotaExceeded")]
    [InlineData("EntityTooSmall", 400, typeof(StorageException), "EntityTooSmall")]
    public async Task Maps_a_provider_failure_to_the_documented_exception_type(
        string errorCode, int statusCode, Type expected, string messageFragment)
    {
        var client = Substitute.For<IAmazonS3>();
        var failure = S3Failure(errorCode, statusCode);
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ => throw failure);

        // A 404 on the object sends StatAsync on to its folder probe; failing that the same way is what a
        // real provider does, and it is what makes the not-found row observable as a throw rather than null.
        client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns<Task<ListObjectsV2Response>>(_ => throw failure);

        await using var adapter = Adapter(client);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("dir/file.bin"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.GetType().Should().Be(expected);
        thrown.Provider.Should().Be("s3");
        thrown.Message.Should().Contain(messageFragment);
        thrown.ProviderStatus.Should().Be(statusCode);
        AssertNoCredentialsLeaked(thrown);

        if (thrown is StorageAuthException)
        {
            thrown.InnerException.Should().BeNull(
                "an auth failure drops the SDK exception whole: ToString() prints the inner exception, and PspsExceptionHandler logs ToString()");
        }
    }

    [Fact]
    public async Task A_transport_failure_becomes_StorageUnavailableException()
    {
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ => throw new HttpRequestException("connection reset"));

        await using var adapter = Adapter(client);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("dir/file.bin"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageUnavailableException>()).Which;
        thrown.Message.Should().Contain(nameof(HttpRequestException));
        thrown.ProviderStatus.Should().BeNull();
        AssertNoCredentialsLeaked(thrown);
    }

    [Fact]
    public async Task An_open_circuit_becomes_StorageUnavailableException()
    {
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ => throw new BrokenCircuitException());

        await using var adapter = Adapter(client);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("dir/file.bin"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageUnavailableException>()).Which;
        thrown.Message.Should().Contain("circuit");
        AssertNoCredentialsLeaked(thrown);
    }

    /// <summary>The caller's own cancellation is not a provider failure: it must come back as it went in, so
    /// Core can tell "the client hung up" from "the provider is down".</summary>
    [Fact]
    public async Task The_callers_cancellation_is_rethrown_unchanged()
    {
        using var cts = new CancellationTokenSource();
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });

        await using var adapter = Adapter(client);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("dir/file.bin"), cts.Token);

        var thrown = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        thrown.Should().NotBeOfType<StorageException>();
    }

    /// <summary>A cancellation the caller did not ask for is the SDK's own request timeout, i.e. a provider
    /// failure (DS §5.4).</summary>
    [Fact]
    public async Task A_cancellation_that_is_not_the_callers_becomes_StorageUnavailableException()
    {
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ => throw new TaskCanceledException("the request timed out"));

        await using var adapter = Adapter(client);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("dir/file.bin"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageUnavailableException>()).Which.Message
            .Should().Contain(nameof(TaskCanceledException));
    }

    /// <summary>AWS answers a signature failure by echoing the canonical request, which contains the access
    /// key id — a secret config field. An auth failure therefore names the provider's error code and nothing
    /// else, whatever the body said.</summary>
    [Fact]
    public async Task An_auth_failure_never_carries_the_provider_message()
    {
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ => throw new AmazonS3Exception(
                "Access Denied for arn:aws:iam::1234:user/bob", ErrorType.Sender, "AccessDenied", "req-7", HttpStatusCode.Forbidden));

        await using var adapter = Adapter(client);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("dir/file.bin"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.ProviderMessage.Should().BeNull();
        thrown.Message.Should().Be("stat object failed: AccessDenied.");
        thrown.ProviderStatus.Should().Be(403, "the status and the code are what diagnoses a credential problem");

        // Even for this benign-looking body: the SDK exception is dropped unconditionally on the auth path,
        // because ToString() prints the inner exception and that is what the server's exception handler logs.
        thrown.InnerException.Should().BeNull();
    }

    /// <summary>The hygiene rule on its own, in the one place it actually bites: a body that echoes the
    /// signed request is withheld whole — including from the inner exception, because
    /// <see cref="Exception.ToString"/> prints that and a logger prints <c>ToString</c>.</summary>
    [Fact]
    public async Task A_provider_message_that_echoes_the_signed_request_is_withheld()
    {
        var client = Substitute.For<IAmazonS3>();
        var failure = S3Failure("InvalidRequest", 400);
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ => throw failure);

        await using var adapter = Adapter(client);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("dir/file.bin"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        AssertNoCredentialsLeaked(thrown);
        thrown.ProviderMessage.Should().NotBeNullOrEmpty();
        thrown.InnerException.Should().BeNull("the SDK exception's own message would be printed by ToString()");
    }

    /// <summary>A benign provider message is still worth keeping: it is the only clue about what the
    /// provider objected to.</summary>
    [Fact]
    public async Task A_benign_provider_message_is_kept()
    {
        var client = Substitute.For<IAmazonS3>();
        var failure = new AmazonS3Exception(
            "Your proposed upload is smaller than the minimum allowed size", ErrorType.Sender, "EntityTooSmall", "req-9", HttpStatusCode.BadRequest);
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ => throw failure);

        await using var adapter = Adapter(client);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("dir/file.bin"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.ProviderMessage.Should().Be("Your proposed upload is smaller than the minimum allowed size");
        thrown.InnerException.Should().BeSameAs(failure);
    }

    internal static S3Adapter Adapter(
        IAmazonS3 client,
        S3ResilienceOptions? resilience = null,
        S3Limits? limits = null,
        string rootPrefix = "ps-ps/") =>
        new(client, "bucket", rootPrefix, 1L << 40, storageClass: null, limits ?? S3Limits.Default, resilience ?? NoResilience);

    internal static AmazonS3Exception S3Failure(string errorCode, int statusCode) =>
        new(CredentialEcho, ErrorType.Sender, errorCode, "req-1", (HttpStatusCode)statusCode);

    internal static void AssertNoCredentialsLeaked(StorageException ex)
    {
        foreach (var text in new[] { ex.Message, ex.ProviderMessage ?? "", ex.ToString() })
        {
            text.Should().NotContain(LeakKey);
            text.Should().NotContain(LeakSecret);
        }
    }
}
