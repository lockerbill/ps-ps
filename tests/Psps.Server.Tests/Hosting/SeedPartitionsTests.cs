using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Index;
using Psps.Server.Hosting;
using Psps.Server.Tests.Fakes;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Hosting;

/// <summary><c>PSPS_SEED_PARTITIONS</c> (FS §18, M11.5): the dev Compose profile's zero-setup partitions. The
/// variable stays set for the life of the container, so EVERY restart replays it — the facts that matter
/// most are therefore about the second start: it creates nothing, changes nothing and does not fail, even
/// when the seed has since been edited. A seed carries provider secrets straight from the environment, so it
/// is stored encrypted and never reaches a log line, whether the add succeeds or fails. A seed the add
/// refuses fails startup (fail-fast): a dev stack that came up without the partition it was told to create
/// would only fail later, somewhere less obvious.</summary>
public sealed class SeedPartitionsTests : IDisposable
{
    private const string Canary = "CANARY-seeded-s3-secret-5d2c80";
    private const string KeyCanary = "CANARYAKID0000SEED";

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "psps-tests", "seed-" + Ulid.NewString());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_scratch))
            {
                Directory.Delete(_scratch, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Teardown tidiness only.
        }
    }

    [Fact]
    public async Task The_first_start_creates_every_seed_with_its_tags_and_priority()
    {
        var seed = LocalSeed(("seed-a", Dir("a"), ["fast", "local"], 7), ("seed-b", Dir("b"), null, null));

        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.CreateDefaultPartition = false;
            o.SeedPartitionsJson = seed;
        });

        var partitions = await PartitionsAsync(factory);
        partitions.Select(p => p.Name).Should().BeEquivalentTo(["seed-a", "seed-b"]);

        var a = partitions.Single(p => p.Name == "seed-a");
        a.Provider.Should().Be("localfs");
        a.Tags.Should().Equal("fast", "local");
        a.Priority.Should().Be(7);
        a.CapacityOverrideBytes.Should().Be(5L * 1024 * 1024 * 1024);
        JsonNode.Parse(a.ConfigJson)!["path"]!.GetValue<string>().Should().Be(Dir("a"));

        var b = partitions.Single(p => p.Name == "seed-b");
        b.Tags.Should().BeEmpty();
        b.Priority.Should().Be(0);

        // Created through the same path as POST /v1/partitions, so the API sees them like any other.
        using var client = factory.CreateClient();
        var listed = await client.GetFromJsonAsync<JsonElement>("/v1/partitions", Ct);
        listed.EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().BeEquivalentTo(["seed-a", "seed-b"]);
    }

    [Fact]
    public async Task A_restart_with_the_same_seed_changes_nothing()
    {
        // seed-a's root already holds a file, so its add enqueues an import (FS §4.4) — the job a replayed
        // seed would enqueue a second time if it re-added anything.
        var existing = Path.Combine(Dir("a"), "ps-ps", "imported", "hello.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        await File.WriteAllTextAsync(existing, "already here", Ct);

        var seed = LocalSeed(("seed-a", Dir("a"), ["x"], 1), ("seed-b", Dir("b"), null, null));

        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.CreateDefaultPartition = false;
            o.SeedPartitionsJson = seed;
        });

        var before = await PartitionsAsync(factory);
        (await RescanJobsAsync(factory)).Should().HaveCount(1, "seed-a's root had content and seed-b's did not");

        var mark = factory.Logs.Mark();
        await factory.RestartAsync();

        var after = await PartitionsAsync(factory);
        after.Select(p => (p.Id, p.Name, p.UpdatedAt, p.ConfigJson))
            .Should().BeEquivalentTo(before.Select(p => (p.Id, p.Name, p.UpdatedAt, p.ConfigJson)));
        (await RescanJobsAsync(factory)).Should().HaveCount(1, "a replayed seed enqueues no second import");
        factory.Logs.WarningsSince(mark).Should().BeEmpty();
    }

    [Fact]
    public async Task A_seed_whose_name_exists_with_a_different_config_is_left_alone_with_one_information_line()
    {
        PspsFactoryOptions options = null!;
        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            options = o;
            o.CreateDefaultPartition = false;
            o.SeedPartitionsJson = LocalSeed(("seed-edit", Dir("original"), ["before"], 1));
        });

        var before = (await PartitionsAsync(factory)).Single();

        options.SeedPartitionsJson = LocalSeed(("seed-edit", Dir("edited"), ["after"], 9));
        var mark = factory.Logs.Mark();
        await factory.RestartAsync();

        var after = (await PartitionsAsync(factory)).Single();
        after.Id.Should().Be(before.Id);
        after.UpdatedAt.Should().Be(before.UpdatedAt);
        after.ConfigJson.Should().Be(before.ConfigJson, "seeding creates; it never edits an existing partition");
        after.Tags.Should().Equal("before");
        after.Priority.Should().Be(1);
        Directory.Exists(Dir("edited")).Should().BeFalse("the edited seed's directory was never touched");

        var logged = factory.Logs.TextSince(mark);
        logged.Split('\n').Count(line => line.Contains("seed-edit", StringComparison.Ordinal) && line.Contains("already exists", StringComparison.Ordinal))
            .Should().Be(1, "one line per skipped seed per start");
        factory.Logs.WarningsSince(mark).Should().BeEmpty("a skipped seed is Information, not a Warning");
    }

    [Fact]
    public async Task A_seeded_secret_is_encrypted_and_never_logged()
    {
        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.CreateDefaultPartition = false;
            o.SeedPartitionsJson = S3Seed("seed-s3");
            o.ConfigureServices = s => s.ReplaceAdapterFactory(new StubS3AdapterFactory(Dir("s3")));
        });

        var partition = (await PartitionsAsync(factory)).Single();
        var stored = JsonNode.Parse(partition.ConfigJson)!.AsObject();
        stored["secretAccessKey"]!.GetValue<string>().Should().StartWith("enc:v1:");
        stored["accessKeyId"]!.GetValue<string>().Should().StartWith("enc:v1:");
        partition.ConfigJson.Should().NotContain(Canary).And.NotContain(KeyCanary);
        stored["bucket"]!.GetValue<string>().Should().Be("psps-dev", "only x-secret fields are encrypted");

        var logged = factory.Logs.TextSince(0);
        logged.Should().NotContain(Canary).And.NotContain(KeyCanary);

        // A restart replays the same secret-bearing variable; it must not surface then either.
        await factory.RestartAsync();
        factory.Logs.TextSince(0).Should().NotContain(Canary).And.NotContain(KeyCanary);
    }

    [Fact]
    public async Task A_seed_the_add_refuses_fails_startup_by_name_never_turns_ready_and_logs_no_secret()
    {
        var logs = new CapturingLogSink();
        var readiness = new ReadinessState();
        var dataDir = Dir("data");

        var act = async () => await PspsFactory.CreateAsync(o =>
        {
            o.CreateDefaultPartition = false;
            o.DataDir = dataDir;
            o.LogSink = logs;
            o.SeedPartitionsJson = S3Seed("seed-broken");
            o.ConfigureServices = s =>
            {
                s.ReplaceAdapterFactory(new StubS3AdapterFactory(Dir("s3"), healthy: false));
                s.AddSingleton(readiness);
            };
        });

        var thrown = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Message.Should().Contain("seed-broken").And.Contain("PSPS_SEED_PARTITIONS");
        AllMessages(thrown).Should().NotContain(Canary).And.NotContain(KeyCanary);

        readiness.Ready.Should().BeFalse("/readyz answers from this flag, and a failed seed must never set it");
        logs.TextSince(0).Should().NotContain(Canary).And.NotContain(KeyCanary);

        ClearPool(dataDir);
    }

    [Fact]
    public async Task A_seed_list_that_does_not_parse_fails_startup_naming_the_variable()
    {
        var dataDir = Dir("data");

        var act = async () => await PspsFactory.CreateAsync(o =>
        {
            o.CreateDefaultPartition = false;
            o.DataDir = dataDir;
            o.SeedPartitionsJson = """[{ "name": "x", "provider": "localfs" }]""";
        });

        (await act.Should().ThrowAsync<Core.Errors.ValidationException>()).Which.Message
            .Should().Contain("PSPS_SEED_PARTITIONS[0].config");

        ClearPool(dataDir);
    }

    // ------------------------------------------------------------ helpers

    private string Dir(string name) => Path.Combine(_scratch, name);

    private static string LocalSeed(params (string Name, string Path, string[]? Tags, int? Priority)[] seeds) =>
        new JsonArray([.. seeds.Select(s =>
        {
            var o = new JsonObject
            {
                ["name"] = s.Name,
                ["provider"] = "localfs",
                ["config"] = new JsonObject { ["path"] = s.Path, ["capacityBytes"] = 5L * 1024 * 1024 * 1024 },
            };
            if (s.Tags is not null)
            {
                o["tags"] = new JsonArray([.. s.Tags.Select(t => (JsonNode?)t)]);
            }

            if (s.Priority is not null)
            {
                o["priority"] = s.Priority.Value;
            }

            return (JsonNode?)o;
        })]).ToJsonString();

    private static string S3Seed(string name) => new JsonArray(new JsonObject
    {
        ["name"] = name,
        ["provider"] = "s3",
        ["config"] = new JsonObject
        {
            ["endpoint"] = "http://minio.invalid:9000",
            ["bucket"] = "psps-dev",
            ["accessKeyId"] = KeyCanary,
            ["secretAccessKey"] = Canary,
            ["forcePathStyle"] = true,
            ["capacityBytes"] = 10L * 1024 * 1024 * 1024,
        },
    }).ToJsonString();

    private static async Task<IReadOnlyList<Partition>> PartitionsAsync(PspsFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPartitionRepository>().GetAllAsync(Ct);
    }

    private static async Task<IReadOnlyList<Job>> RescanJobsAsync(PspsFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var page = await scope.ServiceProvider.GetRequiredService<IJobRepository>().ListAsync(null, JobKinds.Rescan, null, 100, Ct);
        return page.Items;
    }

    private static string AllMessages(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            messages.Add(e.ToString());
        }

        return string.Join("\n", messages);
    }

    private static void ClearPool(string dataDir)
    {
        using var connection = new SqliteConnection(IndexServiceCollectionExtensions.BuildConnectionString(dataDir));
        SqliteConnection.ClearPool(connection);
    }
}
