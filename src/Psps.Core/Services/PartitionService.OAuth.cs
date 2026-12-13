using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;

namespace Psps.Core.Services;

/// <summary>The server-mediated OAuth half of <see cref="PartitionService"/> (FS §4.2, DS §7.3, ADR-0020).
/// The server holds the OAuth client secret and exchanges the authorisation code; the CLI only opens the
/// browser and relays the code back, so no client secret ever has to leave the server.
///
/// <para>Two flows, one shape: <c>add</c> starts without a partition and ends in the ordinary
/// <see cref="PartitionService.AddAsync"/> path with <c>refreshToken</c> filled in, and <c>reauth</c> starts
/// from an existing partition and ends by replacing that one field. Both hand out a single-use
/// <c>state</c> from <see cref="OAuthStateStore"/> and refuse a callback that does not present it.</para></summary>
public sealed partial class PartitionService
{
    /// <summary><c>POST /v1/partitions/oauth/start</c>: the consent URL to open and the state its callback
    /// must echo. <paramref name="partialConfig"/> carries the <c>clientId</c>/<c>clientSecret</c> the caller
    /// supplied, if any; it is kept with the pending flow (in memory only) so the exchange resolves the very
    /// client the URL was built for.</summary>
    public Task<OAuthStart> BeginOAuthAsync(string providerKind, string redirectUri, JsonObject? partialConfig, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerKind);
        RequireRedirectUri(redirectUri);
        ct.ThrowIfCancellationRequested();

        var flow = RequireOAuthFlow(providerKind);
        EnsureTenantSupported(providerKind, partialConfig, adapters.Factories[providerKind].ConfigSchema);
        var client = Clients.Resolve(providerKind, partialConfig, flow.RequiresClientSecret);
        var pending = oauthStates.Create(providerKind, redirectUri, partitionId: null, partialConfig);

