using System.Text;

namespace Psps.Index.Repositories;

/// <summary>Cursor encoding shared by <see cref="NodeRepository"/>'s listing methods: base64url of the
/// last item's ordering key (name for <c>ListChildrenAsync</c>, path for <c>ListSubtreeAsync</c>).</summary>
internal static class Base64UrlCursor
{
    public static string Encode(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string Decode(string cursor)
    {
        var base64 = cursor.Replace('-', '+').Replace('_', '/');
        var padding = base64.Length % 4;
        if (padding == 2)
        {
            base64 += "==";
        }
        else if (padding == 3)
        {
            base64 += "=";
        }

        return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
    }
}
