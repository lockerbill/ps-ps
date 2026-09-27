using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Abstractions;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>The <c>WritePartAsync</c> overload S3 <c>UploadPartCopy</c> uses (FS §14.2): a part whose content
/// is opened by the caller — a range of an existing object — instead of handed over as a request body. It is
/// the ordinary part write (DS §6.2): the same ordering, buffer, hash state and resend rules. What it adds is
/// only WHEN the content is opened (under the upload's lock, after validation) and that it is disposed.</summary>
public sealed class UploadSessionServiceOpenedContentTests
{
    private static BeginUploadRequest BeginRequest(long size) =>
        new(VirtualPath.Parse("/vol/dir/copied.bin"), size, null, null, null, null, false, "k_test", "rest");

    [Fact]
    public async Task Opened_parts_go_through_the_same_order_buffer_and_hash_as_streamed_ones()
    {
        using var harness = new ServiceTestHarness();
        harness.Settings.Current.Upload.PartSize = 4;
        harness.AddPartition("p1");
        var content = RandomNumberGenerator.GetBytes(10);
        var ct = TestContext.Current.CancellationToken;
        var opened = new List<TrackingStream>();

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);

        // Part 3 first: buffered behind the gap, exactly as a streamed part 3 would be.
        var early = await harness.Sessions.WritePartAsync(begun.UploadId, 3, 2, Opener(content[8..10], opened), ct);
        early.Buffered.Should().BeTrue();
        early.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(content[8..10])));
        harness.Metrics.Bytes(PspsMetricValues.In, "p1").Should().Be(0, "a buffered part has not reached the partition");

        var first = await harness.Sessions.WritePartAsync(begun.UploadId, 1, 4, Opener(content[0..4], opened), ct);
        first.Buffered.Should().BeFalse();
        first.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(content[0..4])));

        // Part 2 is forwarded and part 3 drained behind it.
        var second = await harness.Sessions.WritePartAsync(begun.UploadId, 2, 4, Opener(content[4..8], opened), ct);
        second.NextPart.Should().Be(4);
        second.BytesReceived.Should().Be(10);

        // A copied part counts `in` when it is forwarded, like any part (DS §13).
        harness.Metrics.Bytes(PspsMetricValues.In, "p1").Should().Be(10);

        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);
        outcome.Node.Blob!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));

        opened.Should().HaveCount(3).And.OnlyContain(s => s.Disposed, "the session disposes what it opened");
    }

    [Fact]
    public async Task A_part_the_session_refuses_is_never_opened()
    {
        using var harness = new ServiceTestHarness();
        harness.Settings.Current.Upload.PartSize = 4;
        harness.AddPartition("p1");
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;

        Task<Stream> Open(CancellationToken _)
        {
            calls++;
            return Task.FromResult<Stream>(new MemoryStream(new byte[4]));
        }

        var begun = await harness.Sessions.BeginAsync(BeginRequest(10), ct);

        // Wrong length for part 1 of a 4-byte-part session, and a part past the declared size.
        var wrongSize = () => harness.Sessions.WritePartAsync(begun.UploadId, 1, 3, Open, ct);
        await wrongSize.Should().ThrowAsync<ValidationException>();

        var beyond = () => harness.Sessions.WritePartAsync(begun.UploadId, 4, 4, Open, ct);
        await beyond.Should().ThrowAsync<ValidationException>();

        var unknown = () => harness.Sessions.WritePartAsync("up_missing", 1, 4, Open, ct);
        await unknown.Should().ThrowAsync<NotFoundException>();

        calls.Should().Be(0, "nothing is read from the source for a part that was going to be refused");
    }

    private static Func<CancellationToken, Task<Stream>> Opener(byte[] data, List<TrackingStream> opened) =>
        _ =>
        {
            var stream = new TrackingStream(data);
            opened.Add(stream);
            return Task.FromResult<Stream>(stream);
        };

    private sealed class TrackingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
