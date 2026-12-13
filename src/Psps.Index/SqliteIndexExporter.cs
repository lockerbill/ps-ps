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

        // SQLite reads a file name only up to its first NUL, so the rest of the path would be silently
        // dropped and the copy written somewhere else — refused instead; no legitimate destination holds one.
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

        // VACUUM INTO's argument is an expression, so the path is a bound parameter rather than text spliced
        // into the statement — no quoting rules to get right, whatever characters the data directory holds.
        command.CommandText = "VACUUM INTO $destination";
        command.Parameters.AddWithValue("$destination", destinationFile);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
