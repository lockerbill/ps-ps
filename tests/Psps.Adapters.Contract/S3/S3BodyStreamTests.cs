using System.Security.Cryptography;
using FluentAssertions;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;

namespace Psps.Adapters.Contract.S3;

/// <summary>The upload body wrapper, on its own: it must never buffer, never rewind and never let the
/// caller's stream be closed under it, and it must reach the caller's end-of-stream exactly once.</summary>
public sealed class S3BodyStreamTests
{
    private static readonly byte[] Payload = "the quick brown fox jumps over the lazy dog"u8.ToArray();

    [Fact]
    public void A_put_body_is_not_seekable_and_has_no_length()
    {
        using var source = new MemoryStream(Payload);
        using var body = new S3BodyStream(source, Payload.Length);

        body.CanSeek.Should().BeFalse();
        body.Invoking(b => b.Length).Should().Throw<NotSupportedException>();
        body.Invoking(b => b.Seek(0, SeekOrigin.Begin)).Should().Throw<NotSupportedException>();
    }

    /// <summary>The one concession to the SDK's <c>UploadPart</c> path, which insists on a seekable base
    /// stream: the length is the declared one and the only permitted seek is to where the stream already is.</summary>
    [Fact]
    public void A_part_body_reports_the_declared_length_but_still_refuses_to_move()
    {
        using var source = new MemoryStream(Payload);
        using var body = new S3BodyStream(source, Payload.Length, declareSeekable: true);

        body.CanSeek.Should().BeTrue();
        body.Length.Should().Be(Payload.Length);
        body.Seek(0, SeekOrigin.Begin).Should().Be(0);
        body.Position = 0;

        body.ReadByte();

        body.Position.Should().Be(1);
        body.Invoking(b => b.Seek(0, SeekOrigin.Begin)).Should().Throw<NotSupportedException>();
        body.Invoking(b => b.Position = 0).Should().Throw<NotSupportedException>();
    }

    [Fact]
    public async Task It_stops_at_the_declared_length_and_hashes_what_it_hands_out()
    {
        var trailing = new byte[] { 1, 2, 3 };
        using var source = new MemoryStream([.. Payload, .. trailing]);
        var partMd5 = new IncrementalMd5();
        var objectMd5 = new IncrementalMd5();
        using var body = new S3BodyStream(source, Payload.Length, partMd5, objectMd5);

        using var read = new MemoryStream();
        await body.CopyToAsync(read, TestContext.Current.CancellationToken);

        read.ToArray().Should().Equal(Payload);
        body.BytesRead.Should().Be(Payload.Length);
        Convert.ToHexStringLower(partMd5.Finish()).Should().Be(Convert.ToHexStringLower(MD5.HashData(Payload)));
        Convert.ToHexStringLower(objectMd5.Finish()).Should().Be(Convert.ToHexStringLower(MD5.HashData(Payload)));
    }

    [Fact]
    public async Task DrainAsync_reaches_the_callers_end_of_stream()
    {
        var source = new EofRecordingStream(Payload);
        using var body = new S3BodyStream(source, Payload.Length);
        using var read = new MemoryStream();
        await body.CopyToAsync(read, TestContext.Current.CancellationToken);

        source.ReadToEof.Should().BeFalse("the body stops at the declared length, before the caller's EOF");

        await body.DrainAsync("content", TestContext.Current.CancellationToken);

        // Core's hashing stream finalises the blob hash on exactly this read (DS §6.1).
        source.ReadToEof.Should().BeTrue();
    }

    [Fact]
    public async Task DrainAsync_rejects_a_caller_holding_more_than_it_declared()
    {
        using var source = new MemoryStream([.. Payload, .. new byte[] { 9 }]);
        using var body = new S3BodyStream(source, Payload.Length);
        using var read = new MemoryStream();
        await body.CopyToAsync(read, TestContext.Current.CancellationToken);

        var act = async () => await body.DrainAsync("content", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<StorageException>();
    }

    [Fact]
    public async Task A_short_caller_stream_is_reported_as_a_length_mismatch()
    {
        using var source = new MemoryStream(Payload);
        using var body = new S3BodyStream(source, Payload.Length + 10);
        using var read = new MemoryStream();
        await body.CopyToAsync(read, TestContext.Current.CancellationToken);

        body.SawEarlyEof.Should().BeTrue();
        body.Translate(new InvalidOperationException("transport"), "part").Should().BeOfType<StorageException>();
    }

    [Fact]
    public async Task A_caller_fault_is_rethrown_unchanged()
    {
        using var body = new S3BodyStream(new ThrowingStream(), 10);

        var read = async () => await body.ReadAsync(new byte[4], TestContext.Current.CancellationToken);
        await read.Should().ThrowAsync<ThrowingStreamException>();

        body.CallerFault.Should().BeOfType<ThrowingStreamException>();
        body.Invoking(b => b.Translate(new InvalidOperationException("wrapped by the SDK"), "part"))
            .Should().Throw<ThrowingStreamException>();
    }

    [Fact]
    public void Disposing_the_body_leaves_the_callers_stream_open()
    {
        using var source = new MemoryStream(Payload);

        using (var body = new S3BodyStream(source, Payload.Length))
        {
            body.ReadByte();
        }

        source.ReadByte().Should().NotBe(-1, "the SDK disposes the request body, but Core owns the content stream");
    }
}
