using System.Collections.Concurrent;
using Psps.Adapters.LocalFs;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.Contract.Fakes;

/// <summary>Where an out-of-process test reaches a <see cref="FaultyAdapter"/> it never constructed. The
/// server builds its adapters itself, lazily, from the partition row — so the only handle a test can hold in
/// advance is the partition NAME. Settings are per name and persist for the whole test process; each test
/// class uses partition names of its own (as <c>PspsFactory</c> already requires) so they never collide.</summary>
public static class FaultyAdapterControl
{
    private static readonly ConcurrentDictionary<string, FaultyAdapterSettings> Settings = new(StringComparer.Ordinal);

    /// <summary>The settings for the partition of this name, created on first use. Safe to call before the
    /// partition exists — that is the point.</summary>
    public static FaultyAdapterSettings For(string partitionName) =>
        Settings.GetOrAdd(partitionName, _ => new FaultyAdapterSettings());

    /// <summary>Clears one partition's settings (so a later test with the same name starts clean).
    ///
    /// <para>Cleared IN PLACE, keeping the dictionary entry: a <see cref="FaultyAdapter"/> captures its
    /// <see cref="FaultyAdapterSettings"/> when it is built, and the server caches adapters
    /// (<c>AdapterRegistry</c>) until a config edit re-keys them. Removing the entry would leave an
    /// already-cached adapter holding — and still obeying — the settings this call is supposed to have
    /// cleared, so the reset would only take effect for an adapter built afterwards.</para></summary>
    public static void Reset(string partitionName)
    {
        var settings = For(partitionName);
        settings.FaultInjector = null;
        settings.Latency = TimeSpan.Zero;
        settings.TruncateReadsAt = null;
        settings.FailReadsAt = null;
        settings.AdditionalCapabilities = AdapterCapabilities.None;
        settings.SuppressedCapabilities = AdapterCapabilities.None;
    }
}

/// <summary>A LocalFs partition that can be made to fail on demand: provider kind <c>localfs-faulty</c>,
/// LocalFs's own config schema, and a <see cref="FaultyAdapter"/> wrapped around the real adapter, wired to
/// <see cref="FaultyAdapterControl.For"/> the partition's name. Registered by <c>Psps.Server.Tests</c> via
/// <c>PspsFactoryOptions.RegisterFaultyLocalFs</c>.</summary>
public sealed class FaultyLocalFsAdapterFactory : IStorageAdapterFactory
{
    private readonly LocalFsAdapterFactory _inner = new();

    public string ProviderKind => "localfs-faulty";

    public ConfigSchema ConfigSchema => _inner.ConfigSchema;

    public IOAuthFlow? OAuth => null;

    public async Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);

        var adapter = await _inner.CreateAsync(config, ct).ConfigureAwait(false);
        return new FaultyAdapter(adapter, FaultyAdapterControl.For(config.Name));
    }
}
