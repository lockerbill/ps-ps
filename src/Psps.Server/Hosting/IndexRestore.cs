using System.IO.Compression;

namespace Psps.Server.Hosting;

/// <summary>The <c>PSPS_RESTORE_FROM</c> startup step (FS §11, §18, DS §8.8): installs a downloaded index
/// snapshot as this server's database, before anything opens it.
///
/// <para>This is the second half of the bootstrap the CLI starts — <c>psps index restore</c> fetches the
/// snapshot with temporary credentials and leaves it on disk; the server, given the file, unpacks it into
/// <c>&lt;dataDir&gt;/psps.db</c>. It runs FIRST in <see cref="StartupInitializer"/>, before migrations: the
/// installed database is then migrated forward like any other, and the master-key fingerprint check that
/// follows is what rejects a snapshot taken under a different key (DS §9.1).</para>
///
/// <para><b>It never overwrites an index.</b> A data directory that already has one is refused loudly rather
/// than replaced: a restore is an act of recovery, and quietly discarding a live index — with every path,
/// reference and key in it — because an environment variable was left set would be the worst outcome this
/// code could produce.</para></summary>
public static class IndexRestore
{
    /// <summary>The environment variable naming the snapshot to install. Environment only (FS §18): it is a
    /// one-shot bootstrap instruction, not a setting, and nothing in the index can describe how to create
    /// the index.</summary>
    public const string EnvironmentVariable = "PSPS_RESTORE_FROM";

    /// <summary>Installs <paramref name="source"/> (a <c>.db.gz</c> or a plain <c>.db</c>) as
    /// <c>&lt;dataDir&gt;/psps.db</c>. Does nothing when <paramref name="source"/> is null or empty, which is
    /// the normal start.</summary>
    public static async Task ApplyAsync(string dataDir, string? source, ILogger log, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataDir);
        ArgumentNullException.ThrowIfNull(log);

        if (string.IsNullOrEmpty(source))
        {
            return;
        }

        if (!File.Exists(source))
        {
            throw new InvalidOperationException(
                $"{EnvironmentVariable} names a file that does not exist; nothing was restored.");
        }

        var database = Path.Combine(dataDir.TrimEnd('/', '\\'), "psps.db");
        if (File.Exists(database))
        {
            throw new InvalidOperationException("index already present; refusing to overwrite");
        }

        Directory.CreateDirectory(dataDir);

        // Unpacked beside the destination and moved into place, so a failure part-way through leaves no file
        // at all rather than a truncated database the next start would take for a real one.
        var staging = database + ".restoring";

        try
        {
            await UnpackAsync(source, staging, ct).ConfigureAwait(false);
            File.Move(staging, database);
        }
        catch
        {
            TryDelete(staging);
            throw;
        }

        log.LogInformation("Installed an index snapshot from {EnvironmentVariable}; the master key must be the one it was taken with", EnvironmentVariable);
    }

    private static async Task UnpackAsync(string source, string destination, CancellationToken ct)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);

        if (source.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            await using var gzip = new GZipStream(input, CompressionMode.Decompress);
            await gzip.CopyToAsync(output, ct).ConfigureAwait(false);
            return;
        }

        // A plain .db is what an operator who unpacked the snapshot by hand has; it is copied rather than
        // moved, so the file they were given is still there if the start goes wrong.
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The start is failing anyway; the original exception is the one worth reporting.
        }
    }
}
