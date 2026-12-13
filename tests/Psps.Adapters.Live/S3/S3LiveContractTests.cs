using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.Runtime;
using Amazon.S3;
using Psps.Adapters.Contract;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Live.S3;

/// <summary>The whole adapter contract, run against a real account (AWS, R2, B2, Wasabi, a self-hosted
/// MinIO — anything that speaks S3), so the settings <c>docs/providers/s3.md</c> documents can be proven
/// rather than asserted from provider references.
///
/// <para>Runs only when <c>PSPS_LIVE_S3_CONFIG</c> holds the adapter config as JSON — the same object
/// <c>POST /v1/partitions</c> takes (<c>endpoint</c>, <c>region</c>, <c>bucket</c>, <c>accessKeyId</c>,
/// <c>secretAccessKey</c>, <c>forcePathStyle</c>, <c>capacityBytes</c>, optional <c>storageClass</c>).
/// Without it every fact skips, so this project stays safe in CI (CLAUDE.md: live provider tests never run
/// there and credentials are never committed). The tests write under a per-test prefix
/// (<see cref="StorageAdapterContractTests.UniquePath"/>) below <c>ps-ps/</c> and clean up after
/// themselves the same way the MinIO contract run does.</para>
///
/// <para>Run it with, e.g.:
/// <c>PSPS_LIVE_S3_CONFIG='{"endpoint":"https://s3.eu-central-1.amazonaws.com","region":"eu-central-1",
/// "bucket":"my-bucket","accessKeyId":"...","secretAccessKey":"...","forcePathStyle":false,
/// "capacityBytes":10737418240}' dotnet test tests/Psps.Adapters.Live</c>.</para></summary>
public sealed class S3LiveContractTests : StorageAdapterContractTests, IDisposable
{
    private const string ConfigVariable = "PSPS_LIVE_S3_CONFIG";
    private const string RootName = "ps-ps";

    /// <summary>Parsed once for the whole class: the variable cannot change mid-run, and re-parsing it per
    /// fact would repeat the same failure message for every one of them.</summary>
    private static readonly JsonObject? LiveConfig = ReadConfig();

    private IAmazonS3? _rawClient;

    /// <summary>S3 rejects every part but the last below 5 MiB, so the inherited resumable round-trips pad
    /// their leading parts to it — exactly as the MinIO run does.</summary>
    protected override int MinNonFinalPartSize => 5 * 1024 * 1024;

    protected override long? ConfiguredCapacityBytes =>
        LiveConfig is not null && LiveConfig.TryGetPropertyValue("capacityBytes", out var node) && node is not null
            ? node.GetValue<long>()
            : null;

    public void Dispose() => _rawClient?.Dispose();

    protected override Task<IStorageAdapter> CreateAdapterAsync()
    {
        var config = RequireConfig();
        var partition = new PartitionConfig("p_live", "live", RootName, (JsonObject)config.DeepClone());
        return new S3AdapterFactory().CreateAsync(partition, CancellationToken.None);
    }

    protected override async Task<byte[]?> ReadRawAsync(ProviderPath path)
    {
        var config = RequireConfig();
        var client = _rawClient ??= BuildRawClient(config);

        try
        {
            using var response = await client.GetObjectAsync(Text(config, "bucket"), RootName + "/" + path.Value);
            using var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer);
            return buffer.ToArray();
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "NoSuchKey" or "NotFound")
        {
            return null;
        }
    }

    private static JsonObject? ReadConfig()
    {
        var raw = Environment.GetEnvironmentVariable(ConfigVariable);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return JsonNode.Parse(raw) as JsonObject
            ?? throw new InvalidOperationException($"{ConfigVariable} must be a JSON object in the s3 adapter config shape.");
    }

    private static IAmazonS3 BuildRawClient(JsonObject config)
    {
        var endpoint = Text(config, "endpoint");

        return new AmazonS3Client(
            new BasicAWSCredentials(Text(config, "accessKeyId"), Text(config, "secretAccessKey")),
            new AmazonS3Config
            {
                ServiceURL = endpoint,
                ForcePathStyle = config.TryGetPropertyValue("forcePathStyle", out var pathStyle) && pathStyle is not null
                    ? pathStyle.GetValue<bool>()
                    : true,
                AuthenticationRegion = config.TryGetPropertyValue("region", out var region) && region is not null
                    ? region.GetValue<string>()
                    : "us-east-1",
                UseHttp = endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            });
    }

    private static string Text(JsonObject config, string name) =>
        config.TryGetPropertyValue(name, out var node) && node is not null && node.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>()
            : throw new InvalidOperationException($"{ConfigVariable} is missing the string field '{name}'.");

    private static JsonObject RequireConfig()
    {
        if (LiveConfig is null)
        {
            Assert.Skip($"{ConfigVariable} not set");
        }

        // Assert.Skip throws, so this is only ever reached with a config; the suppression is for the
        // compiler, which does not know that.
        return LiveConfig!;
    }
}
