using System.CommandLine;
using System.Globalization;
using Psps.Client;
using Psps.Core.Paths;

namespace Psps.Cli.Commands;

/// <summary><c>psps sync &lt;src&gt; &lt;dst&gt; [--delete] [--dry-run]</c> (FS §17): one-way, one side local
/// and one side remote. The diff itself lives in <see cref="SyncPlanner"/>; this command is the I/O around it —
/// walking both sides, resolving the hash comparisons the planner asks for, and transferring.
///
/// <para>Every local file that has to go up is hashed first (one streaming pass) and offered to
/// <c>POST /v1/files/link</c>: when the server already stores those bytes the transfer collapses to an index
/// write (FS §8.1). Only a <c>BlobNotFound</c> falls through to a real upload, which is resumable above
/// <c>--single-shot-max</c> exactly as <c>cp</c>'s is.</para></summary>
public static class SyncCommand
{
    /// <summary>M3 has no trash yet (constraints.md; FS §7 arrives in M6), so <c>--delete</c> against a remote
    /// destination destroys content for good. The user is told once per run.</summary>
    private const string RemoteDeleteWarning = "warning: remote deletes are permanent until trash arrives";

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("sync", "One-way sync between a local directory and a remote folder.");
        var srcArg = new Argument<string>("src");
        var dstArg = new Argument<string>("dst");
        var deleteOpt = new Option<bool>("--delete") { Description = "Remove destination files that no longer exist at the source." };
        var dryRunOpt = new Option<bool>("--dry-run") { Description = "Print the plan without transferring anything." };
        var singleShotMaxOpt = CpCommand.SingleShotMaxOption();

