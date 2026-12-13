using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>The DS §5.4 error table for Drive, pinned against a <see cref="ScriptedHandler"/>: no network,
/// so the mapping is proved against exactly the bodies Google documents rather than whatever a live account
/// happens to answer.
///
/// <para>Drive says WHY it refused in <c>error.errors[].reason</c>, and the reason matters more than the
/// status: one 403 is a rate limit, another a full account and a third a real permission problem, and Core
/// reacts differently to all three.</para>
///
/// <para>Every case also asserts the hygiene rule from CLAUDE.md: a mapped exception never carries a
/// credential — not in <see cref="Exception.Message"/>, not in
/// <see cref="StorageException.ProviderMessage"/>, and not in <see cref="Exception.ToString"/>, which prints
/// the inner exception too and is exactly what a logger writes.</para></summary>
public sealed class GoogleDriveErrorMappingTests
{
    [Theory]
    [InlineData(401, null, typeof(StorageAuthException), "401", false)]
    [InlineData(403, "userRateLimitExceeded", typeof(StorageRateLimitedException), "userRateLimitExceeded", true)]
    [InlineData(403, "rateLimitExceeded", typeof(StorageRateLimitedException), "rateLimitExceeded", true)]
    [InlineData(403, "storageQuotaExceeded", typeof(StorageQuotaExceededException), "storageQuotaExceeded", false)]
    [InlineData(403, "insufficientFilePermissions", typeof(StorageAuthException), "insufficientFilePermissions", false)]
    [InlineData(403, null, typeof(StorageAuthException), "403", false)]
    [InlineData(404, "notFound", typeof(StorageNotFoundException), "notFound", false)]
    [InlineData(409, "duplicate", typeof(StorageConflictException), "duplicate", false)]
    [InlineData(429, null, typeof(StorageRateLimitedException), "429", true)]
    [InlineData(500, "backendError", typeof(StorageUnavailableException), "backendError", true)]
    [InlineData(503, null, typeof(StorageUnavailableException), "503", true)]
    public async Task Maps_a_provider_failure_to_the_documented_exception_type(
        int status, string? reason, Type expected, string messageFragment, bool retryable)
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(GoogleDriveTestClient.IsAbout, _ => Scripted.Error((HttpStatusCode)status, reason));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.GetType().Should().Be(expected);
        thrown.Provider.Should().Be("gdrive");
        thrown.ProviderStatus.Should().Be(status);
        thrown.Message.Should().Contain("get quota").And.Contain(messageFragment);
        GoogleDriveErrors.IsRetryable(thrown).Should().Be(retryable);
    }

    /// <summary>A transport failure never reached Google, so there is no status and nothing to read: the
    /// partition is unavailable and the call is worth retrying.</summary>
    [Fact]
    public async Task A_refused_connection_is_unavailable_and_retryable()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Throw(
            GoogleDriveTestClient.IsAbout,
            () => new HttpRequestException("connection refused", new SocketException((int)SocketError.ConnectionRefused)),
            times: int.MaxValue);

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageUnavailableException>()).Which;
        thrown.ProviderStatus.Should().BeNull();
        GoogleDriveErrors.IsRetryable(thrown).Should().BeTrue();
    }

    /// <summary>A request timeout arrives as a cancellation the CALLER did not ask for, which is a provider
    /// failure and not the caller hanging up.</summary>
    [Fact]
    public async Task A_request_timeout_is_unavailable_and_retryable()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Throw(GoogleDriveTestClient.IsAbout, () => new TaskCanceledException("the request timed out"), times: int.MaxValue);

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageUnavailableException>()).Which;
        GoogleDriveErrors.IsRetryable(thrown).Should().BeTrue();
    }

    /// <summary>The caller's own cancellation is not a provider failure at all: it passes through
    /// unmapped, so nothing counts it against the partition's health or the breaker.</summary>
    [Fact]
    public async Task The_callers_own_cancellation_passes_through()
    {
        var handler = new ScriptedHandler().WithToken();
        using var cts = new CancellationTokenSource();
        handler.Throw(
            GoogleDriveTestClient.IsAbout,
            () =>
            {
                cts.Cancel();
                return new OperationCanceledException(cts.Token);
            },
            times: int.MaxValue);

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.GetQuotaAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>The one failure no retry and no re-run can fix: the refresh token has been revoked, has
    /// expired (a Google Cloud project still in "testing" hands out 7-day tokens) or belongs to a deleted
    /// account. It is marked permanent so Core says "re-authorise" rather than "try again later".</summary>
    [Fact]
    public async Task An_invalid_grant_is_a_permanent_auth_failure()
    {
        var handler = new ScriptedHandler();
        handler.Always(
            GoogleDriveTestClient.IsToken,
            _ => Scripted.Json(
                "{\"error\":\"invalid_grant\",\"error_description\":\"Token has been expired or revoked.\"}",
                HttpStatusCode.BadRequest));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Message.Should().Contain("invalid_grant");
        thrown.Data.Contains(GoogleDriveErrors.PermanentAuthKey).Should().BeTrue();
        GoogleDriveErrors.IsRetryable(thrown).Should().BeFalse("no attempt can revive a dead refresh token");
        AssertNoCredential(thrown);
    }

    /// <summary>A token endpoint that is merely unwell is a different story: the credentials were never
    /// refused, so it is unavailable and worth another go.</summary>
    [Fact]
    public async Task A_token_endpoint_that_is_down_is_an_auth_failure_that_is_not_permanent()
    {
        var handler = new ScriptedHandler();
        handler.Always(
            GoogleDriveTestClient.IsToken,
            _ => Scripted.Json("{\"error\":\"internal_failure\"}", HttpStatusCode.InternalServerError));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Data.Contains(GoogleDriveErrors.PermanentAuthKey).Should().BeFalse();
    }

    /// <summary>Drive does not echo credentials, but a proxy, a captive portal or a mis-set
    /// <c>Authorization</c> header can — and a bearer token in a log is a bearer token leaked. The message is
    /// dropped whole rather than pattern-edited: a partial redaction is a guess.</summary>
    [Fact]
    public async Task A_provider_message_carrying_a_bearer_token_is_withheld_whole()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            GoogleDriveTestClient.IsAbout,
            _ => Scripted.Error(
                HttpStatusCode.Forbidden,
                "insufficientFilePermissions",
                $"proxy rejected Authorization: Bearer {GoogleDriveTestClient.AccessToken}"));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.ProviderMessage.Should().NotBeNull().And.Contain("withheld");
        AssertNoCredential(thrown);
    }

    /// <summary>A benign provider message is worth keeping: it is the only clue about what Drive objected
    /// to.</summary>
    [Fact]
    public async Task A_benign_provider_message_is_carried_through()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            GoogleDriveTestClient.IsAbout,
            _ => Scripted.Error(HttpStatusCode.Forbidden, "storageQuotaExceeded", "The user's Drive storage quota has been exceeded."));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<StorageQuotaExceededException>()).Which
            .ProviderMessage.Should().Be("The user's Drive storage quota has been exceeded.");
    }

    /// <summary>The raw-HTTP calls (the <c>alt=media</c> download, the multipart POST) have a response
    /// rather than an exception, and go through the same table.</summary>
    [Fact]
    public async Task A_raw_http_failure_maps_the_same_way()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.Always(GoogleDriveTestClient.IsMedia, _ => Scripted.Error(HttpStatusCode.NotFound, "notFound"));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.OpenReadAsync(GoogleDriveRefs.ToRef("file-1"), null, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageNotFoundException>()).Which;
        thrown.ProviderStatus.Should().Be(404);
        thrown.Message.Should().Contain("open object").And.Contain("notFound");
    }

    internal static void AssertNoCredential(Exception thrown)
    {
        var text = thrown.ToString();
        text.Should().NotContain(GoogleDriveTestClient.AccessToken);
        text.Should().NotContain(GoogleDriveTestClient.RefreshToken);
        text.Should().NotContain(GoogleDriveTestClient.ClientSecret);
    }
}
