using FluentAssertions;
using Psps.Core.Streams;

namespace Psps.Core.Tests.Streams;

public sealed class LengthEnforcingStreamTests
{
    [Fact]
    public void Reads_through_when_body_matches_expected_length()
    {
        var data = new byte[1000];
        Random.Shared.NextBytes(data);

        using var source = new MemoryStream(data);
        using var stream = new LengthEnforcingStream(source, data.Length);
        using var output = new MemoryStream();

        stream.CopyTo(output);

        output.ToArray().Should().Equal(data);
    }

    [Fact]
    public void Throws_LengthMismatchException_when_body_is_shorter_than_declared()
    {
        var data = new byte[100];
        using var source = new MemoryStream(data);
        using var stream = new LengthEnforcingStream(source, expectedLength: 200);
        var buffer = new byte[32];

        var act = () =>
        {
            while (stream.Read(buffer, 0, buffer.Length) > 0)
            {
            }
        };

        var exception = act.Should().Throw<LengthMismatchException>().Which;
        exception.Expected.Should().Be(200);
        exception.Actual.Should().Be(100);
    }

    [Fact]
    public void Throws_LengthMismatchException_when_body_is_longer_than_declared()
    {
        var data = new byte[300];
        using var source = new MemoryStream(data);
        using var stream = new LengthEnforcingStream(source, expectedLength: 200);
        var buffer = new byte[32];

        var act = () =>
        {
            while (stream.Read(buffer, 0, buffer.Length) > 0)
            {
            }
        };

        var exception = act.Should().Throw<LengthMismatchException>().Which;
        exception.Expected.Should().Be(200);
        exception.Actual.Should().BeGreaterThan(200);
    }

    [Fact]
    public async Task Async_reads_enforce_length_too()
    {
        var data = new byte[50];
        using var source = new MemoryStream(data);
        using var stream = new LengthEnforcingStream(source, expectedLength: 100);
        var buffer = new byte[16];

        var act = async () =>
        {
            while (await stream.ReadAsync(buffer, 0, buffer.Length, TestContext.Current.CancellationToken) > 0)
            {
            }
        };

        await act.Should().ThrowAsync<LengthMismatchException>();
    }

    [Fact]
    public void Exact_length_boundary_does_not_throw()
    {
        var data = new byte[64];
        Random.Shared.NextBytes(data);
        using var source = new MemoryStream(data);
        using var stream = new LengthEnforcingStream(source, expectedLength: 64);
        var buffer = new byte[8];
        var total = 0;
        int read;

        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
        }

        total.Should().Be(64);
    }
}
