namespace Psps.Core.Abstractions.Index;

/// <summary>Writes a standalone, consistent copy of the index to a local file (DS §4, §8.8) — the first step
/// of an index snapshot.
///
/// <para>The mechanism is SQLite's <c>VACUUM INTO</c>, which is why this is an interface rather than a method
/// on a service: <c>Psps.Core</c> knows nothing about SQLite or EF Core, so the statement lives in
/// <c>Psps.Index</c> and the snapshot job only knows that it gets a file back.</para></summary>
public interface IIndexExporter
{
    /// <summary>Writes the copy to <paramref name="destinationFile"/>, replacing whatever is there (a file
    /// left behind by a crashed run). The copy is a point-in-time one: writes that land afterwards are not in
    /// it, and writers working during the export are neither blocked nor broken by it.</summary>
    Task ExportAsync(string destinationFile, CancellationToken ct);
}
