using System.Globalization;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

/// <summary>The trash listing's keyset cursor (FS §7): base64url of
/// <c>&lt;trashedAtUnixMs&gt;|&lt;nodeId&gt;</c>, the exact pair <c>ListTrashedAsync</c> orders by.</summary>
internal static class TrashCursor
{
    public static string Encode(Node node) =>
        Base64UrlCursor.Encode(
            (node.TrashedAt ?? DateTimeOffset.UnixEpoch).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
            + "|" + node.Id);

    public static (DateTimeOffset TrashedAt, string Id) Decode(string cursor)
    {
        var decoded = Base64UrlCursor.Decode(cursor);
        var separator = decoded.IndexOf('|', StringComparison.Ordinal);
        if (separator < 0 || !long.TryParse(decoded[..separator], CultureInfo.InvariantCulture, out var unixMs))
        {
            throw new Psps.Core.Errors.ValidationException("cursor is not a valid trash cursor.");
        }

        return (DateTimeOffset.FromUnixTimeMilliseconds(unixMs), decoded[(separator + 1)..]);
    }
}
