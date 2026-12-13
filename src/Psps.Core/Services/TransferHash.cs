using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;

namespace Psps.Core.Services;

/// <summary>Carries a transfer's post-move provider hash onto the blob row it belongs to.
///
/// <para>A move or a server-side copy is not always identity-preserving on the provider: S3's
/// <c>CopyObject</c> rewrites a multipart object as a single part whose ETag is a plain MD5, and
/// <c>UploadPartCopy</c> yields a new composite — so the value recorded when the object was uploaded stops
/// describing the object that is actually there. <c>provider_hash</c> is what M8's scrub compares against
/// <c>StatAsync</c>, so it has to follow the object; <c>blobs.etag</c> is the client-visible value from
/// completion (FS §6.4) and a move never touches it.</para>
///
/// <para>A null <see cref="TransferResult.ProviderHash"/> means "unchanged — keep what you had", which is
/// what every adapter whose transfer preserves the object returns. It never means "wipe it", so the fields
/// are only ever written together and only when the adapter actually reported something
/// (ADR-0016).</para></summary>
internal static class TransferHash
{
    public static void ApplyTo(this TransferResult transfer, Blob blob)
    {
        if (transfer.ProviderHash is null)
        {
            return;
        }

        blob.ProviderHash = transfer.ProviderHash;
        blob.ProviderHashKind = transfer.ProviderHashKind;
    }
}
