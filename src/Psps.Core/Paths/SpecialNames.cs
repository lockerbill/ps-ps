using Psps.Core.Services;

namespace Psps.Core.Paths;

/// <summary>The reserved first segments on a partition: the trash, the index snapshots, and the temporaries
/// an in-flight upload or copy writes. A walk of a provider root (the rescan, FS §11) must step over these
/// rather than import them as user files, and <see cref="VirtualPath"/> refuses every name starting with
/// <c>.psps</c>, so none of them can ever collide with real data.
///
/// <para>Only a path's FIRST segment is judged. The trash sidecar <c>.psps-meta.json</c> lives inside
/// <c>.psps-trash/&lt;nodeId&gt;/</c> and is reached by walking that slot, never by being special itself.</para></summary>
public static class SpecialNames
{
    public static bool IsSpecial(string firstSegment)
    {
        ArgumentNullException.ThrowIfNull(firstSegment);

        return string.Equals(firstSegment, TrashPaths.Prefix, StringComparison.Ordinal)
            || string.Equals(firstSegment, IndexPaths.Prefix, StringComparison.Ordinal)
            || firstSegment.StartsWith(TempObjectCleanup.NamePrefix, StringComparison.Ordinal);
    }
}
