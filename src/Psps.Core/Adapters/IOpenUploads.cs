using Psps.Core.Paths;

namespace Psps.Core.Adapters;

/// <summary>Whether an open multi-request upload is writing into a folder (ADR-0032). <see cref="LeasedAdapter"/>
/// asks it while it holds a folder's exclusive lease, just before an empty-folder delete reaches the provider:
/// between two requests of a REST resumable upload or an S3 multipart upload no session object holds the
/// folder, and on Drive, OneDrive and Dropbox the upload's temporary object does not exist yet, so the folder
/// looks empty while the upload still means to complete into it.
///
/// <para>Optional: <see cref="AdapterRegistry"/> passes it to every <see cref="LeasedAdapter"/> it builds, and a
/// registry without one (tests, tools) deletes on the provider's own answer alone, as before ADR-0032.</para></summary>
public interface IOpenUploads
{
    /// <summary>True when an <c>uploads</c> row on <paramref name="partitionId"/> has its temporary object
    /// under <paramref name="folder"/> (at any depth). The temporary object sits next to the upload's
    /// target, so this is also "an upload is completing into this folder or below it".</summary>
    Task<bool> AnyUnderAsync(string partitionId, ProviderPath folder, CancellationToken ct);
}
