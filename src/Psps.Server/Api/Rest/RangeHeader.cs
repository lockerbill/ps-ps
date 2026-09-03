using Microsoft.Extensions.Primitives;

namespace Psps.Server.Api.Rest;

/// <summary>Parses a single HTTP <c>Range</c> header (RFC 7233 §2.1: <c>bytes=a-b</c> | <c>bytes=a-</c> |
/// <c>bytes=-n</c>). Multiple ranges and anything malformed return <see langword="false"/> so the caller can
/// ignore the header per RFC 7233's leniency (serve a full 200 response) rather than reject the request —
/// the one exception, a syntactically valid but unsatisfiable range, is the caller's job to turn into a 416,
/// since satisfiability depends on the resource's size, which this parser does not know.</summary>
internal static class RangeHeader
{
    public static bool TryParse(StringValues header, out long? start, out long? end, out long? suffixLength)
    {
        start = null;
        end = null;
        suffixLength = null;

        if (header.Count != 1 || header[0] is not { } value || !value.StartsWith("bytes=", StringComparison.Ordinal))
        {
            return false;
        }

        var spec = value["bytes=".Length..];
        if (spec.Contains(',', StringComparison.Ordinal))
        {
            return false;
        }

        var dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return false;
        }

        var startText = spec[..dash];
        var endText = spec[(dash + 1)..];

        if (startText.Length == 0)
        {
            if (endText.Length == 0 || !long.TryParse(endText, out var suffix) || suffix < 0)
            {
                return false;
            }

            suffixLength = suffix;
            return true;
        }

        if (!long.TryParse(startText, out var s) || s < 0)
        {
            return false;
        }

        start = s;

        if (endText.Length > 0)
        {
            if (!long.TryParse(endText, out var e) || e < 0)
            {
                return false;
            }

            end = e;
        }

        return true;
    }
}
