namespace Psps.Core.Services;

/// <summary>The teardown half of <see cref="UploadSessionService"/>, as the only thing
/// <see cref="PartitionService"/> needs from it when a forced removal has to clear the partition's live
/// sessions first (FS §4.2). A narrow interface rather than the whole service keeps the dependency one-way
/// and testable.</summary>
public interface IUploadSessionAborter
{
    /// <summary>Abandons one session completely: the provider session, its temporary object, its buffer
    /// files, its <c>upload</c> reservation and the <c>uploads</c> row.</summary>
    Task AbortAsync(string uploadId, CancellationToken ct);
}
