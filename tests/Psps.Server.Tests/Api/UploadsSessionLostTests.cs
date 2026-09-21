using System.Globalization;
using System.Net;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary>What a provider that has DROPPED a resumable session looks like over HTTP (DS §6.2). Drive's
/// session URIs and OneDrive's upload URLs both expire — a week, or the moment the upload is cancelled — and
/// both adapters report that as <see cref="StorageSessionLostException"/>, on the part write and on the
/// rewind probe alike; this is the end of the wire that says what a client sees.
///
/// <para>It is deliberately not corruption (<c>409 UploadCorrupted</c>) and not a provider outage
/// (<c>503</c>): nobody can ever resume the session, so the only honest answer is 410 <c>UploadExpired</c>
/// and a torn-down row, which is what tells a client to start again rather than retry. The fault is injected
/// on a LocalFs partition through <see cref="FaultyAdapterControl"/>, so the mapping is exercised without a
/// Drive or OneDrive account.</para></summary>
public sealed class UploadsSessionLostTests : IAsyncLifetime
{
    private const string Partition = "faulty-session-lost";

    private const int PartSize = 64 * 1024;

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        FaultyAdapterControl.Reset(Partition);

        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.RegisterFaultyLocalFs = true;
            options.CreateDefaultPartition = false;
            options.ExtraConfig["Upload:PartSize"] = PartSize.ToString(CultureInfo.InvariantCulture);
        });

        await _factory.AddPartitionAsync(Partition, "localfs-faulty");
    }

    public async ValueTask DisposeAsync()
    {
        FaultyAdapterControl.Reset(Partition);
        await _factory.DisposeAsync();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_session_the_provider_has_dropped_is_410_UploadExpired_and_the_row_is_gone()
    {
        using var client = _factory.CreateClient();

        var payload = TestData.RandomBytes(PartSize, seed: 7301);
        var session = await UploadsApiTests.BeginAsync(client, "/vol/lost.bin", payload.Length, Ct);

        FaultyAdapterControl.For(Partition).FaultInjector = (op, _) => op == FaultyAdapter.OpWritePart
            ? new StorageSessionLostException("localfs", "the upload session is gone.", 404)
            : null;

        using (var part = await client.PutPartAsync(session.UploadId, 1, payload, Ct))
        {
            part.StatusCode.Should().Be(HttpStatusCode.Gone);
            (await Envelope.ReadAsync(part, Ct)).Code.Should().Be("UploadExpired");
        }

        // The teardown has to have happened, or the client would be told to start again while a row it can
        // still see says otherwise.
        FaultyAdapterControl.For(Partition).FaultInjector = null;

        using var status = await client.GetAsync(UploadsHttp.UploadUri(session.UploadId), Ct);
        status.StatusCode.Should().Be(HttpStatusCode.NotFound, "the session row is torn down, not left expiring");
    }

    /// <summary>The same fault on the REHYDRATION rather than on the part write — the shape a real Drive
    /// session takes, where the probe that <c>RewindAsync</c> issues is the request that discovers the URI is
    /// gone. Same answer: nothing can be resumed, so 410 and start again.</summary>
    [Fact]
    public async Task A_session_lost_on_resume_is_410_UploadExpired_too()
    {
        using var client = _factory.CreateClient();

        var payload = TestData.RandomBytes(PartSize, seed: 7302);
        var session = await UploadsApiTests.BeginAsync(client, "/vol/lost-on-resume.bin", payload.Length, Ct);

        FaultyAdapterControl.For(Partition).FaultInjector = (op, _) => op == FaultyAdapter.OpRewind
            ? new StorageSessionLostException("localfs", "the upload session is gone.", 410)
            : null;

        using var part = await client.PutPartAsync(session.UploadId, 1, payload, Ct);

        part.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await Envelope.ReadAsync(part, Ct)).Code.Should().Be("UploadExpired");
    }
}
