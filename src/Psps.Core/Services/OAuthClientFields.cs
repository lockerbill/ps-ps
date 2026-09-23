namespace Psps.Core.Services;

/// <summary>Which partition-config field names a provider's OAuth client id and secret are stored under.
/// <c>clientId</c>/<c>clientSecret</c> for every provider but Dropbox, whose own config calls them
/// <c>appKey</c>/<c>appSecret</c> (DS §7.5, <c>DropboxConfig</c>) — the one provider whose stored field names
/// differ from the generic wire contract <see cref="OAuthClientResolver"/> and
/// <c>PartitionService.MergeOAuthConfig</c> otherwise share.
///
/// <para>The REST wire contract (<c>OAuthStartRequest</c>, <c>PspsClient.BeginPartitionOAuthAsync</c>) always
/// carries the client id and secret under the generic names <c>clientId</c>/<c>clientSecret</c>, whatever the
/// provider — that is deliberately NOT what this maps: it is only about where those values land in a
/// PARTITION's own stored <c>config_json</c>, which is what <c>OAuthClientResolver.Resolve</c> reads back on
/// reauth and what <c>DropboxAdapterFactory.ConfigSchema</c>/<c>DropboxConfig.Parse</c> actually recognise.</para></summary>
internal static class OAuthClientFields
{
    public static (string IdField, string SecretField) For(string providerKind) => providerKind switch
    {
        "dropbox" => ("appKey", "appSecret"),
        _ => ("clientId", "clientSecret"),
    };
}
