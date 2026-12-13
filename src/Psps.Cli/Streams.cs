using System.Globalization;

namespace Psps.Cli;

/// <summary>The progress line shared by <see cref="ProgressStream"/> and the copy loops in
/// <c>Psps.Cli.Commands.CpCommand</c> and <see cref="ResumableUpload"/> that report progress without going
/// through a stream wrapper: one line on stderr, overwritten in place, at most every <see cref="Interval"/>
/// (contracts.md "CLI shapes").</summary>
internal static class ProgressReporting
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);

    internal static void ReportProgress(TextWriter writer, string label, long copied, long total)
    {
        if (total > 0)
        {
            var pct = (int)(copied * 100 / total);
            writer.Write(string.Create(CultureInfo.InvariantCulture, $"\r{label}: {copied}/{total} ({pct}%)   "));
        }
        else
        {
            writer.Write(string.Create(CultureInfo.InvariantCulture, $"\r{label}: {copied} bytes   "));
        }
    }
}

/// <summary>Exposes exactly <paramref name="length"/> bytes from the current position of
/// <paramref name="inner"/> and never disposes it — one part of a resumable upload, read straight off the
/// open file. Reads past the bound return 0, so the HTTP layer stops where the part ends.</summary>
internal sealed class BoundedStream(Stream inner, long length) : Stream
{
    private readonly long _length = length;
    private long _remaining = length;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _length;

    public override long Position
    {
        get => _length - _remaining;
        set => throw new NotSupportedException();
    }

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        var allowed = Clamp(buffer.Length);
        if (allowed == 0)
        {
            return 0;
        }

        var read = inner.Read(buffer[..allowed]);
        _remaining -= read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var allowed = Clamp(buffer.Length);
        if (allowed == 0)
        {
            return 0;
        }

        var read = await inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
        _remaining -= read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Clamp(int requested) => (int)Math.Min(requested, _remaining);
}

/// <summary>Wraps a read-only source stream to report progress to stderr every &gt;= 200 ms (contracts.md
/// "CLI shapes"), for the cases where the copy loop is driven indirectly — an upload's HTTP content reads
/// from this stream rather than the command driving an explicit copy loop.</summary>
internal sealed class ProgressStream(Stream inner, long total, TextWriter writer, string label) : Stream
{
    private long _copied;
    private DateTime _lastReport = DateTime.MinValue;
    private bool _finished;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        Track(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Track(read);
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public void Finish()
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        ProgressReporting.ReportProgress(writer, label, _copied, total);
        writer.WriteLine();
    }

    private void Track(int read)
    {
        _copied += read;
        var now = DateTime.UtcNow;
        if (now - _lastReport >= ProgressReporting.Interval)
        {
            ProgressReporting.ReportProgress(writer, label, _copied, total);
            _lastReport = now;
        }
    }
}
