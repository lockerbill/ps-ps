using System.Text.Json.Nodes;
using FluentAssertions;
using NSubstitute;
using Psps.Adapters.LocalFs;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.Fakes;

/// <summary><see cref="FaultyAdapter"/> wraps the <see cref="IUploadSession"/> it hands back, so a multipart
/// upload can be broken part-way through (mid-part, at complete, at abort) and not only at the moment the
/// session is opened. Without this, a fault injected for <c>writePart</c> would simply never fire.</summary>
public sealed class FaultyAdapterSessionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly PutResult SomePutResult =
        new(new ProviderRef("{}"), 3, null, null, null, null);

    private static (FaultyAdapter Adapter, IUploadSession Inner) Build()
    {
        var inner = Substitute.For<IUploadSession>();
        inner.WritePartAsync(Arg.Any<int>(), Arg.Any<Stream>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new PartResult(1, 3, null));
        inner.CompleteAsync(Arg.Any<CompleteOptions>(), Arg.Any<CancellationToken>()).Returns(SomePutResult);
        inner.Serialize().Returns("{\"state\":1}");
        inner.BytesAccepted.Returns(3L);
        inner.NextPartNumber.Returns(2);
        inner.SupportsUnorderedParts.Returns(true);

        var adapter = Substitute.For<IStorageAdapter>();
        adapter.BeginUploadAsync(Arg.Any<ProviderPath>(), Arg.Any<long?>(), Arg.Any<PutOptions>(), Arg.Any<CancellationToken>())
            .Returns(inner);
        adapter.ResumeUploadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(inner);

        return (new FaultyAdapter(adapter), inner);
    }

    private static Task<IUploadSession> OpenAsync(FaultyAdapter adapter) =>
        adapter.BeginUploadAsync(ProviderPath.Parse("vol/f.bin"), 3, new PutOptions(), Ct);

    [Fact]
    public async Task An_unfaulted_session_delegates_every_member_verbatim()
    {
        var (adapter, inner) = Build();

        await using var session = await OpenAsync(adapter);

        session.BytesAccepted.Should().Be(3);
        session.NextPartNumber.Should().Be(2);
        session.SupportsUnorderedParts.Should().BeTrue();
        (await session.WritePartAsync(1, new MemoryStream([1, 2, 3]), 3, Ct)).PartNumber.Should().Be(1);
        (await session.CompleteAsync(new CompleteOptions(), Ct)).Should().Be(SomePutResult);
        await session.AbortAsync(Ct);
        session.Serialize().Should().Be("{\"state\":1}");
        await inner.Received(1).AbortAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(FaultyAdapter.OpWritePart)]
    [InlineData(FaultyAdapter.OpRewind)]
    [InlineData(FaultyAdapter.OpComplete)]
    [InlineData(FaultyAdapter.OpAbort)]
    [InlineData(FaultyAdapter.OpSerialize)]
    public async Task Each_session_op_goes_through_the_injector(string op)
    {
        var (adapter, inner) = Build();
        var seen = new List<string>();
        adapter.FaultInjector = (actual, _) =>
        {
            seen.Add(actual);
            return string.Equals(actual, op, StringComparison.Ordinal)
                ? new StorageUnavailableException("fake", "provider is down")
                : null;
        };

        await using var session = await OpenAsync(adapter);

        var act = async () =>
        {
            switch (op)
            {
                case FaultyAdapter.OpWritePart:
                    await session.WritePartAsync(1, new MemoryStream([1, 2, 3]), 3, Ct);
                    break;
                case FaultyAdapter.OpRewind:
                    await session.RewindAsync(0, 1, Ct);
                    break;
                case FaultyAdapter.OpComplete:
                    await session.CompleteAsync(new CompleteOptions(), Ct);
                    break;
                case FaultyAdapter.OpAbort:
                    await session.AbortAsync(Ct);
                    break;
                default:
                    session.Serialize();
                    break;
            }
        };

        await act.Should().ThrowAsync<StorageUnavailableException>();
        seen.Should().Equal(FaultyAdapter.OpBeginUpload, op);

        // The fault must look like a provider that never did the work, not one that did it and then failed.
        await inner.DidNotReceive().WritePartAsync(Arg.Any<int>(), Arg.Any<Stream>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        await inner.DidNotReceive().RewindAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await inner.DidNotReceive().CompleteAsync(Arg.Any<CompleteOptions>(), Arg.Any<CancellationToken>());
        await inner.DidNotReceive().AbortAsync(Arg.Any<CancellationToken>());
        inner.DidNotReceive().Serialize();
    }

    [Fact]
    public async Task A_resumed_session_is_wrapped_too()
    {
        var (adapter, _) = Build();
        adapter.FaultInjector = (actual, _) => actual == FaultyAdapter.OpComplete
            ? new StorageAuthException("fake", "token expired")
            : null;

        await using var session = await adapter.ResumeUploadAsync("{\"state\":1}", Ct);
        var act = () => session.CompleteAsync(new CompleteOptions(), Ct);

        await act.Should().ThrowAsync<StorageAuthException>();
    }

    [Fact]
    public async Task Latency_applies_to_session_calls_as_well()
    {
        var (adapter, _) = Build();
        adapter.Latency = TimeSpan.FromMilliseconds(60);

        await using var session = await OpenAsync(adapter);

        var started = System.Diagnostics.Stopwatch.StartNew();
        await session.CompleteAsync(new CompleteOptions(), Ct);
        started.Stop();

        started.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(40), "a slow provider is slow inside its session too");
    }
}

/// <summary>Same session-wrapping behaviour as <see cref="FaultyAdapterSessionTests"/>, but over a real
/// <see cref="LocalFsAdapter"/> instead of a mocked <see cref="IStorageAdapter"/> — proves the fault
/// surfaces through the actual resumable session (<c>LocalFsUploadSession</c>), not just through a test
/// double shaped like one.</summary>
public sealed class FaultyAdapterOverLocalFsSessionTests(AdapterFixture fixture) : IClassFixture<AdapterFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<FaultyAdapter> CreateAdapterAsync()
    {
        var inner = new LocalFsAdapterFactory();
        var config = new PartitionConfig(
            "p_faulty_localfs_session",
            "test",
            "ps-ps",
            new JsonObject { ["path"] = fixture.RootPath });

        return new FaultyAdapter(await inner.CreateAsync(config, Ct).ConfigureAwait(false));
    }

    [Fact]
    public async Task An_injected_fault_on_writePart_surfaces_from_WritePartAsync()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = ProviderPath.Parse("faulty-session/write-part.bin");

        await using var session = await adapter.BeginUploadAsync(path, 3, new PutOptions(), Ct);
        adapter.FaultInjector = (op, _) => op == FaultyAdapter.OpWritePart
            ? new StorageUnavailableException("localfs", "provider is down")
            : null;

        var act = async () => await session.WritePartAsync(1, new MemoryStream([1, 2, 3]), 3, Ct);

        await act.Should().ThrowAsync<StorageUnavailableException>();
    }
}
