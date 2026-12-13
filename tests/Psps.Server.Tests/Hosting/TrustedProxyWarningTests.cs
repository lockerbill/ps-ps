using FluentAssertions;

namespace Psps.Server.Tests.Hosting;

/// <summary>FS §18, DS §9.4: <c>X-Forwarded-*</c> is honoured only for an address in
/// <c>server.trustedProxies</c>, so behind a reverse proxy with that list empty every <c>/s/{token}</c>
/// request keys to the proxy and the per-IP share limit becomes one global budget. That is a security
/// control degrading in silence, so <c>StartupInitializer</c> says so once, when <c>server.publicUrl</c> is
/// set — the setting that says clients do not reach this server directly.
///
/// <para>Each <see cref="PspsFactory"/> owns its own <see cref="Support.CapturingLogSink"/>
/// (<see cref="PspsFactory.Logs"/>), so a fact here reads only what ITS host logged — no mark before the
/// factory exists is needed, and no other class's host (even one built concurrently) can add or remove a
/// line from it. Each case still gives its host a <c>publicUrl</c> nothing else uses, so the assertion names
/// exactly the line this test provoked rather than "a" line that happens to contain the fragment.</para></summary>
public sealed class TrustedProxyWarningTests
{
    private const string Fragment = "server.trustedProxies is empty";

    [Fact]
    public async Task A_public_url_with_no_trusted_proxies_is_announced_at_startup()
    {
        const string PublicUrl = "https://proxy-warning-announced.example";

        await using var factory = await PspsFactory.CreateAsync(o => o.ExtraConfig["Server:PublicUrl"] = PublicUrl);

        var logged = factory.Logs.TextSince(0);
        logged.Should().Contain(Fragment);
        logged.Should().Contain(PublicUrl, "the warning names the server it is about");
    }

    [Fact]
    public async Task Naming_a_trusted_proxy_silences_it()
    {
        const string PublicUrl = "https://proxy-warning-silenced.example";

        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.ExtraConfig["Server:PublicUrl"] = PublicUrl;
            o.ExtraConfig["Server:TrustedProxies:0"] = "127.0.0.1";
        });

        factory.Logs.TextSince(0).Should().NotContain(PublicUrl);
    }

    /// <summary>The failing test for the per-host sink itself (task-1-brief.md step 3): two hosts built in
    /// one process, each logging its own distinctive line, and each host's own capture seeing only its own.
    /// Before the fix this could not even be expressed — <c>PspsFactory</c> had no <c>Logs</c> of its own,
    /// only the process-wide <c>CapturingLogSink.Shared</c> every host fed and every test read from
    /// indiscriminately.</summary>
    [Fact]
    public async Task Two_hosts_each_see_only_their_own_log_lines()
    {
        const string FirstUrl = "https://proxy-warning-host-a.example";
        const string SecondUrl = "https://proxy-warning-host-b.example";

        await using var first = await PspsFactory.CreateAsync(o => o.ExtraConfig["Server:PublicUrl"] = FirstUrl);
        await using var second = await PspsFactory.CreateAsync(o => o.ExtraConfig["Server:PublicUrl"] = SecondUrl);

        var firstLog = first.Logs.TextSince(0);
        var secondLog = second.Logs.TextSince(0);

        firstLog.Should().Contain(FirstUrl);
        firstLog.Should().NotContain(SecondUrl, "the second host's own line must not leak into the first host's capture");

        secondLog.Should().Contain(SecondUrl);
        secondLog.Should().NotContain(FirstUrl, "the first host's own line must not leak into the second host's capture");
    }
}
