using System.Runtime.ExceptionServices;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;

namespace Psps.Adapters.OneDrive;

/// <summary>The request body an upload hands to <see cref="HttpClient"/>: a forward-only view over the
/// caller's content stream that stops after <paramref name="declaredLength"/> bytes and feeds everything it
/// hands out into <paramref name="hasher"/> — the hash Graph will report back in <c>file.hashes</c>, checked
/// against it so a silently corrupted upload cannot be recorded as a good blob.
///
/// <para>Deliberately not seekable and deliberately without a <see cref="Length"/>: the caller's stream is
/// an HTTP request body (Core's hashing and length-enforcing streams behave the same way), so nothing here
/// may buffer it or rewind it. The size is declared out of band through <c>Content-Length</c>, and the
/// pipeline never retries a request carrying one of these, since a replay would send a truncated body
/// (DS §5.3).</para>
///
/// <para>Disposing this stream does NOT dispose the caller's stream: <see cref="HttpContent"/> disposes the
/// body it was given, and Core owns the content stream well past one request.</para></summary>
internal sealed class OneDriveBodyStream(Stream inner, long declaredLength, OneDriveHasher? hasher = null) : Stream
{
    private long _bytesRead;
    private bool _sawEarlyEof;

    /// <summary>Bytes handed to the HTTP client so far, i.e. bytes actually taken from the caller's
    /// stream.</summary>
    public long BytesRead => _bytesRead;

    /// <summary>The caller's stream ended before <c>declaredLength</c> bytes had been read. The request is
    /// short, and the adapter reports it as a length mismatch rather than whatever protocol-level failure
    /// the truncated body provoked.</summary>
    public bool SawEarlyEof => _sawEarlyEof;

    /// <summary>The first exception the caller's stream threw, if any (e.g. a client disconnect). The
    /// adapter rethrows it unchanged instead of the transport's wrapper, because a content-stream fault is
    /// the caller's error, not a provider error (<see cref="IStorageAdapter.PutAsync"/>).</summary>
    public Exception? CallerFault { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _bytesRead;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        var toRead = Allowance(buffer.Length);
        if (toRead == 0)
        {
            return 0;
        }

        int read;
        try
        {
            read = inner.Read(buffer[..toRead]);
        }
        catch (Exception ex)
        {
            CallerFault ??= ex;
            throw;
        }

        return Observe(buffer, read);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var toRead = Allowance(buffer.Length);
        if (toRead == 0)
        {
            return 0;
        }

        int read;
        try
        {
            read = await inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CallerFault ??= ex;
            throw;
        }

        return Observe(buffer.Span, read);
    }

    /// <summary>The zero-length read every body-carrying call must end with (see
    /// <see cref="IStorageAdapter.PutAsync"/>): Core's hashing stream finalises the blob hash on it, and its
    /// length-enforcing stream can only tell a too-long body from a correct one once it happens. A byte that
    /// does come back means the caller holds more than it declared.</summary>
    public async ValueTask DrainAsync(string what, CancellationToken ct)
    {
        var probe = new byte[1];

        int read;
        try
        {
            read = await inner.ReadAsync(probe, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CallerFault ??= ex;
            throw;
        }

        if (read > 0)
        {
            throw new StorageException(OneDriveErrors.Provider, $"{what} is longer than the declared length.");
        }
    }

    /// <summary>Turns whatever went wrong during a body-carrying request into the exception the caller
    /// expects: the caller's own fault unchanged (a client disconnect is not a provider error), a length
    /// mismatch when the content stream ended early, or the provider failure the transport reported.</summary>
    public Exception Translate(Exception ex, string what)
    {
        if (CallerFault is { } fault)
        {
            ExceptionDispatchInfo.Capture(fault).Throw();
        }

        if (_sawEarlyEof)
        {
            return new StorageException(
                OneDriveErrors.Provider,
                $"{what} length mismatch: the content stream ended after {_bytesRead} bytes.",
                inner: ex);
        }

        return ex;
    }

    public override void Flush() => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Allowance(int requested)
    {
        var remaining = declaredLength - _bytesRead;
        return remaining <= 0 ? 0 : (int)Math.Min(requested, remaining);
    }

    private int Observe(ReadOnlySpan<byte> buffer, int read)
    {
        if (read <= 0)
        {
            _sawEarlyEof = true;
            return 0;
        }

        hasher?.Append(buffer[..read]);
        _bytesRead += read;
        return read;
    }
}

/// <summary>The in-flight checksum of an upload, of whichever kind THIS drive speaks (ADR-0016): QuickXor on
/// a business or document-library drive, SHA-256 on a personal one. Graph reports one or the other and never
/// both, so an adapter that always hashed the same way would either compute something the drive cannot
/// confirm or confirm nothing at all.
///
/// <para><see cref="Matches"/> is where the formats are reconciled: Graph returns
/// <c>quickXorHash</c> as base64 and <c>sha256Hash</c> as hex whose case it does not promise.</para></summary>
internal sealed class OneDriveHasher
{
    private readonly QuickXorHash? _quickXor;
    private readonly IncrementalSha256? _sha256;

    private OneDriveHasher(string kind, QuickXorHash? quickXor, IncrementalSha256? sha256)
    {
        Kind = kind;
        _quickXor = quickXor;
        _sha256 = sha256;
    }

    /// <summary>The <c>blobs.provider_hash_kind</c> value this hasher produces.</summary>
    public string Kind { get; }

    /// <summary>The hasher for a drive of the given kind, or null for a drive whose kind is unknown — an
    /// upload then records no provider hash at all rather than one nothing can compare against.</summary>
    public static OneDriveHasher? For(string? hashKind) => hashKind switch
    {
        ProviderHashKinds.QuickXor => new OneDriveHasher(ProviderHashKinds.QuickXor, new QuickXorHash(), null),
        ProviderHashKinds.Sha256 => new OneDriveHasher(ProviderHashKinds.Sha256, null, new IncrementalSha256()),
        _ => null,
    };

    public void Append(ReadOnlySpan<byte> data)
    {
        _quickXor?.Append(data);
        _sha256?.Append(data);
    }

    /// <summary>The digest in the spelling Graph uses for this kind.</summary>
    public string Finish() =>
        _quickXor is not null ? _quickXor.FinishBase64() : Convert.ToHexString(_sha256!.Finish());

    /// <summary>Whether what Graph reported is what went up. Base64 is compared exactly; hex is compared
    /// case-insensitively, because Graph does not promise a case.</summary>
    public bool Matches(string reported, string computed) =>
        string.Equals(
            reported,
            computed,
            Kind == ProviderHashKinds.QuickXor ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}
