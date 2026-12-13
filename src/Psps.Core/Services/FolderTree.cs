using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary><c>mkdir -p</c> over node rows, with no opinion about transactions or path locks: the caller
/// supplies both. <see cref="NamespaceService.EnsureFolderAsync"/> is this plus the lock check and its own
/// transaction; <see cref="TrashService"/> restores into it from inside a transaction it already owns, which
/// is why the logic lives here rather than on either service (Core has no service-to-service cycle).</summary>
internal static class FolderTree
{
    /// <summary>Creates every missing folder node down to <paramref name="path"/> and returns the leaf, or
    /// null for the root. A live FILE anywhere in the chain is a <see cref="ConflictException"/>.</summary>
    public static async Task<Node?> EnsureAsync(INodeRepository nodes, IClock clock, VirtualPath path, CancellationToken ct)
    {
        if (path.IsRoot)
        {
            return null;
        }

        Node? parent = null;
        var current = VirtualPath.Root;

        foreach (var segment in path.Segments)
        {
            current = current.Append(segment);
            var existing = await nodes.GetLiveByPathAsync(current, ct).ConfigureAwait(false);

            if (existing is not null)
            {
                if (existing.Kind != NodeKind.Folder)
                {
                    throw new ConflictException($"'{current}' is a file, not a folder.");
                }

                parent = existing;
                continue;
            }

            var now = clock.UtcNow;
            var folder = new Node
            {
                Id = Id.New(Id.Node),
                ParentId = parent?.Id,
                Name = current.Name,
                Kind = NodeKind.Folder,
                Path = current.Value,
                State = NodeState.Live,
                Mtime = now,
                CreatedAt = now,
                UpdatedAt = now,
                IsCanonical = false,
            };

            await nodes.AddAsync(folder, ct).ConfigureAwait(false);
            parent = folder;
        }

        return parent;
    }
}
