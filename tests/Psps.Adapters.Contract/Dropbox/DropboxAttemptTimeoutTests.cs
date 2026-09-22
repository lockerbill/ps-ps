using System.Net;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>Each attempt is bounded by its own timeout (DS §7.5), because the provider client has no
/// <c>HttpClient.Timeout</c> (it would cut off a slow upload's body). The timeout covers the token fetch and,
/// for a replayable request, the send up to the response headers — never a body a caller is streaming.</summary>
public sealed class DropboxAttemptTimeoutTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);

    /// <summary>One permit, nowhere to queue: a hung call that kept its permit would make the next call
    /// "queue is full".</summary>
    private static readonly DropboxResilienceOptions OnePermit = DropboxTestClient.NoResilience with
    {
        ConcurrencyLimit = 1,
        QueueLimit = 0,
        AttemptTimeout = Short,
    };

    [Fact(Timeout = 20_000)]
    public async Task An_rpc_that_never_answers_is_unavailable_and_releases_its_permit()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Hang(DropboxTestClient.IsRpc("files/get_metadata"));
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json(DropboxTestClient.FileJson("id:X", "x", 1)));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: OnePermit);

        var hung = async () => await adapter.StatAsync(ProviderPath.Parse("x"), TestContext.Current.CancellationToken);
        var thrown = (await hung.Should().ThrowAsync<StorageUnavailableException>()).Which;
        DropboxErrors.IsRetryable(thrown).Should().BeTrue("an attempt timeout is an outage, not an answer");

        (await adapter.StatAsync(ProviderPath.Parse("x"), TestContext.Current.CancellationToken)).Should().NotBeNull("the permit came back");
    }

    /// <summary>The token endpoint shares the client, so it is inside the same bound.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_token_endpoint_that_never_answers_is_unavailable()
    {
        var handler = new ScriptedHandler();
        handler.Hang(DropboxTestClient.IsToken);

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: OnePermit);

        var act = async () => await adapter.GetQuotaAsync(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    [Fact(Timeout = 20_000)]
    public async Task A_download_whose_body_is_slow_is_not_cut_off()
    {
        var payload = new byte[] { 1, 2, 3, 4 };
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/download"),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(payload, Short * 2)) });

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: OnePermit);

        await using var stream = await adapter.OpenReadAsync(DropboxRefs.ToRef("id:X"), null, TestContext.Current.CancellationToken);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, TestContext.Current.CancellationToken);

        copy.ToArray().Should().Equal(payload);
    }

    /// <summary>An upload's body is the caller's, and moving it may take as long as the line needs.</summary>
    [Fact(Timeout = 20_000)]
    public async Task An_upload_whose_body_is_slow_is_not_cut_off()
    {
        var payload = new byte[] { 9, 8, 7 };
        var hash = new Psps.Core.Hashing.DropboxContentHash();
        hash.Append(payload);
        var contentHash = hash.FinishHex();

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/upload"),
            _ => Scripted.Json(DropboxTestClient.FileJson("id:X", "x", payload.Length, contentHash: contentHash)));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: OnePermit);

        var result = await adapter.PutAsync(
            ProviderPath.Parse("x"), new SlowStream(payload, Short * 2), payload.Length, new PutOptions(), TestContext.Current.CancellationToken);

        result.ProviderHash.Should().Be(contentHash);
    }

    [Fact(Timeout = 20_000)]
    public async Task The_callers_cancellation_still_surfaces_as_cancellation()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Hang(DropboxTestClient.IsRpc("files/get_metadata"));

        await using var adapter = DropboxTestClient.Adapter(
            handler, resilience: OnePermit with { AttemptTimeout = TimeSpan.FromSeconds(30) });

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(Short);
        var act = async () => await adapter.StatAsync(ProviderPath.Parse("x"), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
