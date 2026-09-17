using Psps.Core.Abstractions.Index;

namespace Psps.Index;

/// <summary><see cref="IIndexExporter"/> over SQLite's <c>VACUUM INTO</c> (DS §4): a consistent copy of
/// <c>&lt;dataDir&gt;/psps.db</c> taken while the server keeps serving, without a file-level copy's risk of
/// catching a half-written page or a WAL that has not been checkpointed.</summary>
public sealed class SqliteIndexExporter(string dataDir) : IIndexExporter
{
    public async Task ExportAsync(string destinationFile, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationFile);

        // A NUL would terminate the SQL string literal below early and leave the rest of the path as
        // statement text, so it is refused rather than quoted — no legitimate destination holds one.
        if (destinationFile.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("The export destination must not contain a NUL character.", nameof(destinationFile));
        }

        if (Path.GetDirectoryName(destinationFile) is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
        }

        // VACUUM INTO refuses to write to an existing file; a leftover from a run that died mid-snapshot
        // would otherwise block every later one.
        File.Delete(destinationFile);

        await using var connection = await IndexInitializer.OpenConnectionAsync(dataDir, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        // VACUUM INTO takes no bound parameters — its argument is a SQL string literal — so the path is
        // quoted the way SQLite quotes literals: single quotes doubled.
        command.CommandText = $"VACUUM INTO '{destinationFile.Replace("'", "''", StringComparison.Ordinal)}'";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