        cmd.Arguments.Add(srcArg);
        cmd.Arguments.Add(dstArg);
        cmd.Options.Add(deleteOpt);
        cmd.Options.Add(dryRunOpt);
        cmd.Options.Add(singleShotMaxOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var src = parseResult.GetValue(srcArg)!;
            var dst = parseResult.GetValue(dstArg)!;
            var delete = parseResult.GetValue(deleteOpt);
            var dryRun = parseResult.GetValue(dryRunOpt);

            var srcIsRemote = RemotePath.IsRemote(src);
            var dstIsRemote = RemotePath.IsRemote(dst);
            if (srcIsRemote == dstIsRemote)
            {
                throw new CliUsageException("sync requires exactly one of <src>/<dst> to be a remote path (ps:/...).");
            }

            var (client, server) = ctx.CreateClientForServer(parseResult);
            var options = new UploadTarget(null, CpCommand.ResolveSingleShotMax(ctx, parseResult.GetValue(singleShotMaxOpt)), server);
            var run = new SyncRun(ctx, client, delete, dryRun);

            return srcIsRemote
                ? await run.RemoteToLocalAsync(RemotePath.Require(src), dst, ct).ConfigureAwait(false)
                : await run.LocalToRemoteAsync(src, RemotePath.Require(dst), options, ct).ConfigureAwait(false);
        });

        return cmd;
    }

    /// <summary>One invocation's state: the counters behind the summary line and the per-file error handling
    /// (a file that fails is reported and the run carries on, but the command still exits 1).</summary>
    private sealed class SyncRun(CliContext ctx, PspsClient client, bool delete, bool dryRun)
    {
        private int _uploaded;
        private int _downloaded;
        private int _linked;
        private int _skipped;
        private int _deleted;
        private int _failed;
        private bool _warnedAboutRemoteDeletes;

        public async Task<int> LocalToRemoteAsync(string localRoot, RemotePath remoteRoot, UploadTarget options, CancellationToken ct)
        {
            if (!Directory.Exists(localRoot))
            {
                throw new CliUsageException($"local path '{localRoot}' is not a directory.");
            }

            var source = LocalEntries(localRoot);
            var destination = await RemoteEntriesAsync(remoteRoot.Path, ct).ConfigureAwait(false);
            var plan = SyncPlanner.Create(source, destination, delete);

            foreach (var item in plan.Items)
            {
                var localFile = LocalPathOf(localRoot, item.Source.RelativePath);
                string? sha = null;

                try
                {
                    if (item.Decision == SyncDecision.CompareHash)
                    {
                        sha = await CpCommand.ComputeSha256Async(localFile, ct).ConfigureAwait(false);
                        if (string.Equals(sha, item.Destination!.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            Report("skip", item.Source.RelativePath, ref _skipped);
                            continue;
                        }
                    }
                    else if (item.Decision == SyncDecision.Skip)
                    {
                        Report("skip", item.Source.RelativePath, ref _skipped);
                        continue;
                    }

                    if (dryRun)
                    {
                        // "upload?" — link-or-upload. A real run tries POST /v1/files/link first, and only
                        // the server can say whether the content is already stored (and whether dedup.mode
                        // even allows reusing it). Probing would cost a full local hash per file, which is
                        // exactly what --dry-run is meant to avoid.
                        Report("upload?", item.Source.RelativePath, ref _uploaded);
                        continue;
                    }

                    sha ??= await CpCommand.ComputeSha256Async(localFile, ct).ConfigureAwait(false);
                    var target = CpCommand.CombineRemote(remoteRoot.Path, item.Source.RelativePath);
                    await TransferUpAsync(localFile, target, item.Source, sha, options, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsPerFileFailure(ex))
                {
                    Fail(item.Source.RelativePath, ex);
                }
            }

            foreach (var entry in plan.Deletions)
            {
                try
                {
                    WarnAboutRemoteDeletes();
                    Report("delete", entry.RelativePath, ref _deleted);
                    if (!dryRun)
                    {
                        var path = CpCommand.CombineRemote(remoteRoot.Path, entry.RelativePath);
                        await client.DeleteAsync(path.Value, recursive: false, permanent: false, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (IsPerFileFailure(ex))
                {
                    Fail(entry.RelativePath, ex);
                }
            }

            return Finish();
        }

        public async Task<int> RemoteToLocalAsync(RemotePath remoteRoot, string localRoot, CancellationToken ct)
        {
            var source = await RemoteEntriesAsync(remoteRoot.Path, ct).ConfigureAwait(false);
            var destination = Directory.Exists(localRoot) ? LocalEntries(localRoot) : [];
            var plan = SyncPlanner.Create(source, destination, delete);

            foreach (var item in plan.Items)
            {
                var localFile = LocalPathOf(localRoot, item.Source.RelativePath);

                try
                {
                    if (item.Decision == SyncDecision.CompareHash)
                    {
                        var localSha = await CpCommand.ComputeSha256Async(localFile, ct).ConfigureAwait(false);
                        if (string.Equals(localSha, item.Source.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            Report("skip", item.Source.RelativePath, ref _skipped);
                            continue;
                        }
                    }
                    else if (item.Decision == SyncDecision.Skip)
                    {
                        Report("skip", item.Source.RelativePath, ref _skipped);
                        continue;
                    }

                    Report("download", item.Source.RelativePath, ref _downloaded);
                    if (!dryRun)
                    {
                        await DownloadAsync(remoteRoot.Path, item.Source, localFile, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (IsPerFileFailure(ex))
                {
                    Fail(item.Source.RelativePath, ex);
                }
            }

            foreach (var entry in plan.Deletions)
            {
                try
                {
                    Report("delete", entry.RelativePath, ref _deleted);
                    if (!dryRun)
                    {
                        File.Delete(LocalPathOf(localRoot, entry.RelativePath));
                    }
                }
                catch (Exception ex) when (IsPerFileFailure(ex))
                {
                    Fail(entry.RelativePath, ex);
                }
            }

            return Finish();
        }

        /// <summary>FS §8.1 first: content the server already holds needs no transfer at all. Only when
        /// nothing matches the hash does this become a real (single-shot or resumable) upload.</summary>
        private async Task TransferUpAsync(string localFile, VirtualPath target, SyncEntry source, string sha, UploadTarget options, CancellationToken ct)
        {
            try
            {
                // The LOCAL file's mtime, not the stored content's: SyncPlanner compares size then mtime, so
                // a link that inherited the blob holder's mtime would make every later run re-hash this file
                // to conclude "skip". The CLI derives no content type for an upload, so none is sent here.
                await client.LinkAsync(target.Value, sha, source.Size, overwrite: true, source.Mtime, contentType: null, ct).ConfigureAwait(false);
                Report("link", source.RelativePath, ref _linked);
                return;
            }
            catch (PspsApiException ex) when (ex.Code == "BlobNotFound")
            {
            }

            await CpCommand.UploadFileAsync(ctx, client, localFile, target, options, sha, ct).ConfigureAwait(false);
            Report("upload", source.RelativePath, ref _uploaded);
        }

        private async Task DownloadAsync(VirtualPath remoteRoot, SyncEntry source, string localFile, CancellationToken ct)
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(localFile));
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            var remotePath = CpCommand.CombineRemote(remoteRoot, source.RelativePath);
            await CpCommand.DownloadFileAsync(ctx, client, remotePath, localFile, verifySha: false, ct).ConfigureAwait(false);

            // Without this the file would look modified on the next run and be downloaded again forever.
            File.SetLastWriteTimeUtc(localFile, source.Mtime.UtcDateTime);
        }

        private static IReadOnlyList<SyncEntry> LocalEntries(string root) =>
        [
            .. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(file => new SyncEntry(
                    CpCommand.ToSlashPath(Path.GetRelativePath(root, file)),
                    new FileInfo(file).Length,
                    new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero),
                    null)),
        ];

        private async Task<IReadOnlyList<SyncEntry>> RemoteEntriesAsync(VirtualPath root, CancellationToken ct)
        {
            List<NodeModel> nodes;
            try
            {
                nodes = await CpCommand.ListAllAsync(client, root.Value, ct).ConfigureAwait(false);
            }
            catch (PspsApiException ex) when (ex.Code == "NotFound")
            {
                return [];
            }

            var prefixLength = root.Value.Length;
            return
            [
                .. nodes
                    .Where(n => n.Kind == "file")
                    .Select(n => new SyncEntry(n.Path[prefixLength..].TrimStart('/'), n.Size, n.ModifiedAt, n.Sha256)),
            ];
        }

        private static string LocalPathOf(string root, string relativePath) =>
            Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));

        /// <summary>A failure on one file must not abandon the rest of the sync; cancellation must.</summary>
        private static bool IsPerFileFailure(Exception ex) =>
            ex is not OperationCanceledException && ex is PspsApiException or IOException or UnauthorizedAccessException or InvalidOperationException;

        private void WarnAboutRemoteDeletes()
        {
            if (_warnedAboutRemoteDeletes)
            {
                return;
            }

            _warnedAboutRemoteDeletes = true;
            ctx.Env.Err.WriteLine(RemoteDeleteWarning);
        }

        private void Report(string action, string relativePath, ref int counter)
        {
            counter++;
            ctx.Env.Out.WriteLine($"{action} {relativePath}");
        }

        private void Fail(string relativePath, Exception ex)
        {
            _failed++;
            ctx.Env.Err.WriteLine($"error: {relativePath}: {ex.Message}");
        }

        private int Finish()
        {
            ctx.Env.Out.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{_uploaded} uploaded, {_downloaded} downloaded, {_linked} linked, {_skipped} skipped, {_deleted} deleted"));

            return _failed > 0 ? ExitCodes.Generic : ExitCodes.Ok;
        }
    }
}
