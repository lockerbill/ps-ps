namespace Psps.Core.Abstractions.Index;

public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);
