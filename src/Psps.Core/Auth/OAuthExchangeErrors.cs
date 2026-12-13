using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;

namespace Psps.Core.Auth;

/// <summary>Shared plumbing for <see cref="IOAuthFlow.ExchangeCodeAsync"/> (DS §7.3): every flow's failure
/// has to become a <see cref="StorageAuthException"/> that names neither the authorisation code nor a token,
/// and OneDrive's and Dropbox's flows both hand-roll the token-endpoint POST themselves (ADR-0020's "no
/// provider SDK" ruling, DS §7.4/§7.5) and so both need to parse the same RFC 6749 §5.2 error shape. Kept here
/// rather than duplicated per flow: provider-neutral, no SDK reference, so every <c>Psps.Adapters.*</c> flow
/// — including Drive's, which goes through the Google Auth library and never parses a body itself — can
/// share it.</summary>
public static class OAuthExchangeErrors
{
    /// <summary>Parses a token endpoint's RFC 6749 §5.2 error body
    /// (<c>{"error":"...","error_description":"..."}</c>) into a <see cref="RefreshTokenRefusedException"/>,
    /// falling back to the raw body as the description when it is not that shape.</summary>
    public static RefreshTokenRefusedException ParseRefusal(HttpStatusCode status, string? body)
    {
        try
        {
            var error = JsonSerializer.Deserialize<TokenErrorBody>(body ?? string.Empty);
            return new RefreshTokenRefusedException(error?.Error, error?.ErrorDescription, (int)status);
        }
        catch (JsonException)
        {
            return new RefreshTokenRefusedException(null, body, (int)status);
        }
    }

    /// <summary>Every OAuth failure is an authentication failure to the caller, whatever shape it arrived in
    /// — a refused code, a token endpoint that is down, a body that is not JSON. <paramref name="map"/> is
    /// the owning provider's own error mapper (<c>DropboxErrors.Map</c>, <c>OneDriveErrors.Map</c>,
    /// <c>GoogleDriveErrors.Map</c>), so the scrubbing is the same one every other call to that provider
    /// gets; a mapping that comes back as something other than a <see cref="StorageAuthException"/> is
    /// re-stated as one — with its <see cref="Exception.Data"/> carried over — because that is what
    /// <see cref="IOAuthFlow.ExchangeCodeAsync"/> promises.</summary>
    public static StorageAuthException ToAuthFailure(Func<Exception, string, StorageException> map, Exception ex, string operation)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(ex);
        ArgumentException.ThrowIfNullOrEmpty(operation);

        var mapped = map(ex, operation);

        if (mapped is StorageAuthException auth)
        {
            return auth;
        }

        var restated = new StorageAuthException(
            mapped.Provider, mapped.Message, mapped.ProviderStatus, mapped.ProviderMessage, mapped.InnerException);

        foreach (var key in mapped.Data.Keys)
        {
            restated.Data[key] = mapped.Data[key];
        }

        return restated;
    }

    /// <summary>Whether <paramref name="ex"/> is the CALLER's own cancellation rather than a transport
    /// timeout: <see cref="System.Threading.Tasks.TaskCanceledException"/> (what <see cref="HttpClient"/>
    /// throws for both) is always an <see cref="OperationCanceledException"/>, so the only way to tell them
    /// apart is whether the token the caller was given is the one that fired.</summary>
    public static bool IsCallerCancellation(Exception ex, CancellationToken ct) =>
        ex is OperationCanceledException && ct.IsCancellationRequested;

    private sealed record TokenErrorBody(
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("error_description")] string? ErrorDescription);
}
