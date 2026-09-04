using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Ids;

namespace Psps.Adapters.LocalFs;

/// <summary>Creates <see cref="IStorageAdapter"/>s backed by a directory on the local filesystem
/// (DS §7.1).</summary>
public sealed class LocalFsAdapterFactory : IStorageAdapterFactory
{
    public string ProviderKind => "localfs";

    public ConfigSchema ConfigSchema { get; } = new(
    [
        new ConfigField("path", "string", Required: true, Secret: false, Description: "Absolute directory on the local filesystem to store files under."),
        new ConfigField("capacityBytes", "integer", Required: false, Secret: false, Description: "Caps reported capacity instead of using the drive's free space."),
        new ConfigField("usedBytesCacheSeconds", "integer", Required: false, Secret: false, Description: "How long a used-bytes tree walk is cached for (default 60; 0 disables the cache)."),
    ]);

    public IOAuthFlow? OAuth => null;

    /// <summary>A <c>path</c> that is not fully qualified resolves against the *server process's* working
    /// directory — which differs between a container, a service and a developer shell — so the same partition
    /// would point at different directories on different starts. Required to be absolute at add time (M1
    /// final-review residual (c)), where it is a 400 naming the field rather than a mystery 502 later.
    ///
    /// <para><c>IsPathFullyQualified</c>, not <c>IsPathRooted</c>: on Windows the latter accepts the
    /// drive-relative <c>C:foo</c>, which is exactly the working-directory dependence this rejects.</para></summary>
    public IReadOnlyList<string> ValidateConfig(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.TryGetPropertyValue("path", out var node) &&
            node is not null &&
            node.GetValueKind() == JsonValueKind.String &&
            !Path.IsPathFullyQualified(node.GetValue<string>()))
        {
            return ["'path' must be absolute."];
        }

        return [];
    }

    public async Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ct.ThrowIfCancellationRequested();

        var localFsConfig = LocalFsConfig.Parse(config.Config);
        var rootName = string.IsNullOrEmpty(config.Root) ? "ps-ps" : config.Root;

        // The partition's root is caller-supplied too, and Path.Combine happily accepts a rooted or
        // escaping value ("..", "/etc", "C:evil") by discarding `path` — so it gets the same containment
        // check the adapter applies to every object path. Thrown as a StorageException, which
        // PartitionService.AddAsync surfaces as the partition's pre-flight failure.
        var root = Path.Combine(localFsConfig.Path, rootName);
        PathContainment.RequireInsideRoot(root, PathContainment.RootPrefix(localFsConfig.Path));

        var caseSensitive = await ProbeCaseSensitivityAsync(root, ct).ConfigureAwait(false);

        return new LocalFsAdapter(root, localFsConfig.CapacityBytes, caseSensitive, localFsConfig.UsedBytesCacheSeconds);
    }

    /// <summary>Creates <c>&lt;root&gt;/.psps-case-probe-&lt;ulid&gt;</c> and checks whether the same
    /// name in a different case resolves to the same file, to decide <see
    /// cref="AdapterCapabilities.CaseSensitive"/>. Best-effort: an inaccessible root is treated as
    /// case-insensitive (the safer default — Core then avoids relying on case to distinguish names).</summary>
    private static async Task<bool> ProbeCaseSensitivityAsync(string root, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(root);
            var probeName = $".psps-case-probe-{Ulid.NewString()}";
            var probePath = Path.Combine(root, probeName);

            await File.WriteAllBytesAsync(probePath, [], ct).ConfigureAwait(false);
            try
            {
                var differentCasePath = Path.Combine(root, probeName.ToUpperInvariant());
                return !File.Exists(differentCasePath);
            }
            finally
            {
                File.Delete(probePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
