using Psps.Core.Domain;

namespace Psps.Core.Services;

/// <summary>One damaged blob, as <c>GET /v1/integrity/issues</c> reports it (FS §13). The paths are what an
/// operator has to act on — a blob id names nothing they can go and look at — and a blob with more than one
/// reference lists every one of them. <see cref="Partition"/> is null only for a blob whose partition row has
/// gone, which is itself worth seeing.</summary>
public sealed record IntegrityIssue(Blob Blob, Partition? Partition, IReadOnlyList<string> Paths);

/// <summary>The <c>integrity</c> block of <c>GET /v1/status</c> (FS §13): how many blobs carry each
/// <see cref="VerifyStatus"/>. Every count is present, zero included.</summary>
public sealed record IntegrityCounts(int Ok, int Missing, int SizeMismatch, int HashMismatch, int Unverifiable);