        var start = StartFlowOrDiscard(flow, client, redirectUri, pending.State);
        oauthStates.AttachFlowState(pending.State, start.FlowState);
        return Task.FromResult(start with { FlowState = null });
    }

    /// <summary><c>POST /v1/partitions</c> with an <c>oauth</c> block: consume the state, exchange the code
    /// for a refresh token, then add the partition exactly as any other add — the health probe, the root
    /// folder and the quota read all still happen, so a grant that does not actually work never becomes a
    /// partition row.</summary>
    public async Task<Partition> AddWithOAuthAsync(PartitionCreate create, string state, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentException.ThrowIfNullOrEmpty(code);

        var pending = TakePending(state);
        if (pending.PartitionId is not null || !string.Equals(pending.ProviderKind, create.Provider, StringComparison.Ordinal))
        {
            throw new ValidationException("oauth state does not belong to this request.");
        }

        var flow = RequireOAuthFlow(create.Provider);
        var client = Clients.Resolve(create.Provider, pending.PartialConfig, flow.RequiresClientSecret);
        var result = await ExchangeAsync(flow, client, pending.RedirectUri, code, pending.FlowState, create.Provider, ct).ConfigureAwait(false);

        var factory = adapters.Factories[create.Provider];
        var config = MergeOAuthConfig(create.Config, pending.PartialConfig, result, factory.ConfigSchema, create.Provider);

        return await AddAsync(create with { Config = config }, ct).ConfigureAwait(false);
    }

    /// <summary><c>POST /v1/partitions/{id}/reauth</c>: a consent URL for a partition that already exists,
    /// built with the client its own config names (falling back to the server-wide settings).</summary>
    public async Task<OAuthStart> BeginReauthAsync(string partitionId, string redirectUri, CancellationToken ct)
    {
        RequireRedirectUri(redirectUri);

        var partition = await GetAsync(partitionId, ct).ConfigureAwait(false);
        var flow = RequireOAuthFlow(partition.Provider);
        var client = Clients.Resolve(partition.Provider, ParseConfig(partition), flow.RequiresClientSecret);
        var pending = oauthStates.Create(partition.Provider, redirectUri, partition.Id, partialConfig: null);

        var start = StartFlowOrDiscard(flow, client, redirectUri, pending.State);
        oauthStates.AttachFlowState(pending.State, start.FlowState);
        return start with { FlowState = null };
    }

    /// <summary><c>POST /v1/partitions/{id}/reauth/complete</c>: exchange the code, replace
    /// <c>config.refreshToken</c> (encrypted) and move <c>updated_at</c> so the adapter registry rebuilds the
    /// adapter, then run a health check — which is what clears an <c>unreachable (authFailure)</c> partition
    /// back to the state it was in before the grant lapsed (FS §4.3).</summary>
    public async Task<Partition> CompleteReauthAsync(string partitionId, string state, string code, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);

        var partition = await GetAsync(partitionId, ct).ConfigureAwait(false);
        var pending = TakePending(state);
        if (!string.Equals(pending.PartitionId, partition.Id, StringComparison.Ordinal))
        {
            throw new ValidationException("oauth state does not belong to this partition.");
        }

        var flow = RequireOAuthFlow(partition.Provider);
        var factory = adapters.Factories[partition.Provider];
        var stored = ParseConfig(partition);
        var client = Clients.Resolve(partition.Provider, stored, flow.RequiresClientSecret);
        var result = await ExchangeAsync(flow, client, pending.RedirectUri, code, pending.FlowState, partition.Provider, ct).ConfigureAwait(false);

        // Only the fields the grant produced are rewritten: every other value in the stored config — the
        // client secret among them — keeps the ciphertext it already has rather than being decrypted and
        // re-encrypted for nothing.
        var replacement = EncryptConfig(OAuthFields(result, factory.ConfigSchema), factory.ConfigSchema);
        foreach (var (name, value) in replacement)
        {
            stored[name] = value?.DeepClone();
        }

        // Config and updated_at only (ADR-0030): the new updated_at re-keys the adapter registry, and it turns
        // any write-back from an adapter built on the old grant into a no-op.
        partition.ConfigJson = stored.ToJsonString();
        partition.UpdatedAt = clock.UtcNow;
        await partitions.ReplaceConfigAsync(partition.Id, partition.ConfigJson, partition.UpdatedAt, ct).ConfigureAwait(false);

        return await healthProbe.CheckAsync(partition.Id, ct).ConfigureAwait(false);
    }

    private OAuthClientResolver Clients => new(settings, protector);

    /// <summary>Exchanges the code, and answers a refusal as a VALIDATION failure rather than a provider
    /// one: a declined consent, a code already spent, a redirect that does not match the registered one —
    /// all of them are the caller's request being wrong, and none of them is the provider being down (so
    /// 400, not the 502 a <see cref="StorageAuthException"/> otherwise maps to).
    ///
    /// <para>The conversion is deliberately confined to this one call. An auth failure AFTER the exchange —
    /// the health probe refused for want of a scope, an app the account's admin revoked — means the code was
    /// accepted and re-running the flow would change nothing, so it stays a <see cref="StorageAuthException"/>
    /// and is reported as the provider failure it is.</para>
    ///
    /// <para>The provider's own text is dropped, not relayed: an OAuth error body can carry the client id
    /// back out with it. Dropped from the ANSWER, that is — it is written to the log first, at warning level
    /// and with the provider's exception attached, because otherwise a refused exchange leaves a bare 400
    /// behind and nothing anywhere saying which provider refused or what it said. The template names the
    /// provider kind and nothing else: this is the one call with the authorisation code and the OAuth client
    /// secret in scope, and the adapter's error mapping has already scrubbed the exception it hands over.</para></summary>
    private async Task<OAuthResult> ExchangeAsync(
        IOAuthFlow flow,
        OAuthClientCredentials client,
        string redirectUri,
        string code,
        string? flowState,
        string providerKind,
        CancellationToken ct)
    {
        try
        {
            return await flow.ExchangeCodeAsync(client, redirectUri, code, flowState, ct).ConfigureAwait(false);
        }
        catch (StorageAuthException ex)
        {
            log.LogWarning(ex, "OAuth code exchange refused for {ProviderKind}", providerKind);
            throw new ValidationException("authorisation failed: the provider refused the authorisation code.");
        }
    }

    private static void RequireRedirectUri(string redirectUri)
    {
        if (string.IsNullOrEmpty(redirectUri) ||
            !Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            throw new ValidationException("'redirectUri' must be an absolute http or https URI.");
        }
    }

    /// <summary>Refuses a caller-supplied <c>tenant</c> up front for a provider whose schema does not declare
    /// the field (every provider but OneDrive today). Without this, <c>tenant</c> would still ride through
    /// <see cref="MergeOAuthConfig"/> into the finished partition's config and only be rejected there, by
    /// <c>ConfigSchema.Validate</c>, AFTER the caller has already completed consent with the provider — a
    /// wasted round trip for a mistake this call can see immediately.</summary>
    private static void EnsureTenantSupported(string providerKind, JsonObject? partialConfig, ConfigSchema schema)
    {
        if (partialConfig is not null
            && partialConfig.TryGetPropertyValue("tenant", out var value) && value is not null
            && !schema.Fields.Any(f => f.Name == "tenant"))
        {
            throw new ValidationException($"provider '{providerKind}' does not take a 'tenant'.");
        }
    }

    /// <summary><see cref="StartFlow"/>, and removes the pending state <see cref="oauthStates"/> was just
    /// handed if <c>Start</c> refuses — otherwise a refused <c>Start</c> (a malformed tenant) leaves a pending
    /// flow nobody can ever complete sitting in the store until its ten-minute TTL expires on its own.</summary>
    private OAuthStart StartFlowOrDiscard(IOAuthFlow flow, OAuthClientCredentials client, string redirectUri, string state)
    {
        try
        {
            return StartFlow(flow, client, redirectUri, state);
        }
        catch
        {
            oauthStates.Take(state);
            throw;
        }
    }

    /// <summary>Builds the consent URL, converting a non-auth <see cref="StorageException"/> <c>Start</c>
    /// throws — a malformed <c>tenant</c>, today the only such case (OneDrive's <see cref="OAuthClientCredentials.Tenant"/>
    /// shape check) — into a <see cref="ValidationException"/> so the HTTP edge answers 400, the caller's
    /// request being wrong, rather than the 502 an unmapped <see cref="StorageException"/> would otherwise
    /// become. A <see cref="StorageAuthException"/> is left alone: <c>Start</c> makes no provider call, so one
    /// from it would mean the flow itself is misconfigured, not the caller's request, and that is reported as
    /// the provider failure it is.</summary>
    private static OAuthStart StartFlow(IOAuthFlow flow, OAuthClientCredentials client, string redirectUri, string state)
    {
        try
        {
            return flow.Start(client, redirectUri, state);
        }
        catch (StorageException ex) when (ex is not StorageAuthException)
        {
            throw new ValidationException(ex.Message);
        }
    }

    /// <summary>The config fields an exchange produces, filtered to what the provider's schema actually
    /// declares — an adapter that does not record the account would otherwise fail validation on a field it
    /// never asked for.</summary>
    private static JsonObject OAuthFields(OAuthResult result, ConfigSchema schema)
    {
        var fields = new JsonObject { ["refreshToken"] = result.RefreshToken };

        if (result.AccountEmail is { Length: > 0 } email && schema.Fields.Any(f => f.Name == "accountEmail"))
        {
            fields["accountEmail"] = email;
        }

        return fields;
    }

    /// <summary>The config the partition is created with: what the caller submitted, plus the client
    /// credentials the flow ran as (so a later refresh uses the same client), plus what the exchange
    /// yielded. Submitted values win — the caller was explicit.
    ///
    /// <para><paramref name="partialConfig"/> carries the client id/secret under the generic WIRE names
    /// (<c>clientId</c>/<c>clientSecret</c>, <see cref="OAuthClientFields"/>) every provider's
    /// <c>oauth/start</c> request uses — but they land in the finished partition's own config under that
    /// PROVIDER's field names (<c>appKey</c>/<c>appSecret</c> for Dropbox), which is what
    /// <c>ConfigSchema.Validate</c> and a later <c>OAuthClientResolver.Resolve</c> on reauth actually
    /// recognise.</para></summary>
    private static JsonObject MergeOAuthConfig(JsonObject submitted, JsonObject? partialConfig, OAuthResult result, ConfigSchema schema, string providerKind)
    {
        var config = JsonNode.Parse(submitted.ToJsonString()) as JsonObject ?? [];

        if (partialConfig is not null)
        {
            var (idField, secretField) = OAuthClientFields.For(providerKind);
            CopyClientField(config, partialConfig, OAuthClientFields.ClientId, idField);
            CopyClientField(config, partialConfig, OAuthClientFields.ClientSecret, secretField);
            CopyClientField(config, partialConfig, "tenant", "tenant");
        }

        foreach (var (name, value) in OAuthFields(result, schema))
        {
            config[name] = value?.DeepClone();
        }

        return config;
    }

    /// <summary>Copies <paramref name="wireName"/> from <paramref name="partialConfig"/> into
    /// <paramref name="config"/> under <paramref name="destName"/> — the same field for every wire name but
    /// the client id/secret on a Dropbox partition (see <see cref="MergeOAuthConfig"/>). A no-op when the
    /// destination is already set: the caller's own submitted value wins.</summary>
    private static void CopyClientField(JsonObject config, JsonObject partialConfig, string wireName, string destName)
    {
        if (!config.ContainsKey(destName) && partialConfig.TryGetPropertyValue(wireName, out var value) && value is not null)
        {
            config[destName] = value.DeepClone();
        }
    }

    private static JsonObject ParseConfig(Partition partition) =>
        JsonNode.Parse(partition.ConfigJson) as JsonObject ?? [];

    private IOAuthFlow RequireOAuthFlow(string providerKind)
    {
        if (!adapters.Factories.TryGetValue(providerKind, out var factory))
        {
            throw new ValidationException($"Unknown provider '{providerKind}'.");
        }

        return factory.OAuth ?? throw new ValidationException($"provider '{providerKind}' has no OAuth flow.");
    }

    private PendingOAuth TakePending(string state)
    {
        ArgumentException.ThrowIfNullOrEmpty(state);

        return oauthStates.Take(state) ?? throw new ValidationException("oauth state unknown or expired.");
    }
}
