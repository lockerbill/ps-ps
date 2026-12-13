using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>FS §20 scenario 1 (task-7-brief.md), scaled 1/64 for a unit-test-speed run: the spec calls for
/// three LocalFs partitions of 1 GiB/2 GiB/5 GiB and 30 uploads of 200 MiB with no rules; every number below —
/// the three capacities, the per-file size, and the 512 KiB/2 % headroom — is the spec's own number divided by
/// 64 (1 GiB/64 = 16 MiB, 2 GiB/64 = 32 MiB, 5 GiB/64 = 80 MiB, 200 MiB/64 = 3.125 MiB), so the shape of the
/// scenario (headroom respected, fuller partitions used last, status totals equal the sums) is unchanged, only
/// its scale. Usable capacity across all three partitions is Σ(capacity − headroom) ≈ 125.26 MiB, comfortably
/// above the 93.75 MiB (30 × 3.125 MiB) actually uploaded, so — per the scaling ruling — every upload must
/// succeed; nothing here is expected to hit <c>507</c>.</summary>
public sealed class Scenario1PlacementTests : IAsyncLifetime
{
    private const long HeadroomBytesSetting = 512 * 1024;
    private const double HeadroomPercentSetting = 2;
    private const long FileSize = 3_276_800; // 3.125 MiB
    private const int FileCount = 30;

    private static readonly (string Name, long CapacityBytes)[] Partitions =
    [
        ("part-16mib", 16L * 1024 * 1024),
        ("part-32mib", 32L * 1024 * 1024),
        ("part-80mib", 80L * 1024 * 1024),
    ];

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o => o.CreateDefaultPartition = false);

        using var client = _factory.CreateClient();
        foreach (var (name, capacity) in Partitions)
        {
            await _factory.AddLocalFsPartitionAsync(name, capacity);
            using var patch = await client.PatchAsJsonAsync(
                $"/v1/partitions/{name}",
                new { headroomBytes = HeadroomBytesSetting, headroomPercent = HeadroomPercentSetting },
                PspsJsonOptions.Web,
                TestContext.Current.CancellationToken);
            patch.EnsureSuccessStatusCode();
        }
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Thirty_uploads_with_no_rules_fill_most_free_first_and_respect_headroom()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var expectedSequence = SimulateGreedy();

        var actualSequence = new List<string>();
        for (var i = 0; i < FileCount; i++)
        {
            var payload = TestData.RandomBytes((int)FileSize, seed: 20260904 + i);
            using var response = await client.PutContentAsync($"/vol/f{i:D2}", payload, ct: ct);

            response.StatusCode.Should().Be(
                HttpStatusCode.Created,
                $"upload {i} must succeed: usable capacity ({UsableBytes()} bytes) exceeds the {FileCount * FileSize}-byte total uploaded");
            actualSequence.Add(response.Headers.GetValues("X-Psps-Partition").Single());
        }

        // The server's own most-free-first greedy placement (FS §5.4, no rules -> default rule, fallback
        // most-free), reproduced locally with the exact same headroom formula, must predict every single
        // placement decision, not just the general "fuller partitions used last" shape.
        actualSequence.Should().Equal(expectedSequence, "placement must follow the same most-free-first greedy rule the server implements");

        // Explicit spec assertion: the 80 MiB partition starts with by far the most free space, so it must
        // take the first few uploads.
        actualSequence.Take(4).Should().OnlyContain(name => name == "part-80mib", "the 80 MiB partition has the most free space at the start, so it must take the first uploads");

        using var partitionsResponse = await client.GetAsync("/v1/partitions", ct);
        partitionsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var partitionsJson = await partitionsResponse.JsonAsync(ct);
        foreach (var partition in partitionsJson.EnumerateArray())
        {
            var name = partition.GetProperty("name").GetString()!;
            if (Partitions.All(p => p.Name != name))
            {
                continue;
            }

            var capacity = Partitions.Single(p => p.Name == name).CapacityBytes;
            var headroom = EffectiveHeadroom(capacity);
            partition.GetProperty("usedBytes").GetInt64().Should().BeLessThanOrEqualTo(
                capacity - headroom,
                $"partition '{name}' must never end up using more than capacity - headroom");
        }

        using var statusResponse = await client.GetAsync("/v1/status", ct);
        statusResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var statusJson = await statusResponse.JsonAsync(ct);
        statusJson.GetProperty("totals").GetProperty("usedBytes").GetInt64().Should().Be(FileCount * FileSize);
        statusJson.GetProperty("totals").GetProperty("capacityBytes").GetInt64().Should().Be(Partitions.Sum(p => p.CapacityBytes));
    }

    /// <summary>Mirrors <c>ReservationService.HeadroomBytesFor</c>: the larger of the absolute and percentage
    /// headroom.</summary>
    private static long EffectiveHeadroom(long capacity) =>
        Math.Max(HeadroomBytesSetting, (long)(capacity * HeadroomPercentSetting / 100));

    private static long UsableBytes() => Partitions.Sum(p => p.CapacityBytes - EffectiveHeadroom(p.CapacityBytes));

    /// <summary>Reproduces <c>PlacementEngine</c>'s "most-free-first" ordering (free desc, then priority desc —
    /// every partition here has the default priority 0 — then name ordinal asc) against the same 30-upload
    /// sequence, so the server's actual <c>X-Psps-Partition</c> sequence can be compared to it exactly rather
    /// than only spot-checked.</summary>
    private static List<string> SimulateGreedy()
    {
        var used = Partitions.ToDictionary(p => p.Name, _ => 0L, StringComparer.Ordinal);
        var sequence = new List<string>();

        for (var i = 0; i < FileCount; i++)
        {
            var winner = Partitions
                .Select(p => (p.Name, Free: p.CapacityBytes - used[p.Name] - EffectiveHeadroom(p.CapacityBytes)))
                .OrderByDescending(x => x.Free)
                .ThenBy(x => x.Name, StringComparer.Ordinal)
                .First();

            sequence.Add(winner.Name);
            used[winner.Name] += FileSize;
        }

        return sequence;
    }
}
