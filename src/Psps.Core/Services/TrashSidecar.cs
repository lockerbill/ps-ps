using System.Text;
using System.Text.Json;

namespace Psps.Core.Services;

/// <summary>The <c>.psps-trash/&lt;nodeId&gt;/.psps-meta.json</c> written beside every trashed object
/// (FS §7, DS §8.4), so the provider's own UI shows what the file was and a rescan can rebuild the trash
/// entry with its original path when the index is gone.</summary>
public sealed record TrashSidecar(string OriginalPath, string Reason, DateTimeOffset TrashedAt, string Sha256, long Size)
{
    public const string ContentType = "application/json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public byte[] ToJsonBytes() => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this, SerializerOptions));

    public static TrashSidecar? FromJson(string json) => JsonSerializer.Deserialize<TrashSidecar>(json, SerializerOptions);
}
