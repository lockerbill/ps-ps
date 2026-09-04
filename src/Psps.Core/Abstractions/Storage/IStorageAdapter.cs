using Psps.Core.Paths;

namespace Psps.Core.Abstractions.Storage;

/// <summary>The storage adapter contract every provider implements (DS §5). Adapters never see
/// <see cref="Psps.Core.Paths.VirtualPath"/>, only <see cref="ProviderPath"/>.</summary>
public interface IStorageAdapter : IAsyncDisposable
{
    AdapterCapabilities Capabilities { get; }

    /// <summary>Cheap; also returns quota.</summary>
    Task<HealthResult> CheckHealthAsync(CancellationToken ct);

    /// <summary>Capacity/used or unknown.</summary>
    Task<QuotaInfo> GetQuotaAsync(CancellationToken ct);

    Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct);

    IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, CancellationToken ct);

    Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct);

    /// <summary>Single request upload; <paramref name="length"/> is always known.
    ///
    /// <para>The implementation MUST read <paramref name="content"/> until a read returns 0 bytes; it must
    /// NOT stop as soon as <paramref name="length"/> bytes have been read. Core wraps the body in a hashing
    /// stream that finalises the SHA-256/MD5 on that zero-length read, and in a length-enforcing stream that
    /// only then can tell a too-long body from a correct one — an adapter that stops early leaves the blob
    /// hash unset and lets a length mismatch through.</para>
    ///
    /// <para>The returned <see cref="PutResult"/> must set <see cref="PutResult.ProviderHashKind"/> whenever
    /// it sets <see cref="PutResult.ProviderHash"/> (ADR-0016).</para></summary>
    Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct);

    /// <summary>Resumable / multipart. Session state must be serialisable so it survives restarts.</summary>
    Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct);

    Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct);

    /// <summary>Rename/move within the account. Overwrites an existing object at <paramref name="to"/>
    /// atomically (e.g. LocalFs uses <c>File.Move(overwrite: true)</c>) — callers never need to delete the
    /// destination first.</summary>
    Task<ProviderRef> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct);

    /// <summary>Server-side if supported, else throws <see cref="StorageNotSupportedException"/> and Core streams.</summary>
    Task<ProviderRef> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct);

    /// <summary>Idempotent: not-found is success.</summary>
    Task DeleteAsync(ProviderRef @ref, CancellationToken ct);

    /// <summary>mkdir -p.</summary>
    Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct);

    Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct);
}
