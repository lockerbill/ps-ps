using System.Net;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>Each attempt is bounded by its own timeout (DS §7.4), because the provider client has no
/// <c>HttpClient.Timeout</c>. The timeout covers the token fetch and, for a bodiless request (a Graph call,
/// a redirect follow, a copy-monitor poll, a session probe), the send up to the response headers — never a
/// body a caller is streaming.</summary>
public sealed class OneDriveAttemptTimeoutTests
{
    private const string ItemId = "01ABCDEF!123";

    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);

    private static readonly OneDriveResilienceOptions OnePermit = OneDriveTestClient.NoResilience with
    {
        ConcurrencyLimit = 1,
        QueueLimit = 0,
        AttemptTimeout = Short,
    };

    [Fact(Timeout = 20_000)]
    public async Task A_graph_call_that_never_answers_is_unavailable_and_releases_its_permit()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Hang(OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/x"));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/x"), _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "x", size: 1)));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: OnePermit);

        var hung = async () => await adapter.StatAsync(ProviderPath.Parse("x"), TestContext.Current.CancellationToken);
        var thrown = (await hung.Should().ThrowAsync<StorageUnavailableException>()).Which;
        OneDriveErrors.IsRetryable(thrown).Should().BeTrue();

        (await adapter.StatAsync(ProviderPath.Parse("x"), TestContext.Current.CancellationToken)).Should().NotBeNull("the permit came back");
    }

    [Fact(Timeout = 20_000)]
    public async Task A_token_endpoint_that_never_answers_is_unavailable()
    {
        var handler = new ScriptedHandler();
        handler.Hang(OneDriveTestClient.IsToken);

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: OnePermit);

        var act = async () => await adapter.GetQuotaAsync(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    /// <summary>The redirect to the pre-authenticated download URL goes over the raw client; it is bounded
    /// too.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_download_redirect_that_never_answers_is_unavailable()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Get, $"/items/{ItemId}/content"), _ => OneDriveTestClient.Redirect("https://download.example.test/blob"));
        handler.Hang(request => request.RequestUri?.Host == "download.example.test");

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: OnePermit);

        var act = async () => await adapter.OpenReadAsync(OneDriveRefs.ToRef(ItemId), null, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    [Fact(Timeout = 20_000)]
    public async Task A_download_whose_body_is_slow_is_not_cut_off()
    {
        var payload = new byte[] { 1, 2, 3, 4 };
        var handler = new ScriptedHandler().WithToken();
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Get, $"/items/{ItemId}/content"), _ => OneDriveTestClient.Redirect("https://download.example.test/blob"));
        handler.On(
            request => request.RequestUri?.Host == "download.example.test",
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(payload, Short * 2)) });

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: OnePermit);

        await using var stream = await adapter.OpenReadAsync(OneDriveRefs.ToRef(ItemId), null, TestContext.Current.CancellationToken);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, TestContext.Current.CancellationToken);

        copy.ToArray().Should().Equal(payload);
    }

    [Fact(Timeout = 20_000)]
    public async Task A_simple_put_whose_body_is_slow_is_not_cut_off()
    {
        var payload = new byte[] { 9, 8, 7 };
        var quickXor = new QuickXorHash();
        quickXor.Append(payload);
        var expected = quickXor.FinishBase64();

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/ps-ps/x:/content"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "x", size: payload.Length, quickXor: expected)));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: OnePermit);

        var result = await adapter.PutAsync(
            ProviderPath.Parse("x"), new SlowStream(payload, Short * 2), payload.Length, new PutOptions(), TestContext.Current.CancellationToken);

        result.ProviderHash.Should().Be(expected);
    }

    [Fact(Timeout = 20_000)]
    public async Task The_callers_cancellation_still_surfaces_as_cancellation()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Hang(OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/x"));

        await using var adapter = OneDriveTestClient.Adapter(
            handler, resilience: OnePermit with { AttemptTimeout = TimeSpan.FromSeconds(30) });

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(Short);
        var act = async () => await adapter.StatAsync(ProviderPath.Parse("x"), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
