using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Psps.Core.Domain;

namespace Psps.Server.Hosting;

/// <summary>Claim types set on the <see cref="System.Security.Claims.ClaimsPrincipal"/> by
/// <see cref="ApiKeyAuthenticationHandler"/> (contracts.md "Auth"): <c>sub</c> = key id, <c>name</c> = key
/// name, <c>scope</c> = <c>ro|rw|admin</c>, plus <c>prefix</c> (not part of the contract, used only to enrich
/// request logging with the key's public prefix — never the key itself).</summary>
public static class PspsClaimTypes
{
    public const string Sub = "sub";
    public const string Name = "name";
    public const string Scope = "scope";
    public const string Prefix = "prefix";
}

/// <summary>Maps <see cref="ApiScope"/> to/from its FS §12.1 wire text ("ro"/"rw"/"admin").</summary>
public static class ScopeText
{
    public static string ToText(ApiScope scope) => scope switch
    {
        ApiScope.Ro => "ro",
        ApiScope.Rw => "rw",
        ApiScope.Admin => "admin",
        _ => scope.ToString().ToLowerInvariant(),
    };

    public static bool TryParse(string? text, out ApiScope scope)
    {
        switch (text)
        {
            case "ro":
                scope = ApiScope.Ro;
                return true;
            case "rw":
                scope = ApiScope.Rw;
                return true;
            case "admin":
                scope = ApiScope.Admin;
                return true;
            default:
                scope = default;
                return false;
        }
    }
}

/// <summary>A policy requirement satisfied by any authenticated caller whose <c>scope</c> claim is at least
/// <see cref="MinimumScope"/> (admin ⊇ rw ⊇ ro, DS §9.2).</summary>
public sealed class ScopeRequirement(ApiScope minimumScope) : IAuthorizationRequirement
{
    public ApiScope MinimumScope { get; } = minimumScope;

    /// <summary>THE scope check: <paramref name="user"/> is authenticated and its <c>scope</c> claim names a
    /// scope (<see cref="ScopeText.TryParse"/>) of at least <paramref name="minimum"/>. Every handler that
    /// asks "does this caller hold scope X" asks this — <see cref="ScopeAuthorizationHandler"/> and the
    /// <c>/metrics</c> policy's <c>MetricsAccessHandler</c> — so they cannot drift apart. A claim that names
    /// no scope, or one on an identity no authentication scheme vouched for, satisfies nothing.</summary>
    public static bool IsSatisfiedBy(ClaimsPrincipal user, ApiScope minimum)
    {
        ArgumentNullException.ThrowIfNull(user);

        return user.Identity?.IsAuthenticated == true
            && ScopeText.TryParse(user.FindFirst(PspsClaimTypes.Scope)?.Value, out var scope)
            && scope >= minimum;
    }
}

public sealed class ScopeAuthorizationHandler : AuthorizationHandler<ScopeRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ScopeRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requirement);

        if (ScopeRequirement.IsSatisfiedBy(context.User, requirement.MinimumScope))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

public static class ScopePolicies
{
    public const string ReadOnly = "ro";
    public const string ReadWrite = "rw";
    public const string Admin = "admin";

    public static AuthorizationOptions AddPspsScopePolicies(this AuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.AddPolicy(ReadOnly, policy => policy.RequireAuthenticatedUser().AddRequirements(new ScopeRequirement(ApiScope.Ro)));
        options.AddPolicy(ReadWrite, policy => policy.RequireAuthenticatedUser().AddRequirements(new ScopeRequirement(ApiScope.Rw)));
        options.AddPolicy(Admin, policy => policy.RequireAuthenticatedUser().AddRequirements(new ScopeRequirement(ApiScope.Admin)));

        return options;
    }
}
