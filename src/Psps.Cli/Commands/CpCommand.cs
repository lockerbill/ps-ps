using System.CommandLine;
using System.Globalization;
using System.Security.Cryptography;
using Psps.Cli;
using Psps.Client;
using Psps.Core.Paths;
using Psps.Core.Placement;

namespace Psps.Cli.Commands;

/// <summary>Where an upload is going and how it should get there (FS §17): the optional target partition, the
/// client-side threshold above which an upload becomes resumable, and the server URL — which is part of a
/// resume-state entry's identity, since an upload id only means something on the server that issued it.</summary>
internal sealed record UploadTarget(string? Partition, long SingleShotMaxBytes, string Server);

/// <summary><c>psps cp [-r] &lt;src&gt; &lt;dst&gt;</c> (FS §17, contracts.md "CLI shapes"). Local&lt;-&gt;remote
/// and remote&lt;-&gt;remote. A local file above <c>--single-shot-max</c> goes up as a resumable upload
/// (FS §6.2) whose session survives an interrupted run through <see cref="ResumeState"/>; everything else is
/// single-shot. Everything streams — no whole-file buffering anywhere, and remote-to-remote never touches a
/// temp file: the download response stream is passed straight into the upload as its content.</summary>
public static class CpCommand
{
    /// <summary>Shared with <see cref="ResumableUpload"/>, which opens the same local file to stream parts
    /// off it.</summary>
    internal const int BufferSize = 81920;

