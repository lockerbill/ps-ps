namespace Psps.Core.Hashing;

/// <summary>Computes ONE provider's checksum over a stream of bytes and formats it the way that provider
/// reports it (DS §7.6, §8.7) — the full scrub's second hash, beside the SHA-256 that identifies the blob.
///
/// <para><see cref="ProviderHashKinds.CompositeETag"/> is refused at construction: it is the MD5 of the
/// per-PART MD5s, so it depends on boundaries that no longer exist once the object is whole. Computing a
/// plain MD5 instead would report every multipart object as corrupt, so the caller is told it cannot be done
/// and keeps the value the upload recorded.</para>
///
/// <para>Not thread-safe: a single instance must not be used from more than one thread at a time.</para></summary>
public sealed class ProviderHasher
{
    private readonly string _kind;
    private readonly IncrementalMd5? _md5;
    private readonly IncrementalSha256? _sha256;
    private readonly QuickXorHash? _quickXor;
    private readonly DropboxContentHash? _dropbox;

    public ProviderHasher(string kind)
    {
        _kind = kind;
        switch (kind)
        {
            case ProviderHashKinds.Md5:
                _md5 = new IncrementalMd5();
                break;
            case ProviderHashKinds.Sha256:
                _sha256 = new IncrementalSha256();
                break;
            case ProviderHashKinds.QuickXor:
                _quickXor = new QuickXorHash();
                break;
            case ProviderHashKinds.Dropbox:
                _dropbox = new DropboxContentHash();
                break;
            case ProviderHashKinds.CompositeETag:
                throw new NotSupportedException(
                    "A composite ETag is computed from the upload's part boundaries and cannot be recomputed from an object's bytes.");
            default:
                throw new NotSupportedException($"Unknown provider hash kind '{kind}'.");
        }
    }

    /// <summary>The kind this hasher computes — what the caller writes to
    /// <c>blobs.provider_hash_kind</c> beside the value.</summary>
    public string Kind => _kind;

    public void Append(ReadOnlySpan<byte> data)
    {
        _md5?.Append(data);
        _sha256?.Append(data);
        _quickXor?.Append(data);
        _dropbox?.Append(data);
    }

    public string Finish() => _kind switch
    {
        ProviderHashKinds.Md5 => Convert.ToHexStringLower(_md5!.Finish()),
        ProviderHashKinds.Sha256 => Convert.ToHexStringLower(_sha256!.Finish()),
        ProviderHashKinds.QuickXor => _quickXor!.FinishBase64(),
        _ => _dropbox!.FinishHex(),
    };
}
