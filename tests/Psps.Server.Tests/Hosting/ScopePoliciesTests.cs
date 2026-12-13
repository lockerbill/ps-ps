using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Domain;
using Psps.Server.Hosting;
using Psps.Server.Metrics;

namespace Psps.Server.Tests.Hosting;

/// <summary>One scope check (DS §9.2, M12 carry 28): <see cref="ScopeRequirement.IsSatisfiedBy"/> is what
/// both the scope policies and the <c>/metrics</c> policy ask, so the two can never disagree about who holds
/// <c>ro</c>.</summary>
public sealed class ScopePoliciesTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Theory]
    [InlineData("ro", ApiScope.Ro, true)]
    [InlineData("ro", ApiScope.Rw, false)]
    [InlineData("ro", ApiScope.Admin, false)]
    [InlineData("rw", ApiScope.Ro, true)]
    [InlineData("rw", ApiScope.Rw, true)]
    [InlineData("rw", ApiScope.Admin, false)]
    [InlineData("admin", ApiScope.Ro, true)]
    [InlineData("admin", ApiScope.Rw, true)]
    [InlineData("admin", ApiScope.Admin, true)]
    [InlineData("superuser", ApiScope.Ro, false)]
    [InlineData("Admin", ApiScope.Ro, false)]
    [InlineData("", ApiScope.Ro, false)]
    [InlineData(null, ApiScope.Ro, false)]
    public void IsSatisfiedBy_orders_ro_rw_admin(string? claim, ApiScope minimum, bool expected)
    {
        ScopeRequirement.IsSatisfiedBy(Principal(claim, authenticated: true), minimum).Should().Be(expected);
    }

    [Fact]
    public void IsSatisfiedBy_needs_an_authenticated_caller()
    {
        ScopeRequirement.IsSatisfiedBy(Principal("admin", authenticated: false), ApiScope.Ro)
            .Should().BeFalse("a scope claim on an identity no scheme vouched for is nobody's scope");
    }

    /// <summary>The <c>metrics</c> policy (anonymous access off) and the <c>ro</c> policy answer every
    /// principal alike; over HTTP an <c>rw</c> key reads <c>/metrics</c>, and a caller whose scope claim
    /// means nothing does not.</summary>
    [Fact]
    public async Task Metrics_access_uses_the_same_check()
    {
        var ct = TestContext.Current.CancellationToken;
        var authorization = _factory.Services.GetRequiredService<IAuthorizationService>();
        ClaimsPrincipal[] principals =
        [
            Principal("ro", authenticated: true),
            Principal("rw", authenticated: true),
            Principal("admin", authenticated: true),
            Principal("superuser", authenticated: true),
            Principal(null, authenticated: true),
            Principal("admin", authenticated: false),
            new ClaimsPrincipal(new ClaimsIdentity()),
        ];

        foreach (var principal in principals)
        {
            var metrics = await authorization.AuthorizeAsync(principal, null, MetricsEndpoints.PolicyName);
            var readOnly = await authorization.AuthorizeAsync(principal, null, ScopePolicies.ReadOnly);
            metrics.Succeeded.Should().Be(
                readOnly.Succeeded,
                "scope claim {0}, authenticated {1}",
                principal.FindFirst(PspsClaimTypes.Scope)?.Value ?? "(none)",
                principal.Identity?.IsAuthenticated);
        }

        using (var rw = _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Rw)))
        using (var response = await rw.GetAsync("/metrics", ct))
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var garbage = await ScrapeAsAsync(Principal("superuser", authenticated: false), ct);
        garbage.Should().Be(StatusCodes.Status401Unauthorized, "a scope claim that names no scope is no key at all");

        var unvouched = await ScrapeAsAsync(Principal("admin", authenticated: false), ct);
        unvouched.Should().Be(StatusCodes.Status401Unauthorized, "no authentication scheme vouched for the claim");
    }

    private async Task<int> ScrapeAsAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var context = await _factory.SendRawAsync(
            http =>
            {
                http.Request.Method = HttpMethods.Get;
                http.Request.Scheme = "https";
                http.Request.Path = "/metrics";
                http.User = user;
            },
            ct);
        return context.Response.StatusCode;
    }

    private static ClaimsPrincipal Principal(string? scope, bool authenticated)
    {
        var claims = scope is null ? [] : new[] { new Claim(PspsClaimTypes.Scope, scope) };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticated ? "Test" : null));
    }
}
