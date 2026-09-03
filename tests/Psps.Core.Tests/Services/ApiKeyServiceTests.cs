using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

public sealed class ApiKeyServiceTests
{
    [Fact]
    public async Task AuthenticateAsync_accepts_a_freshly_created_key()
    {
        var harness = new ServiceTestHarness();
        var apiKeys = new ApiKeyService(harness.Index, harness.Clock);
        var created = await apiKeys.CreateAsync("ci", ApiScope.Rw, TestContext.Current.CancellationToken);

        var authenticated = await apiKeys.AuthenticateAsync(created.Token, TestContext.Current.CancellationToken);

        authenticated.Should().NotBeNull();
        authenticated!.Id.Should().Be(created.Key.Id);
    }

    [Fact]
    public async Task AuthenticateAsync_returns_null_instead_of_throwing_for_a_corrupt_stored_hash()
    {
        var harness = new ServiceTestHarness();
        var apiKeys = new ApiKeyService(harness.Index, harness.Clock);
        var created = await apiKeys.CreateAsync("ci", ApiScope.Ro, TestContext.Current.CancellationToken);
        var stored = (await apiKeys.ListAsync(TestContext.Current.CancellationToken)).Single();
        stored.Hash = "not-valid-hex";

        var act = () => apiKeys.AuthenticateAsync(created.Token, TestContext.Current.CancellationToken);

        (await act.Should().NotThrowAsync()).Which.Should().BeNull();
    }

    [Fact]
    public async Task AuthenticateAsync_rejects_a_bad_token()
    {
        var harness = new ServiceTestHarness();
        var apiKeys = new ApiKeyService(harness.Index, harness.Clock);
        await apiKeys.CreateAsync("ci", ApiScope.Ro, TestContext.Current.CancellationToken);

        var result = await apiKeys.AuthenticateAsync("psps_wrongwrong_" + new string('a', 43), TestContext.Current.CancellationToken);

        result.Should().BeNull();
    }

    [Fact]
    public async Task AuthenticateAsync_rejects_a_tampered_token_with_a_valid_prefix()
    {
        var harness = new ServiceTestHarness();
        var apiKeys = new ApiKeyService(harness.Index, harness.Clock);
        var created = await apiKeys.CreateAsync("ci", ApiScope.Ro, TestContext.Current.CancellationToken);
        var tampered = created.Token[..^1] + (created.Token[^1] == 'a' ? 'b' : 'a');

        var result = await apiKeys.AuthenticateAsync(tampered, TestContext.Current.CancellationToken);

        result.Should().BeNull();
    }

    [Fact]
    public async Task AuthenticateAsync_rejects_a_revoked_key()
    {
        var harness = new ServiceTestHarness();
        var apiKeys = new ApiKeyService(harness.Index, harness.Clock);
        var created = await apiKeys.CreateAsync("ci", ApiScope.Ro, TestContext.Current.CancellationToken);
        await apiKeys.RevokeAsync(created.Key.Id, TestContext.Current.CancellationToken);

        var result = await apiKeys.AuthenticateAsync(created.Token, TestContext.Current.CancellationToken);

        result.Should().BeNull();
    }

    [Fact]
    public async Task AuthenticateAsync_throttles_LastUsedAt_updates_to_once_per_minute()
    {
        var harness = new ServiceTestHarness();
        var apiKeys = new ApiKeyService(harness.Index, harness.Clock);
        var created = await apiKeys.CreateAsync("ci", ApiScope.Ro, TestContext.Current.CancellationToken);

        await apiKeys.AuthenticateAsync(created.Token, TestContext.Current.CancellationToken);
        var firstStamp = ((ApiKey)(await apiKeys.ListAsync(TestContext.Current.CancellationToken)).Single()).LastUsedAt;

        harness.Clock.Advance(TimeSpan.FromSeconds(30));
        await apiKeys.AuthenticateAsync(created.Token, TestContext.Current.CancellationToken);
        var secondStamp = ((ApiKey)(await apiKeys.ListAsync(TestContext.Current.CancellationToken)).Single()).LastUsedAt;

        secondStamp.Should().Be(firstStamp);

        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        await apiKeys.AuthenticateAsync(created.Token, TestContext.Current.CancellationToken);
        var thirdStamp = ((ApiKey)(await apiKeys.ListAsync(TestContext.Current.CancellationToken)).Single()).LastUsedAt;

        thirdStamp.Should().BeAfter(secondStamp!.Value);
    }

    [Fact]
    public async Task RevokeAsync_throws_NotFound_for_an_unknown_key()
    {
        var harness = new ServiceTestHarness();
        var apiKeys = new ApiKeyService(harness.Index, harness.Clock);

        var act = () => apiKeys.RevokeAsync("k_missing", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }
}
