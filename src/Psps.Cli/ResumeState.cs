using System.Text.Json;
using System.Text.Json.Serialization;

namespace Psps.Cli;

/// <summary>One in-flight resumable upload, as recorded in <c>uploads.json</c> (DS §11). The local file is
/// identified by path + size + mtime so an edited file is never resumed into a session that already holds the
/// old bytes, and the destination by server + remote path so the same file going to two servers keeps two
/// independent sessions.</summary>
public sealed record ResumeEntry(
    string LocalPath,
    long Size,
    long MtimeUnixMs,
    string RemotePath,
    string Server,
    string UploadId,
    long PartSize);

/// <summary>The CLI's resume-state file (FS §17, DS §11): a JSON array of <see cref="ResumeEntry"/> in
/// <c>&lt;cache&gt;/psps/uploads.json</c>. Writes are atomic (temp file + move) because the process may be
/// killed at any moment — that is the whole point of the file — and a half-written array would lose every
/// other session too. A file that cannot be read or parsed is treated as empty: a lost resume costs one
/// re-upload, while failing the command would cost the user the upload entirely.</summary>
public static class ResumeState
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = true,
    };

    /// <summary><c>%LOCALAPPDATA%\psps\uploads.json</c> on Windows, <c>$XDG_CACHE_HOME/psps/uploads.json</c> (or
    /// <c>~/.cache/psps/uploads.json</c>) elsewhere.</summary>
    public static string DefaultPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "psps", "uploads.json");
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        var cache = string.IsNullOrEmpty(xdg)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache")
            : xdg;

        return Path.Combine(cache, "psps", "uploads.json");
    }

    public static IReadOnlyList<ResumeEntry> Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        try
        {
            if (!File.Exists(path))
            {
                return [];
            }

            var text = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<ResumeEntry>>(text, Options) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    /// <summary>Replaces the file's contents atomically. A failure to write is swallowed: the upload itself
    /// still works, it just will not be resumable.</summary>
    public static void Save(string path, IReadOnlyList<ResumeEntry> entries)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(entries);

        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries, Options));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The recorded session for this exact local file / destination pair, or null. Local paths are
    /// compared the way the running OS compares them (case-insensitively on Windows).</summary>
    public static ResumeEntry? Find(string path, string localPath, string remotePath, string server, long size, long mtimeUnixMs)
    {
        var entry = FindByTarget(path, localPath, remotePath, server);
        return entry is not null && entry.Size == size && entry.MtimeUnixMs == mtimeUnixMs ? entry : null;
    }

    /// <summary>The recorded session for this local file / destination pair regardless of the local file's
    /// current size or mtime, so a caller can tell a genuinely resumable session (matching content) apart
    /// from a stale one left over from content that has since changed — the latter still needs aborting on
    /// the server before it is replaced (FS §6.2: an abandoned session must not sit on its reservation and
    /// provider temp object until the 24 h TTL reaps it).</summary>
    public static ResumeEntry? FindByTarget(string path, string localPath, string remotePath, string server)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        return Load(path).FirstOrDefault(e =>
            string.Equals(e.LocalPath, localPath, comparison) &&
            string.Equals(e.RemotePath, remotePath, StringComparison.Ordinal) &&
            string.Equals(e.Server, server, StringComparison.Ordinal));
    }

    /// <summary>Adds <paramref name="entry"/>, replacing any entry for the same local file / destination pair.</summary>
    public static void Add(string path, ResumeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var entries = Load(path).Where(e => !SameTarget(e, entry)).ToList();
        entries.Add(entry);
        Save(path, entries);
    }

    /// <summary>Drops the entry for this local file / destination pair (on complete, abort, or a session the
    /// server no longer has). Rewrites the file only when something was actually removed.</summary>
    public static void Remove(string path, string localPath, string remotePath, string server)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var entries = Load(path);
        var kept = entries.Where(e => !(
            string.Equals(e.LocalPath, localPath, comparison) &&
            string.Equals(e.RemotePath, remotePath, StringComparison.Ordinal) &&
            string.Equals(e.Server, server, StringComparison.Ordinal))).ToList();

        if (kept.Count != entries.Count)
        {
            Save(path, kept);
        }
    }

    /// <summary>Unix milliseconds of a local file's last-write time — the form stored in the file, so a
    /// comparison never depends on the platform's tick resolution.</summary>
    public static long MtimeUnixMs(string localPath) =>
        new DateTimeOffset(File.GetLastWriteTimeUtc(localPath), TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static bool SameTarget(ResumeEntry left, ResumeEntry right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        return string.Equals(left.LocalPath, right.LocalPath, comparison) &&
               string.Equals(left.RemotePath, right.RemotePath, StringComparison.Ordinal) &&
               string.Equals(left.Server, right.Server, StringComparison.Ordinal);
    }
}
