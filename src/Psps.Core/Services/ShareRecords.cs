using Psps.Core.Domain;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary><see cref="ExpiresAt"/> is absolute — the HTTP layer turns <c>expiresIn</c> into an instant
/// before it gets here. <see cref="Password"/> null means "no password"; empty is a mistake, not a request
/// for one, and is refused.</summary>
public sealed record CreateShareRequest(VirtualPath Path, DateTimeOffset ExpiresAt, int? MaxDownloads, string? Password);

/// <summary>The only place the plaintext <see cref="Token"/> ever exists after creation: it is stored as a
/// hash, so this is the one chance to show it (DS §8.5). The URL is the HTTP layer's to build — it needs the
/// public base the request arrived on.</summary>
public sealed record CreatedShare(Share Share, string Token);

/// <summary>One share as the management API sees it. <see cref="Node"/> is kept even for a dangling share so
/// the HTTP layer can render the id without a second lookup; it is null only if the row outlived its node,
/// which the cascading foreign key does not allow.</summary>
public sealed record ShareInfo(Share Share, Node? Node, ShareState State);

/// <summary>A public request that got past every check: the live file, its blob and its partition, ready for
/// <c>DownloadService.OpenAsync(NodeInfo, …)</c>.</summary>
public sealed record ShareAccess(Share Share, NodeInfo Info);
