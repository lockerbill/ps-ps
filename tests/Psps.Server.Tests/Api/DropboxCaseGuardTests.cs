using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Fakes;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary>M10.9's Dropbox case-insensitivity fact, over HTTP (DS §7.5, M10.3's case-insensitive-sibling
/// guard): Dropbox matches names case-insensitively, so writing <c>Report.txt</c> and then asking Core to
/// write <c>report.txt</c> on the same partition must answer <c>409</c>, never a silent second write.
///
/// <para>Runs against a REAL Dropbox partition when <c>PSPS_LIVE_DROPBOX_CONFIG</c> names one — proving the
/// real adapter really does not advertise <see cref="AdapterCapabilities.CaseSensitive"/> — otherwise against
/// a scripted stand-in: a <see cref="FakeOAuthAdapterFactory"/> registered under the <c>dropbox</c> provider
/// kind, with <see cref="AdapterCapabilities.CaseSensitive"/> explicitly suppressed so the guard fires
/// deterministically in the normal suite with no live account and no dependence on the host filesystem's own
/// case sensitivity (the same problem <c>UploadsCaseGuardTests</c> solves for LocalFs).</para></summary>
public sealed class DropboxCaseGuardTests : IAsyncLifetime
{
    private const string ConfigVariable = "PSPS_LIVE_DROPBOX_CONFIG";
    private const string Partition = "dropbox-case";

    private PspsFactory _factory = null!;
    private bool _isLive;

    public async ValueTask InitializeAsync()
    {
        var live = ReadLiveConfig();
        _isLive = live is not null;

        if (live is null)
        {
            FaultyAdapterControl.Reset(Partition);
            FaultyAdapterControl.For(Partition).SuppressedCapabilities = AdapterCapabilities.CaseSensitive;

            _factory = await PspsFactory.CreateAsync(options =>
            {
                options.CreateDefaultPartition = false;
                options.ConfigureServices = services =>
                    services.ReplaceAdapterFactory(new FakeOAuthAdapterFactory("dropbox"));
            });

            var partitionPath = Path.Combine(_factory.PartitionsRoot, Partition);
            Directory.CreateDirectory(partitionPath);

            using var client = _factory.CreateClient();
            using var response = await client.PostAsJsonAsync(
                "/v1/partitions",
                new { name = Partition, provider = "dropbox", config = new { path = partitionPath, refreshToken = "fake-refresh-token" } },
                PspsJsonOptions.Web);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                throw new InvalidOperationException($"Failed to create stand-in partition '{Partition}': {response.StatusCode} {body}");
            }
        }
        else
        {
            _factory = await PspsFactory.CreateAsync(options => options.CreateDefaultPartition = false);

            using var client = _factory.CreateClient();
            using var response = await client.PostAsJsonAsync(
                "/v1/partitions",
                new { name = Partition, provider = "dropbox", config = live },
                PspsJsonOptions.Web);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                throw new InvalidOperationException($"Failed to create live Dropbox partition '{Partition}': {response.StatusCode} {body}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        FaultyAdapterControl.Reset(Partition);

        try
        {
            if (_isLive)
            {
                // A real Dropbox account must not accumulate this fact's file across runs: ps-ps' own trash
                // would otherwise hold it forever (nothing else ever purges a test account), so this asks for
                // a PERMANENT delete rather than the ordinary trash move every other cleanup in this suite
                // relies on the temp data directory being thrown away for. A 404 is fine — the fact failed
                // before it created the file, or never ran — and must not bury the fact's own failure under a
                // teardown one.
                using var client = _factory.CreateClient();
                using var response = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/Report.txt", permanent: true));
                if (response.StatusCode != HttpStatusCode.NotFound)
                {
                    response.EnsureSuccessStatusCode();
                }
            }
        }
        finally
        {
            await _factory.DisposeAsync();
        }
    }

    /// <summary>A client error distinct from <c>AlreadyExists</c>, because a silent write to whatever
    /// candidate placement picked would hide the collision rather than report it.</summary>
    [Fact]
    public async Task A_name_that_differs_only_by_case_from_an_existing_sibling_is_409_Conflict()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var original = TestData.RandomBytes(16, seed: 27);

        using (var first = await client.PutContentAsync("/vol/Report.txt", original, ct: ct))
        {
            first.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using var response = await client.PutContentAsync("/vol/report.txt", TestData.RandomBytes(16, seed: 28), ct: ct);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("Conflict");

        // The exact original spelling is untouched, byte for byte: the guard rejected before ever touching
        // the provider, so a same-length overwrite (seed 28 is also 16 bytes) cannot be mistaken for it.
        (await client.GetBytesAsync("/vol/Report.txt", ct)).Should().Equal(original);
    }

    private static JsonObject? ReadLiveConfig()
    {
        var raw = Environment.GetEnvironmentVariable(ConfigVariable);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return JsonNode.Parse(raw) as JsonObject
            ?? throw new InvalidOperationException($"{ConfigVariable} must be a JSON object in the dropbox adapter config shape.");
    }
}
