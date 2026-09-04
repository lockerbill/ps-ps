using System.CommandLine;
using System.Globalization;
using System.Security.Cryptography;
using Psps.Client;
using Psps.Core.Paths;

namespace Psps.Cli.Commands;

/// <summary><c>psps cp [-r] &lt;src&gt; &lt;dst&gt;</c> (FS §17, contracts.md "CLI shapes"). Local&lt;-&gt;remote
/// and remote&lt;-&gt;remote; single-shot only in M1 (constraints.md: resumable uploads arrive in M3).
/// Everything streams — no whole-file buffering anywhere, and remote-to-remote never touches a temp file: the
/// download response stream is passed straight into the upload as its content.</summary>
public static class CpCommand
{
    private const int BufferSize = 81920;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(200);

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("cp", "Copy a file or folder: local<->remote or remote<->remote.");
        var srcArg = new Argument<string>("src");
        var dstArg = new Argument<string>("dst");
        var recursiveOpt = new Option<bool>("-r") { Description = "Recurse into a directory/folder." };
        var partitionOpt = new Option<string?>("--partition") { Description = "Target partition for uploads (sent as X-Psps-Partition)." };
        var sha256Opt = new Option<bool>("--sha256") { Description = "Verify content by SHA-256 (hashed locally before an upload; checked against X-Psps-Sha256 after a download)." };
        cmd.Arguments.Add(srcArg);
        cmd.Arguments.Add(dstArg);
        cmd.Options.Add(recursiveOpt);
        cmd.Options.Add(partitionOpt);
        cmd.Options.Add(sha256Opt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var src = parseResult.GetValue(srcArg)!;
            var dst = parseResult.GetValue(dstArg)!;
            var recursive = parseResult.GetValue(recursiveOpt);
            var partition = parseResult.GetValue(partitionOpt);
            var verifySha = parseResult.GetValue(sha256Opt);

            var srcIsRemote = RemotePath.IsRemote(src);
            var dstIsRemote = RemotePath.IsRemote(dst);
            var client = ctx.CreateClient(parseResult);

            if (!srcIsRemote && dstIsRemote)
            {
                return await CopyLocalToRemoteAsync(ctx, client, src, RemotePath.Require(dst), recursive, partition, verifySha, ct).ConfigureAwait(false);
            }

            if (srcIsRemote && !dstIsRemote)
            {
                return await CopyRemoteToLocalAsync(ctx, client, RemotePath.Require(src), dst, recursive, verifySha, ct).ConfigureAwait(false);
            }

            if (srcIsRemote)
            {
                return await CopyRemoteToRemoteAsync(ctx, client, RemotePath.Require(src), RemotePath.Require(dst), recursive, partition, verifySha, ct).ConfigureAwait(false);
            }

            throw new CliUsageException("cp requires at least one of <src>/<dst> to be a remote path (ps:/...); local-to-local copies are not part of ps-ps.");
        });

        return cmd;
    }

    // ---- local -> remote ----

    private static async Task<int> CopyLocalToRemoteAsync(CliContext ctx, PspsClient client, string localSrc, RemotePath remoteDst, bool recursive, string? partition, bool verifySha, CancellationToken ct)
    {
        if (Directory.Exists(localSrc))
        {
            if (!recursive)
            {
                throw new CliUsageException($"'{localSrc}' is a directory; use -r to copy it recursively.");
            }

            var baseName = new DirectoryInfo(localSrc).Name;
            var destRoot = await ResolveUploadFolderRootAsync(client, remoteDst, baseName, ct).ConfigureAwait(false);

            foreach (var dir in Directory.EnumerateDirectories(localSrc, "*", SearchOption.AllDirectories).OrderBy(d => d, StringComparer.Ordinal))
            {
                var rel = ToSlashPath(Path.GetRelativePath(localSrc, dir));
                await client.MkdirAsync(CombineRemote(destRoot, rel).Value, ct).ConfigureAwait(false);
            }

            foreach (var file in Directory.EnumerateFiles(localSrc, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
            {
                var rel = ToSlashPath(Path.GetRelativePath(localSrc, file));
                await UploadFileAsync(ctx, client, file, CombineRemote(destRoot, rel), partition, verifySha, ct).ConfigureAwait(false);
            }

            ctx.Env.Out.WriteLine($"copied '{localSrc}' to {destRoot.Value}");
            return ExitCodes.Ok;
        }

        if (!File.Exists(localSrc))
        {
            throw new CliUsageException($"local path '{localSrc}' does not exist.");
        }

        var target = await ResolveUploadFileTargetAsync(client, remoteDst, Path.GetFileName(localSrc), ct).ConfigureAwait(false);
        var node = await UploadFileAsync(ctx, client, localSrc, target, partition, verifySha, ct).ConfigureAwait(false);
        ctx.Env.Out.WriteLine($"copied '{localSrc}' to {node.Path}");
        return ExitCodes.Ok;
    }

    private static async Task<NodeModel> UploadFileAsync(CliContext ctx, PspsClient client, string localPath, VirtualPath target, string? partition, bool verifySha, CancellationToken ct)
    {
        await using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        var length = file.Length;

        string? sha = null;
        if (verifySha)
        {
            var hashBytes = await SHA256.HashDataAsync(file, ct).ConfigureAwait(false);
            sha = Convert.ToHexStringLower(hashBytes);
            file.Position = 0;
        }

        var mtime = File.GetLastWriteTimeUtc(localPath);
        var progress = ctx.Env.IsInteractive ? new ProgressStream(file, length, ctx.Env.Err, $"upload {target.Value}") : null;
        Stream source = progress is null ? file : progress;

        var options = new UploadOptions(null, mtime, sha, partition, FailIfExists: false);
        var result = await client.UploadAsync(target.Value, source, length, options, ct).ConfigureAwait(false);
        progress?.Finish();

        return result.Node;
    }

    private static async Task<VirtualPath> ResolveUploadFileTargetAsync(PspsClient client, RemotePath dst, string baseName, CancellationToken ct)
    {
        var existing = await TryStatAsync(client, dst.Path, ct).ConfigureAwait(false);
        return existing is { Kind: "folder" } ? dst.Path.Append(baseName) : dst.Path;
    }

    private static async Task<VirtualPath> ResolveUploadFolderRootAsync(PspsClient client, RemotePath dst, string baseName, CancellationToken ct)
    {
        var existing = await TryStatAsync(client, dst.Path, ct).ConfigureAwait(false);
        var root = existing is { Kind: "folder" } ? dst.Path.Append(baseName) : dst.Path;
        await client.MkdirAsync(root.Value, ct).ConfigureAwait(false);
        return root;
    }

    // ---- remote -> local ----

    private static async Task<int> CopyRemoteToLocalAsync(CliContext ctx, PspsClient client, RemotePath remoteSrc, string localDst, bool recursive, bool verifySha, CancellationToken ct)
    {
        var srcNode = await client.StatAsync(remoteSrc.Path.Value, ct).ConfigureAwait(false);

        if (srcNode.Kind == "folder")
        {
            if (!recursive)
            {
                throw new CliUsageException($"'{remoteSrc.Path.Value}' is a folder; use -r to copy it recursively.");
            }

            var destRoot = ResolveLocalRoot(localDst, srcNode.Name);
            Directory.CreateDirectory(destRoot);

            var items = await ListAllAsync(client, remoteSrc.Path.Value, ct).ConfigureAwait(false);
            var prefixLength = remoteSrc.Path.Value.Length;

            foreach (var node in items.Where(n => n.Kind == "folder"))
            {
                var rel = node.Path[prefixLength..].TrimStart('/');
                Directory.CreateDirectory(Path.Combine(destRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            }

            var mismatchCount = 0;
            foreach (var node in items.Where(n => n.Kind == "file"))
            {
                var rel = node.Path[prefixLength..].TrimStart('/');
                var localFile = Path.Combine(destRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                var parent = Path.GetDirectoryName(localFile);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                var fileMismatch = await DownloadFileAsync(ctx, client, VirtualPath.Parse(node.Path), localFile, verifySha, ct).ConfigureAwait(false);
                if (fileMismatch)
                {
                    ctx.Env.Err.WriteLine($"error: sha256 mismatch for '{node.Path}'.");
                    DeleteQuietly(localFile);
                    mismatchCount++;
                }
            }

            if (mismatchCount > 0)
            {
                return ExitCodes.Generic;
            }

            ctx.Env.Out.WriteLine($"copied {remoteSrc.Path.Value} to '{destRoot}'");
            return ExitCodes.Ok;
        }

        var localTarget = Directory.Exists(localDst) ? Path.Combine(localDst, srcNode.Name) : localDst;
        var localDir = Path.GetDirectoryName(Path.GetFullPath(localTarget));
        if (!string.IsNullOrEmpty(localDir))
        {
            Directory.CreateDirectory(localDir);
        }

        var mismatch = await DownloadFileAsync(ctx, client, remoteSrc.Path, localTarget, verifySha, ct).ConfigureAwait(false);
        if (mismatch)
        {
            ctx.Env.Err.WriteLine($"error: sha256 mismatch for '{remoteSrc.Path.Value}'.");
            DeleteQuietly(localTarget);
            return ExitCodes.Generic;
        }

        ctx.Env.Out.WriteLine($"copied {remoteSrc.Path.Value} to '{localTarget}'");
        return ExitCodes.Ok;
    }

    /// <summary>Best-effort cleanup of a partially- or wholly-written local file whose content failed
    /// <c>--sha256</c> verification — never leave corrupt bytes behind under the requested name.</summary>
    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Downloads one file, streaming straight to disk. Returns true only when
    /// <paramref name="verifySha"/> was requested and the downloaded bytes' SHA-256 does not match the
    /// server's reported hash.</summary>
    private static async Task<bool> DownloadFileAsync(CliContext ctx, PspsClient client, VirtualPath remotePath, string localPath, bool verifySha, CancellationToken ct)
    {
        var download = await client.DownloadAsync(remotePath.Value, null, ct).ConfigureAwait(false);
        await using (download.Content.ConfigureAwait(false))
        {
            await using var dest = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
            var progressWriter = ctx.Env.IsInteractive ? ctx.Env.Err : null;
            var actualSha = await CopyWithHashAndProgressAsync(download.Content, dest, download.Length, progressWriter, $"download {remotePath.Value}", ct).ConfigureAwait(false);

            return verifySha && !string.IsNullOrEmpty(download.Sha256) &&
                   !string.Equals(actualSha, download.Sha256, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string ResolveLocalRoot(string dst, string baseName) =>
        Directory.Exists(dst) ? Path.Combine(dst, baseName) : dst;

    // ---- remote -> remote ----

    private static async Task<int> CopyRemoteToRemoteAsync(CliContext ctx, PspsClient client, RemotePath remoteSrc, RemotePath remoteDst, bool recursive, string? partition, bool verifySha, CancellationToken ct)
    {
        var srcNode = await client.StatAsync(remoteSrc.Path.Value, ct).ConfigureAwait(false);

        if (srcNode.Kind == "folder")
        {
            if (!recursive)
            {
                throw new CliUsageException($"'{remoteSrc.Path.Value}' is a folder; use -r to copy it recursively.");
            }

            var destRoot = await ResolveUploadFolderRootAsync(client, remoteDst, srcNode.Name, ct).ConfigureAwait(false);
            var items = await ListAllAsync(client, remoteSrc.Path.Value, ct).ConfigureAwait(false);
            var prefixLength = remoteSrc.Path.Value.Length;

            foreach (var node in items.Where(n => n.Kind == "folder"))
            {
                var rel = node.Path[prefixLength..].TrimStart('/');
                await client.MkdirAsync(CombineRemote(destRoot, rel).Value, ct).ConfigureAwait(false);
            }

            foreach (var node in items.Where(n => n.Kind == "file"))
            {
                var rel = node.Path[prefixLength..].TrimStart('/');
                await CopyRemoteFileAsync(ctx, client, VirtualPath.Parse(node.Path), CombineRemote(destRoot, rel), partition, verifySha, ct).ConfigureAwait(false);
            }

            ctx.Env.Out.WriteLine($"copied {remoteSrc.Path.Value} to {destRoot.Value}");
            return ExitCodes.Ok;
        }

        var target = await ResolveUploadFileTargetAsync(client, remoteDst, srcNode.Name, ct).ConfigureAwait(false);
        var node2 = await CopyRemoteFileAsync(ctx, client, remoteSrc.Path, target, partition, verifySha, ct).ConfigureAwait(false);
        ctx.Env.Out.WriteLine($"copied {remoteSrc.Path.Value} to {node2.Path}");
        return ExitCodes.Ok;
    }

    /// <summary>Streams the download response straight into the upload — no temp file.</summary>
    private static async Task<NodeModel> CopyRemoteFileAsync(CliContext ctx, PspsClient client, VirtualPath src, VirtualPath dst, string? partition, bool verifySha, CancellationToken ct)
    {
        var download = await client.DownloadAsync(src.Value, null, ct).ConfigureAwait(false);
        await using (download.Content.ConfigureAwait(false))
        {
            var progress = ctx.Env.IsInteractive ? new ProgressStream(download.Content, download.Length, ctx.Env.Err, $"copy {src.Value} -> {dst.Value}") : null;
            Stream source = progress is null ? download.Content : progress;

            var sha = verifySha ? download.Sha256 : null;
            var options = new UploadOptions(download.ContentType, download.LastModified, sha, partition, FailIfExists: false);
            var result = await client.UploadAsync(dst.Value, source, download.Length, options, ct).ConfigureAwait(false);
            progress?.Finish();

            return result.Node;
        }
    }

    // ---- shared helpers ----

    private static async Task<List<NodeModel>> ListAllAsync(PspsClient client, string path, CancellationToken ct)
    {
        var items = new List<NodeModel>();
        string? cursor = null;
        do
        {
            var page = await client.ListAsync(path, recursive: true, cursor, null, ct).ConfigureAwait(false);
            items.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return items;
    }

    private static async Task<NodeModel?> TryStatAsync(PspsClient client, VirtualPath path, CancellationToken ct)
    {
        try
        {
            return await client.StatAsync(path.Value, ct).ConfigureAwait(false);
        }
        catch (PspsApiException ex) when (ex.Code == "NotFound")
        {
            return null;
        }
    }

    private static VirtualPath CombineRemote(VirtualPath baseVp, string relativeSlashPath)
    {
        var result = baseVp;
        foreach (var segment in relativeSlashPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            result = result.Append(segment);
        }

        return result;
    }

    private static string ToSlashPath(string relative) =>
        relative.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');

    private static async Task<string> CopyWithHashAndProgressAsync(Stream source, Stream destination, long total, TextWriter? progressWriter, string label, CancellationToken ct)
    {
        var buffer = new byte[BufferSize];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long copied = 0;
        var lastReport = DateTime.UtcNow;

        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            hash.AppendData(buffer, 0, read);
            copied += read;

            if (progressWriter is not null && DateTime.UtcNow - lastReport >= ProgressInterval)
            {
                ReportProgress(progressWriter, label, copied, total);
                lastReport = DateTime.UtcNow;
            }
        }

        if (progressWriter is not null)
        {
            ReportProgress(progressWriter, label, copied, total);
            progressWriter.WriteLine();
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void ReportProgress(TextWriter writer, string label, long copied, long total)
    {
        if (total > 0)
        {
            var pct = (int)(copied * 100 / total);
            writer.Write(string.Create(CultureInfo.InvariantCulture, $"\r{label}: {copied}/{total} ({pct}%)   "));
        }
        else
        {
            writer.Write(string.Create(CultureInfo.InvariantCulture, $"\r{label}: {copied} bytes   "));
        }
    }

    /// <summary>Wraps a read-only source stream to report progress to stderr every &gt;= 200 ms (contracts.md
    /// "CLI shapes"), for the cases where the copy loop is driven indirectly — an upload's HTTP content reads
    /// from this stream rather than the command driving an explicit copy loop.</summary>
    private sealed class ProgressStream(Stream inner, long total, TextWriter writer, string label) : Stream
    {
        private long _copied;
        private DateTime _lastReport = DateTime.MinValue;
        private bool _finished;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Track(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Track(read);
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public void Finish()
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            ReportProgress(writer, label, _copied, total);
            writer.WriteLine();
        }

        private void Track(int read)
        {
            _copied += read;
            var now = DateTime.UtcNow;
            if (now - _lastReport >= ProgressInterval)
            {
                ReportProgress(writer, label, _copied, total);
                _lastReport = now;
            }
        }
    }
}