    /// <summary>FS §17 / <c>upload.singleShotMaxBytes</c>: 256 MiB, applied client-side.</summary>
    private const long DefaultSingleShotMaxBytes = 256L * 1024 * 1024;

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("cp", "Copy a file or folder: local<->remote or remote<->remote.");
        var srcArg = new Argument<string>("src");
        var dstArg = new Argument<string>("dst");
        var recursiveOpt = new Option<bool>("-r") { Description = "Recurse into a directory/folder." };
        var partitionOpt = new Option<string?>("--partition") { Description = "Target partition for uploads (sent as X-Psps-Partition)." };
        var sha256Opt = new Option<bool>("--sha256") { Description = "Verify content by SHA-256 (hashed locally before an upload; checked against X-Psps-Sha256 after a download)." };
        var singleShotMaxOpt = SingleShotMaxOption();
        var noWaitOpt = FolderJobs.NoWaitOption();
        cmd.Arguments.Add(srcArg);
        cmd.Arguments.Add(dstArg);
        cmd.Options.Add(recursiveOpt);
        cmd.Options.Add(partitionOpt);
        cmd.Options.Add(sha256Opt);
        cmd.Options.Add(singleShotMaxOpt);
        cmd.Options.Add(noWaitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var src = parseResult.GetValue(srcArg)!;
            var dst = parseResult.GetValue(dstArg)!;
            var recursive = parseResult.GetValue(recursiveOpt);
            var partition = parseResult.GetValue(partitionOpt);
            var verifySha = parseResult.GetValue(sha256Opt);

            var srcIsRemote = RemotePath.IsRemote(src);
            var dstIsRemote = RemotePath.IsRemote(dst);
            var (client, server) = ctx.CreateClientForServer(parseResult);

            if (!srcIsRemote && dstIsRemote)
            {
                var options = new UploadTarget(partition, ResolveSingleShotMax(ctx, parseResult.GetValue(singleShotMaxOpt)), server);
                return await CopyLocalToRemoteAsync(ctx, client, src, RemotePath.Require(dst), recursive, options, verifySha, ct).ConfigureAwait(false);
            }

            if (srcIsRemote && !dstIsRemote)
            {
                return await CopyRemoteToLocalAsync(ctx, client, RemotePath.Require(src), dst, recursive, verifySha, ct).ConfigureAwait(false);
            }

            if (srcIsRemote)
            {
                return await CopyRemoteToRemoteAsync(
                    ctx, parseResult, client, RemotePath.Require(src), RemotePath.Require(dst), recursive, partition, verifySha, parseResult.GetValue(noWaitOpt), ct).ConfigureAwait(false);
            }

            throw new CliUsageException("cp requires at least one of <src>/<dst> to be a remote path (ps:/...); local-to-local copies are not part of ps-ps.");
        });

        return cmd;
    }

    // ---- local -> remote ----

    private static async Task<int> CopyLocalToRemoteAsync(CliContext ctx, PspsClient client, string localSrc, RemotePath remoteDst, bool recursive, UploadTarget options, bool verifySha, CancellationToken ct)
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
                var fileSha = verifySha ? await ComputeSha256Async(file, ct).ConfigureAwait(false) : null;
                await UploadFileAsync(ctx, client, file, CombineRemote(destRoot, rel), options, fileSha, ct).ConfigureAwait(false);
            }

            ctx.Env.Out.WriteLine($"copied '{localSrc}' to {destRoot.Value}");
            return ExitCodes.Ok;
        }

        if (!File.Exists(localSrc))
        {
            throw new CliUsageException($"local path '{localSrc}' does not exist.");
        }

        var target = await ResolveUploadFileTargetAsync(client, remoteDst, Path.GetFileName(localSrc), ct).ConfigureAwait(false);
        var sha = verifySha ? await ComputeSha256Async(localSrc, ct).ConfigureAwait(false) : null;
        var node = await UploadFileAsync(ctx, client, localSrc, target, options, sha, ct).ConfigureAwait(false);
        ctx.Env.Out.WriteLine($"copied '{localSrc}' to {node.Path}");
        return ExitCodes.Ok;
    }

    /// <summary>Uploads one local file: single-shot at or below <see cref="UploadTarget.SingleShotMaxBytes"/>,
    /// resumable above it (FS §17). <paramref name="sha256"/> is the file's already-computed hash when the
    /// caller wants the server to verify it (<c>cp --sha256</c>, and every <c>sync</c> upload, which hashes
    /// anyway to try the link shortcut first), null otherwise. Shared with <see cref="SyncCommand"/>.</summary>
    internal static async Task<NodeModel> UploadFileAsync(
        CliContext ctx,
        PspsClient client,
        string localPath,
        VirtualPath target,
        UploadTarget options,
        string? sha256,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);

        var length = new FileInfo(localPath).Length;

        return length > options.SingleShotMaxBytes
            ? await ResumableUpload.UploadResumableAsync(ctx, client, localPath, target, options, sha256, length, ct).ConfigureAwait(false)
            : await UploadSingleShotAsync(ctx, client, localPath, target, options, sha256, length, ct).ConfigureAwait(false);
    }

    private static async Task<NodeModel> UploadSingleShotAsync(
        CliContext ctx,
        PspsClient client,
        string localPath,
        VirtualPath target,
        UploadTarget options,
        string? sha256,
        long length,
        CancellationToken ct)
    {
        await using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);

        var mtime = File.GetLastWriteTimeUtc(localPath);
        var progress = ctx.Env.IsInteractive ? new ProgressStream(file, length, ctx.Env.Err, $"upload {target.Value}") : null;
        Stream source = progress is null ? file : progress;

        var uploadOptions = new UploadOptions(null, mtime, sha256, options.Partition, FailIfExists: false);
        var result = await client.UploadAsync(target.Value, source, length, uploadOptions, ct).ConfigureAwait(false);
        progress?.Finish();

        return result.Node;
    }

    /// <summary>The file's SHA-256, streamed in one pass — never loaded into memory.</summary>
    internal static async Task<string> ComputeSha256Async(string localPath, CancellationToken ct)
    {
        var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        await using (file.ConfigureAwait(false))
        {
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
        }
    }

    /// <summary>The <c>--single-shot-max</c> option, shared by <c>cp</c> and <c>sync</c>.</summary>
    internal static Option<string?> SingleShotMaxOption() =>
        new("--single-shot-max")
        {
            Description = "Files larger than this use a resumable upload (default 256MiB, env PSPS_SINGLE_SHOT_MAX).",
        };

    /// <summary>FS §17: the threshold is entirely client-side — the option wins, then
    /// <c>PSPS_SINGLE_SHOT_MAX</c>, then 256 MiB. The server's own <c>upload.singleShotMaxBytes</c> is never
    /// queried.</summary>
    internal static long ResolveSingleShotMax(CliContext ctx, string? optionValue)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        if (!string.IsNullOrEmpty(optionValue))
        {
            return ParseThreshold(optionValue, "--single-shot-max");
        }

        return ctx.Env.EnvironmentVariables.TryGetValue("PSPS_SINGLE_SHOT_MAX", out var fromEnv) && !string.IsNullOrEmpty(fromEnv)
            ? ParseThreshold(fromEnv, "PSPS_SINGLE_SHOT_MAX")
            : DefaultSingleShotMaxBytes;
    }

    private static long ParseThreshold(string value, string source) =>
        ByteSize.TryParse(value, out var parsed) && parsed > 0
            ? parsed
            : throw new CliUsageException($"invalid {source} value '{value}' (expected e.g. 268435456 or 256MiB).");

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
    internal static async Task<bool> DownloadFileAsync(CliContext ctx, PspsClient client, VirtualPath remotePath, string localPath, bool verifySha, CancellationToken ct)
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

    private static async Task<int> CopyRemoteToRemoteAsync(
        CliContext ctx,
        ParseResult parseResult,
        PspsClient client,
        RemotePath remoteSrc,
        RemotePath remoteDst,
        bool recursive,
        string? partition,
        bool verifySha,
        bool noWait,
        CancellationToken ct)
    {
        var srcNode = await client.StatAsync(remoteSrc.Path.Value, ct).ConfigureAwait(false);

        if (srcNode.Kind == "folder")
        {
            if (!recursive)
            {
                throw new CliUsageException($"'{remoteSrc.Path.Value}' is a folder; use -r to copy it recursively.");
            }

            // Both ends are the same server, so the copy belongs ON it: `POST /v1/files/copy` is one request
            // that moves no bytes over the wire at all — with dedup on (FS §8.1) it moves no bytes ANYWHERE,
            // because each copy is a reference — and comes back as a folder-copy job (FS §3.3). The one thing
            // the server-side copy cannot honour is --partition, which names where an UPLOAD should land; a
            // run that asks for it keeps the file-by-file path below, which really does upload.
            if (partition is null)
            {
                return await CopyFolderOnTheServerAsync(ctx, parseResult, client, remoteSrc, remoteDst, srcNode.Name, noWait, ct).ConfigureAwait(false);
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

    /// <summary>A whole folder copied by the server (FS §3.3): the destination is resolved the way an upload
    /// would resolve it — copying <c>ps:/a</c> onto an existing folder <c>ps:/b</c> means <c>ps:/b/a</c> — but
    /// it is NOT created first, because an existing destination folder is exactly what the server refuses to
    /// merge into.</summary>
    private static async Task<int> CopyFolderOnTheServerAsync(
        CliContext ctx,
        ParseResult parseResult,
        PspsClient client,
        RemotePath remoteSrc,
        RemotePath remoteDst,
        string sourceName,
        bool noWait,
        CancellationToken ct)
    {
        var existing = await TryStatAsync(client, remoteDst.Path, ct).ConfigureAwait(false);
        var destRoot = existing is { Kind: "folder" } ? remoteDst.Path.Append(sourceName) : remoteDst.Path;

        var outcome = await client.CopyAsync(remoteSrc.Path.Value, destRoot.Value, overwrite: false, ct).ConfigureAwait(false);
        var line = $"copied {remoteSrc.Path.Value} to {destRoot.Value}";

        if (outcome.Job is not null)
        {
            return await FolderJobs.FinishAsync(ctx, parseResult, client, outcome.Job, noWait, line, ct).ConfigureAwait(false);
        }

        ctx.Env.Out.WriteLine(line);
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

    internal static async Task<List<NodeModel>> ListAllAsync(PspsClient client, string path, CancellationToken ct)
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

    internal static VirtualPath CombineRemote(VirtualPath baseVp, string relativeSlashPath)
    {
        var result = baseVp;
        foreach (var segment in relativeSlashPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            result = result.Append(segment);
        }

        return result;
    }

    internal static string ToSlashPath(string relative) =>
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

            if (progressWriter is not null && DateTime.UtcNow - lastReport >= ProgressReporting.Interval)
            {
                ProgressReporting.ReportProgress(progressWriter, label, copied, total);
                lastReport = DateTime.UtcNow;
            }
        }

        if (progressWriter is not null)
        {
            ProgressReporting.ReportProgress(progressWriter, label, copied, total);
            progressWriter.WriteLine();
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
