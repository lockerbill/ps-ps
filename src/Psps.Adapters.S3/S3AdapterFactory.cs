using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.S3;

/// <summary>Creates <see cref="IStorageAdapter"/>s over an S3-compatible bucket — AWS, R2, B2, MinIO and
/// anything else that speaks the API (DS §7.2).</summary>
public sealed partial class S3AdapterFactory : IStorageAdapterFactory
{
    public string ProviderKind => "s3";

    public ConfigSchema ConfigSchema { get; } = new(
    [
        new ConfigField("endpoint", "string", Required: true, Secret: false, Description: "Bucket endpoint URL, e.g. https://s3.eu-central-1.amazonaws.com."),
        new ConfigField("region", "string", Required: false, Secret: false, Description: "Signing region (default us-east-1; R2 uses 'auto')."),
        new ConfigField("bucket", "string", Required: true, Secret: false, Description: "Bucket name."),
        new ConfigField("accessKeyId", "string", Required: true, Secret: true, Description: "Access key id."),
        new ConfigField("secretAccessKey", "string", Required: true, Secret: true, Description: "Secret access key."),
        new ConfigField("forcePathStyle", "boolean", Required: false, Secret: false, Description: "Use path-style addressing (default true; required by MinIO and most non-AWS endpoints)."),
        new ConfigField("capacityBytes", "integer", Required: true, Secret: false, Description: "Capacity to report for this partition; buckets report no quota of their own."),
        new ConfigField("storageClass", "string", Required: false, Secret: false, Description: "Storage class for new objects, e.g. STANDARD."),
    ]);

    public IOAuthFlow? OAuth => null;

    /// <summary>The checks the schema cannot express. Run before an adapter is ever built, so a typo is a
    /// 400 naming the field rather than a 502 from a failed pre-flight.</summary>
    public IReadOnlyList<string> ValidateConfig(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var problems = new List<string>();

        if (TryGetString(config, "endpoint", out var endpoint) &&
            (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            problems.Add("'endpoint' must be an absolute http or https URL.");
        }

        if (TryGetString(config, "bucket", out var bucket) && !BucketName().IsMatch(bucket))
        {
            problems.Add("'bucket' must be 3-63 characters of lower-case letters, digits, '.' or '-', starting and ending alphanumeric.");
        }

        if (S3Config.TryReadInteger(config, "capacityBytes", out var capacityBytes) && capacityBytes <= 0)
        {
            problems.Add("'capacityBytes' must be greater than zero.");
        }

        if (TryGetString(config, "storageClass", out var storageClass) && string.IsNullOrWhiteSpace(storageClass))
        {
            problems.Add("'storageClass' must not be empty.");
        }

        return problems;
    }

    public Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ct.ThrowIfCancellationRequested();

        var s3Config = S3Config.Parse(config.Config);
        // Trailing slashes are collapsed here as well as in the adapter: a partition whose root was stored
        // as "ps-ps/" must not become the prefix "ps-ps//".
        var rootName = (string.IsNullOrEmpty(config.Root) ? "ps-ps" : config.Root).TrimEnd('/');
        var useHttp = s3Config.Endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

        var clientConfig = new AmazonS3Config
        {
            ServiceURL = s3Config.Endpoint,
            ForcePathStyle = s3Config.ForcePathStyle,
            AuthenticationRegion = s3Config.Region,
            UseHttp = useHttp,

            // Recent SDKs add CRC checksums to every request by default, which B2 and older MinIO reject
            // (DS §7.2); WHEN_REQUIRED keeps them for the calls that genuinely need one.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,

            // The adapter retries through its own Polly pipeline, which knows that a request carrying a
            // forward-only body can never be replayed (DS §5.3).
            MaxErrorRetry = 0,
        };

        var client = new AmazonS3Client(new BasicAWSCredentials(s3Config.AccessKeyId, s3Config.SecretAccessKey), clientConfig);

        IStorageAdapter adapter = new S3Adapter(
            client,
            s3Config.Bucket,
            rootName + "/",
            s3Config.CapacityBytes,
            s3Config.StorageClass,
            S3Limits.Default,
            S3ResilienceOptions.Default);

        return Task.FromResult(adapter);
    }

    private static bool TryGetString(JsonObject config, string name, out string value)
    {
        if (config.TryGetPropertyValue(name, out var node) && node is not null && node.GetValueKind() == JsonValueKind.String)
        {
            value = node.GetValue<string>();
            return true;
        }

        value = "";
        return false;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$")]
    private static partial Regex BucketName();
}
