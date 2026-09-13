using Psps.Core.Domain;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>The three values FS §7 allows in <c>nodes.trash_reason</c>.</summary>
public static class TrashReasons
{
    public const string Delete = "delete";

    public const string Overwrite = "overwrite";

    public const string ImportConflict = "import-conflict";
}

/// <summary>One trash entry as the API renders it (FS §7). <see cref="Node"/> is always
/// <c>state = trashed</c>: its <c>Path</c> is the snapshot taken at trash time and
/// <c>TrashOriginalPath</c> the path the client knew it by. <see cref="Blob"/>/<see cref="Partition"/> are
/// null only for a node that had no content of its own.</summary>
public sealed record TrashEntry(Node Node, Blob? Blob, Partition? Partition);

/// <summary>Ordered <c>trashed_at</c> descending then <c>id</c> descending, so a page is stable while older
/// entries are purged underneath it. <paramref name="PathPrefix"/> filters on
/// <c>trash_original_path</c>.</summary>
public sealed record TrashListOptions(string? Cursor = null, int Limit = 100, string? PathPrefix = null);

/// <summary>FS §7 restore. <paramref name="ToPath"/> null means "back to
/// <c>trash_original_path</c>"; <paramref name="Overwrite"/> lets the restore trash whatever live file is in
/// the way instead of failing with <c>409</c>.</summary>
public sealed record RestoreRequest(string TrashNodeId, VirtualPath? ToPath = null, bool Overwrite = false);

/// <summary>What a bulk purge did (FS §7). <paramref name="Purged"/> entries are gone for good;
/// <paramref name="Skipped"/> were left where they are because purging them right now would have written to
/// a path a queued or running job holds — a trashed holder whose object has to be promoted onto a LIVE
/// node's path that a folder job is rewriting. Skipping is the right answer for a sweep: the next one purges
/// them once the job has finished. A single <c>PurgeAsync</c>, which a client asked for by name, surfaces the
/// <c>JobConflictException</c> instead.</summary>
public sealed record TrashPurgeSummary(int Purged, int Skipped);
