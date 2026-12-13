using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>Each attempt is bounded by its own timeout (DS §7.5), because the provider client has no
/// <c>HttpClient.Timeout</c> (it would cut off a slow upload's body). The timeout covers the token fetch and,
/// for a replayable request, the send up to the response headers — never a body a caller is streaming.
///
/// <para>Every timer here runs on a <see cref="FakeTimeProvider"/> the test moves by hand. The timeout is a
/// whole minute — longer than each fact's own hang guard — so a fact that passes cannot have waited it out on
/// the wall clock.</para></summary>
public sealed class DropboxAttemptTimeoutTests
{
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromMinutes(1);

    /// <summary>One permit, nowhere to queue: a hung call that kept its permit would make the next call
    /// "queue is full".</summary>
    private static readonly DropboxResilienceOptions OnePermit = DropboxTestClient.NoResilience with
    {
        ConcurrencyLimit = 1,
        QueueLimit = 0,
        AttemptTimeout = AttemptTimeout,
    };

    [Fact(Timeout = 20_000)]
    public async Task An_rpc_that_never_answers_is_unavailable_and_releases_its_permit()
    {
        var time = new FakeTimeProvider();
        var handler = new ScriptedHandler().WithToken();
        handler.Hang(DropboxTestClient.IsRpc("files/get_metadata"), out var hung);
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json(DropboxTestClient.FileJson("id:X", "x", 1)));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: OnePermit, clientTimeProvider: time);

        var pending = adapter.StatAsync(ProviderPath.Parse("x"), TestContext.Current.CancellationToken);
        await hung;
        time.Advance(AttemptTimeout);

        var act = async () => await pending;
        var thrown = (await act.Should().ThrowAsync<StorageUnavailableException>()).Which;
        DropboxErrors.IsRetryable(thrown).Should().BeTrue("an attempt timeout is an outage, not an answer");

        (await adapter.StatAsync(ProviderPath.Parse("x"), TestContext.Current.CancellationToken)).Should().NotBeNull("the permit came back");
    }

    /// <summary>The token endpoint shares the client, so it is inside the same bound.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_token_endpoint_that_never_answers_is_unavailable()
    {
        var time = new FakeTimeProvider();
        var handler = new ScriptedHandler();
        handler.Hang(DropboxTestClient.IsToken, out var hung);

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: OnePermit, clientTimeProvider: time);

        var pending = adapter.GetQuotaAsync(TestContext.Current.CancellationToken);
        await hung;
        time.Advance(AttemptTimeout);

        var act = async () => await pending;
        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    [Fact(Timeout = 20_000)]
    public async Task A_download_whose_body_is_slow_is_not_cut_off()
    {
        var time = new FakeTimeProvider();
        var payload = new byte[] { 1, 2, 3, 4 };
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/download"),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(payload, time, AttemptTimeout * 2)) });

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: OnePermit, clientTimeProvider: time);

        await using var stream = await adapter.OpenReadAsync(DropboxRefs.ToRef("id:X"), null, TestContext.Current.CancellationToken);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, TestContext.Current.CancellationToken);

        copy.ToArray().Should().Equal(payload);
    }

    /// <summary>An upload's body is the caller's, and moving it may take as long as the line needs.</summary>
    [Fact(Timeout = 20_000)]
    public async Task An_upload_whose_body_is_slow_is_not_cut_off()
    {
        var time = new FakeTimeProvider();
        var payload = new byte[] { 9, 8, 7 };
        var hash = new Psps.Core.Hashing.DropboxContentHash();
        hash.Append(payload);
        var contentHash = hash.FinishHex();

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/upload"),
            _ => Scripted.Json(DropboxTestClient.FileJson("id:X", "x", payload.Length, contentHash: contentHash)));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: OnePermit, clientTimeProvider: time);

        var result = await adapter.PutAsync(
            ProviderPath.Parse("x"), new SlowStream(payload, time, AttemptTimeout * 2), payload.Length, new PutOptions(), TestContext.Current.CancellationToken);

        result.ProviderHash.Should().Be(contentHash);
    }

    [Fact(Timeout = 20_000)]
    public async Task The_callers_cancellation_still_surfaces_as_cancellation()
    {
        var time = new FakeTimeProvider();
        var handler = new ScriptedHandler().WithToken();
        handler.Hang(DropboxTestClient.IsRpc("files/get_metadata"), out var hung);

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: OnePermit, clientTimeProvider: time);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = adapter.StatAsync(ProviderPath.Parse("x"), cts.Token);
        await hung;
        await cts.CancelAsync();

        var act = async () => await pending;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
