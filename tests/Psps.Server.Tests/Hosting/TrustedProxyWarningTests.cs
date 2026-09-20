using FluentAssertions;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Hosting;

/// <summary>FS §18, DS §9.4: <c>X-Forwarded-*</c> is honoured only for an address in
/// <c>server.trustedProxies</c>, so behind a reverse proxy with that list empty every <c>/s/{token}</c>
/// request keys to the proxy and the per-IP share limit becomes one global budget. That is a security
/// control degrading in silence, so <c>StartupInitializer</c> says so once, when <c>server.publicUrl</c> is
/// set — the setting that says clients do not reach this server directly.
///
/// <para><see cref="CapturingLogSink.Shared"/> is process-wide and other classes start hosts of their own in
/// parallel, several of them with a <c>publicUrl</c> and no proxies. So each case here gives its host a
/// publicUrl nothing else uses and asserts on THAT string, which the warning carries as a property: a
/// deterministic assertion about this host rather than about whatever else the run was doing.</para></summary>
public sealed class TrustedProxyWarningTests
{
    private const string Fragment = "server.trustedProxies is empty";

    [Fact]
    public async Task A_public_url_with_no_trusted_proxies_is_announced_at_startup()
    {
        const string PublicUrl = "https://proxy-warning-announced.example";
        var mark = CapturingLogSink.Shared.Mark();

        await using var factory = await PspsFactory.CreateAsync(o => o.ExtraConfig["Server:PublicUrl"] = PublicUrl);

        factory.DataDir.Should().NotBeNullOrEmpty("the host started");
        var logged = CapturingLogSink.Shared.TextSince(mark);
        logged.Should().Contain(Fragment);
        logged.Should().Contain(PublicUrl, "the warning names the server it is about");
    }

    [Fact]
    public async Task Naming_a_trusted_proxy_silences_it()
    {
        const string PublicUrl = "https://proxy-warning-silenced.example";
        var mark = CapturingLogSink.Shared.Mark();

        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.ExtraConfig["Server:PublicUrl"] = PublicUrl;
            o.ExtraConfig["Server:TrustedProxies:0"] = "127.0.0.1";
        });

        factory.DataDir.Should().NotBeNullOrEmpty("the host started");
        CapturingLogSink.Shared.TextSince(mark).Should().NotContain(PublicUrl);
    }
}
