namespace Psps.Server.Api.S3.Auth;

/// <summary>Everything SigV4 verification needs out of an HTTP request, so the verifier can be unit tested
/// without an <c>HttpContext</c>. <paramref name="RawPath"/> is <c>HttpRequest.Path.Value</c> — the path as the
/// host decoded it — and <paramref name="Query"/> holds decoded query values; both are re-encoded once by
/// <see cref="SigV4Canonical"/>. <paramref name="Header"/> is looked up by lowercase header name.</summary>
public sealed record SigV4RequestView(
    string Method,
    string RawPath,
    IReadOnlyList<KeyValuePair<string, string?>> Query,
    Func<string, string?> Header)
{
    /// <summary>First value for a query key, matched case-insensitively as S3 does for the X-Amz-* set.</summary>
    public string? QueryValue(string key)
    {
        foreach (var (name, value) in Query)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>True when the key is present at all, value or not (<c>?uploads</c> carries no value).</summary>
    public bool HasQueryKey(string key)
    {
        foreach (var (name, _) in Query)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
