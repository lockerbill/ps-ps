namespace Psps.Core.Abstractions.Storage;

/// <summary>A resumable / multipart upload in progress. Session state must be serialisable so it survives restarts.</summary>
public interface IUploadSession : IAsyncDisposable
{
    long BytesAccepted { get; }

    /// <summary>For ordered providers.</summary>
    int NextPartNumber { get; }

    /// <summary>Mirrors <see cref="AdapterCapabilities.UnorderedParts"/>.</summary>
    bool SupportsUnorderedParts { get; }

    /// <summary>Writes one part. Like <see cref="IStorageAdapter.PutAsync"/>, the implementation MUST read
    /// <paramref name="content"/> until a read returns 0 bytes and must NOT stop at <paramref name="length"/>:
    /// Core's hashing stream advances the part's incremental hash on that final zero-length read (DS §6.2).</summary>
    Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct);

    /// <summary>Discards provider-side data beyond <paramref name="bytesAccepted"/> so the session continues from the
    /// index's recorded position (DS §6.2, ADR-0017). Idempotent when the provider already holds exactly that many bytes.
    /// Throws <see cref="StorageException"/> (base) when the provider holds fewer bytes than requested, or when the position
    /// is not reachable (S3: not on a recorded part boundary) — Core treats that as corruption. After it returns,
    /// <see cref="BytesAccepted"/> == bytesAccepted and <see cref="NextPartNumber"/> == nextPartNumber.
    /// Adapters whose serialised state can never run ahead of the index (S3 multipart) may accept only the
    /// serialised position after a resume; Core always passes exactly that.</summary>
    Task RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct);

    Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct);

    Task AbortAsync(CancellationToken ct);

    /// <summary>JSON, stored in uploads.provider_session_json.</summary>
    string Serialize();
}
