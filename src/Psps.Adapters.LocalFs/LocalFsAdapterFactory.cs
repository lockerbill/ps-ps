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
    ]);

    public IOAuthFlow? OAuth => null;

    public async Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ct.ThrowIfCancellationRequested();

        var localFsConfig = LocalFsConfig.Parse(config.Config);
        var root = Path.Combine(localFsConfig.Path, string.IsNullOrEmpty(config.Root) ? "ps-ps" : config.Root);

        var caseSensitive = await ProbeCaseSensitivityAsync(root, ct).ConfigureAwait(false);

        return new LocalFsAdapter(root, localFsConfig.CapacityBytes, caseSensitive);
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
