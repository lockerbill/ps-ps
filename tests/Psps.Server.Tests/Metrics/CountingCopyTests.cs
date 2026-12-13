using FluentAssertions;
using Psps.Core.Abstractions;
using Psps.Server.Api.Rest;

namespace Psps.Server.Tests.Metrics;

/// <summary>The copy both download routes (REST/share and S3 <c>GetObject</c>) serve bodies through: it counts
/// the bytes the response actually accepted, so a client that goes away mid-body is counted for what it was
/// sent — not for what it was promised, and not for the chunk whose write failed (DS §13).</summary>
public sealed class CountingCopyTests
{
    [Fact]
    public async Task A_complete_copy_counts_every_byte_out_of_the_partition()
    {
        var metrics = new Recorder();
        var source = new MemoryStream(new byte[200_000]);
        using var destination = new MemoryStream();

        await ContentStreaming.CopyCountingAsync(source, destination, metrics, "p1", TestContext.Current.CancellationToken);

        destination.Length.Should().Be(200_000);
        metrics.Out.Should().Be(200_000);
        metrics.Partitions.Should().OnlyContain(p => p == "p1");
    }

    [Fact]
    public async Task A_client_that_goes_away_is_counted_for_the_writes_that_succeeded()
    {
        var metrics = new Recorder();
        var source = new MemoryStream(new byte[200_000]);
        await using var destination = new FailingAfterFirstWrite();

        var act = () => ContentStreaming.CopyCountingAsync(source, destination, metrics, "p1", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<IOException>();
        destination.Accepted.Should().BeGreaterThan(0);
        metrics.Out.Should().Be(destination.Accepted);
    }

    [Fact]
    public async Task A_download_with_no_partition_is_not_counted()
    {
        var metrics = new Recorder();
        using var destination = new MemoryStream();

        await ContentStreaming.CopyCountingAsync(new MemoryStream(new byte[10]), destination, metrics, null, TestContext.Current.CancellationToken);

        destination.Length.Should().Be(10);
        metrics.Out.Should().Be(0);
    }

    private sealed class Recorder : IPspsMetrics
    {
        public long Out { get; private set; }

        public List<string> Partitions { get; } = [];

        public void TransferBytes(string direction, string partition, long bytes)
        {
            direction.Should().Be(PspsMetricValues.Out);
            Out += bytes;
            Partitions.Add(partition);
        }

        public void ProviderRequest(string provider, string partition, string outcome)
        {
        }
    }

    /// <summary>Accepts one write, then fails every later one — a peer that reset the connection.</summary>
    private sealed class FailingAfterFirstWrite : MemoryStream
    {
        public long Accepted { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Accepted > 0)
            {
                throw new IOException("connection reset");
            }

            await base.WriteAsync(buffer, cancellationToken);
            Accepted += buffer.Length;
        }
    }
}
