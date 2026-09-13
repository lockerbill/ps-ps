using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>The pending-OAuth states (DS §7.3, ADR-0020): unguessable, single use, and good for ten
/// minutes.</summary>
public sealed class OAuthStateStoreTests
{
    [Fact]
    public void Create_returns_a_43_character_base64url_state()
    {
        var store = new OAuthStateStore(new FakeClock());

        var pending = store.Create("gdrive", "http://127.0.0.1:1234/callback/", null, null);

        pending.State.Should().HaveLength(43, "32 random bytes, base64url, unpadded");
        pending.State.Should().MatchRegex("^[A-Za-z0-9_-]+$");
        pending.ProviderKind.Should().Be("gdrive");
        pending.RedirectUri.Should().Be("http://127.0.0.1:1234/callback/");
        pending.ExpiresAt.Should().Be(new FakeClock().UtcNow + OAuthStateStore.Ttl);
    }

    [Fact]
    public void Create_returns_a_different_state_every_time()
    {
        var store = new OAuthStateStore(new FakeClock());

        var states = Enumerable.Range(0, 50).Select(_ => store.Create("gdrive", "http://127.0.0.1:1/callback/", null, null).State);

        states.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Take_returns_the_pending_flow_once_and_then_nothing()
    {
        var store = new OAuthStateStore(new FakeClock());
        var config = new JsonObject { ["clientId"] = "cid" };
        var pending = store.Create("gdrive", "http://127.0.0.1:1234/callback/", "p_1", config);

        var taken = store.Take(pending.State);

        taken.Should().NotBeNull();
        taken!.PartitionId.Should().Be("p_1");
        taken.PartialConfig.Should().BeSameAs(config);
        store.Take(pending.State).Should().BeNull("a state is single use");
    }

    [Fact]
    public void Take_of_an_unknown_state_is_null()
    {
        var store = new OAuthStateStore(new FakeClock());

        store.Take("not-a-state").Should().BeNull();
        store.Take("").Should().BeNull();
    }

    [Fact]
    public void Take_of_an_expired_state_is_null()
    {
        var clock = new FakeClock();
        var store = new OAuthStateStore(clock);
        var pending = store.Create("gdrive", "http://127.0.0.1:1234/callback/", null, null);

        clock.Advance(TimeSpan.FromMinutes(11));

        store.Take(pending.State).Should().BeNull();
    }

    [Fact]
    public void Create_prunes_states_that_have_already_expired()
    {
        var clock = new FakeClock();
        var store = new OAuthStateStore(clock);
        var stale = store.Create("gdrive", "http://127.0.0.1:1234/callback/", null, null);

        clock.Advance(TimeSpan.FromMinutes(11));
        var fresh = store.Create("gdrive", "http://127.0.0.1:1234/callback/", null, null);

        store.Take(stale.State).Should().BeNull();
        store.Take(fresh.State).Should().NotBeNull();
    }
}
