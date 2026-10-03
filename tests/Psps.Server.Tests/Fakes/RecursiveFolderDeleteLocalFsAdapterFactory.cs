using System.Runtime.CompilerServices;
using Psps.Adapters.LocalFs;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;
using Psps.Core.Uploads;

namespace Psps.Server.Tests.Fakes;

/// <summary>A LocalFs partition whose empty-folder delete behaves like Drive's, OneDrive's and Dropbox's
/// (DS §7.3–7.5, ADR-0024): list the folder, and if the listing is empty delete it RECURSIVELY. Provider kind
/// <c>localfs-recursive</c>, LocalFs's own config schema, registered through
/// <c>AdapterFactoryOverrides.ReplaceAdapterFactory</c>.
///
/// <para>Its listing does not see an in-progress upload's temporary object (<c>.psps-upload-…</c>): on those
/// providers the temporary object does not exist until the upload completes — the session lives at the
/// provider, not in the folder. On real LocalFs the temp file sits in the folder from the first byte, so a
/// LocalFs delete can never take it; this stand-in is what lets a server-level fact see ADR-0032's
/// between-request gap at all.</para></summary>
public sealed class RecursiveFolderDeleteLocalFsAdapterFactory : IStorageAdapterFactory
{
    private readonly LocalFsAdapterFactory _inner = new();

    public string ProviderKind => "localfs-recursive";

    public ConfigSchema ConfigSchema => _inner.ConfigSchema;

    public IOAuthFlow? OAuth => null;

    public async Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        var adapter = await _inner.CreateAsync(config, ct).ConfigureAwait(false);
        return new Adapter(adapter);
    }

    private sealed class Adapter(IStorageAdapter inner) : IStorageAdapter
    {
        public AdapterCapabilities Capabilities => inner.Capabilities & ~AdapterCapabilities.AtomicEmptyFolderDelete;

        public Task<HealthResult> CheckHealthAsync(CancellationToken ct) => inner.CheckHealthAsync(ct);

        public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct) => inner.GetQuotaAsync(ct);

        public Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct) => inner.StatAsync(path, ct);

        public async IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var item in inner.ListAsync(prefix, recursive, ct).ConfigureAwait(false))
            {
                yield return item;
            }
        }

        public Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct) => inner.OpenReadAsync(@ref, range, ct);

        public Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct) =>
            inner.PutAsync(path, content, length, options, ct);

        public Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct) =>
            inner.BeginUploadAsync(path, totalLength, options, ct);

        public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct) =>
            inner.ResumeUploadAsync(serializedState, ct);

        public Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) => inner.MoveAsync(@ref, to, ct);

        public Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) => inner.CopyAsync(@ref, to, ct);

        public Task DeleteAsync(ProviderRef @ref, CancellationToken ct) => inner.DeleteAsync(@ref, ct);

        public Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct) => inner.EnsureFolderAsync(folder, ct);

        /// <summary>List (blind to in-progress temporary objects), then, if that came back empty, remove
        /// everything under the folder and the folder itself.</summary>
        public async Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
        {
            await foreach (var item in inner.ListAsync(folder, recursive: false, ct).ConfigureAwait(false))
            {
                if (!item.Path.Name.StartsWith(UploadNames.TempPrefix, StringComparison.Ordinal))
                {
                    return;
                }
            }

            var everything = new List<ObjectInfo>();
            await foreach (var item in inner.ListAsync(folder, recursive: true, ct).ConfigureAwait(false))
            {
                everything.Add(item);
            }

            foreach (var file in everything.Where(item => !item.IsFolder))
            {
                await inner.DeleteAsync(file.Ref, ct).ConfigureAwait(false);
            }

            foreach (var sub in everything.Where(item => item.IsFolder).OrderByDescending(item => item.Path.Value.Length))
            {
                await inner.DeleteFolderIfEmptyAsync(sub.Path, ct).ConfigureAwait(false);
            }

            await inner.DeleteFolderIfEmptyAsync(folder, ct).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
