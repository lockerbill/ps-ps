namespace Psps.Core.Abstractions.Storage;

/// <summary>A resumable / multipart upload in progress. Session state must be serialisable so it survives restarts.</summary>
public interface IUploadSession : IAsyncDisposable
{
    long BytesAccepted { get; }

    /// <summary>For ordered providers.</summary>
    int NextPartNumber { get; }

    /// <summary>Mirrors <see cref="AdapterCapabilities.UnorderedParts"/>.</summary>
    bool SupportsUnorderedParts { get; }

    Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct);

    Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct);

    Task AbortAsync(CancellationToken ct);

    /// <summary>JSON, stored in uploads.provider_session_json.</summary>
    string Serialize();
}
