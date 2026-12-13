using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>Where a trashed node's object and sidecar sit on the partition (FS §7, DS §8.4): both under the
/// reserved <c>.psps-trash/&lt;nodeId&gt;/</c> prefix, relative to the partition root, the same way an
/// upload's temporary lives under a reserved <c>.psps-upload-*</c> name. <see cref="VirtualPath"/> rejects
/// every name starting with <c>.psps</c>, so a trash slot can never collide with a real file.
///
/// <para>Shared by <see cref="TrashService"/> (which moves objects in and out of slots) and
/// <see cref="BlobService"/> (which re-homes and finally deletes them), so neither has to know the
/// other.</para></summary>
internal static class TrashPaths
{
    public const string Prefix = ".psps-trash";

    public const string SidecarName = ".psps-meta.json";

    public static ProviderPath Slot(string nodeId) => new ProviderPath(Prefix).Combine(nodeId);

    /// <summary>The object's own location inside the slot: the file's name at the time it was trashed.</summary>
    public static ProviderPath Object(string nodeId, string name) => Slot(nodeId).Combine(name);

    public static ProviderPath Sidecar(string nodeId) => Slot(nodeId).Combine(SidecarName);
}
