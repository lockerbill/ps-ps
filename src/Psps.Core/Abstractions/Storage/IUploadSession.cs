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

    Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct);

    Task AbortAsync(CancellationToken ct);

    /// <summary>JSON, stored in uploads.provider_session_json.</summary>
    string Serialize();
}
