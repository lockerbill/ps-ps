using System.Text.Json.Serialization;

namespace Psps.Core.Jobs.Handlers;

/// <summary><c>folder-delete</c> parameters (FS §3.3, DS §8.2). <paramref name="Permanent"/> is the admin-only
/// "skip the trash" flag, decided and authorised at the REST layer before the job is ever enqueued — the
/// handler only obeys it.
///
/// <para>The names are lower-cased because <c>params_json</c> is rendered verbatim by <c>GET /v1/jobs/{id}</c>
/// (FS §16), and the rest of the API is camelCase.</para></summary>
public sealed record FolderDeleteParams(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("permanent")] bool Permanent);

/// <summary><c>folder-move</c> parameters. Both subtrees are locked while the job runs, and the index paths
/// have already been rewritten from <paramref name="From"/> to <paramref name="To"/> when the job is created
/// (DS §8.2), so the handler walks the NEW tree and maps each file back to where its object still is.</summary>
public sealed record FolderMoveParams(
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To);

/// <summary><c>folder-copy</c> parameters. Only <paramref name="To"/> is locked: the source is read, never
/// written.</summary>
public sealed record FolderCopyParams(
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To);

/// <summary>Where a folder job got to (<c>checkpoint_json</c>, DS §8.9). <paramref name="LastPath"/> is the
/// <c>nodes.path</c> of the last file the job finished, in the order the job walks the subtree, so a resumed
/// run continues strictly after it; <paramref name="Done"/> and <paramref name="BytesDone"/> carry the
/// progress counters across the restart so they do not reset to zero.
///
/// <para><paramref name="Total"/> is the size of the whole job, fixed by the run that first measured it. A
/// <c>folder-delete</c> cannot re-measure it on a resume — trashing a file takes it OUT of the live set, so
/// counting what is left only ever reports what REMAINS — and it is what lets a resumed run work out how
/// many files the dead attempt finished after its last checkpoint: <c>done = total - remaining</c>. Zero
/// means "not measured yet".</para></summary>
public sealed record FolderJobCheckpoint(string? LastPath, long Done, long BytesDone, long Total = 0);
