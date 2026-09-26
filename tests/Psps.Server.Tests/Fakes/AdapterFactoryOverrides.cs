using Microsoft.Extensions.DependencyInjection;
using Psps.Adapters.Dropbox;
using Psps.Adapters.GoogleDrive;
using Psps.Adapters.OneDrive;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;

namespace Psps.Server.Tests.Fakes;

/// <summary>Registering a test <see cref="IStorageAdapterFactory"/> for
/// <c>PspsFactoryOptions.ConfigureServices</c>.</summary>
internal static class AdapterFactoryOverrides
{
    /// <summary>Registers <paramref name="replacement"/> as the ONE factory for its provider kind, dropping
    /// the production registration that already claims that kind.
    ///
    /// <para><c>AdapterRegistry</c> builds its kind → factory map with a plain <c>ToDictionary</c>, so two
    /// registrations of one kind are not "last one wins": they are an <see cref="ArgumentException"/> the
    /// first time anything resolves the registry, which reaches the test as a 500 on the very first partition
    /// create. A test standing in for a real provider must therefore REPLACE it, not shadow it.</para>
    ///
    /// <para>What kind a descriptor would produce cannot be read off the descriptor —
    /// <see cref="IStorageAdapterFactory.ProviderKind"/> is an instance property and the production factories
    /// take constructor dependencies — so the displaced types are named below, one line per provider a test
    /// can stand in for. A kind with no production factory (the neutral <c>fake</c>) simply adds.</para></summary>
    public static IServiceCollection ReplaceAdapterFactory(this IServiceCollection services, IStorageAdapterFactory replacement)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(replacement);

        var displaced = ProductionFactories(replacement.ProviderKind);
        foreach (var descriptor in services
            .Where(d => d.ServiceType == typeof(IStorageAdapterFactory) && displaced.Contains(d.ImplementationType))
            .ToList())
        {
            services.Remove(descriptor);
        }

        services.AddSingleton(replacement);
        return services;
    }

    private static IReadOnlyCollection<Type> ProductionFactories(string providerKind) => providerKind switch
    {
        "gdrive" => [typeof(GoogleDriveAdapterFactory)],
        "onedrive" => [typeof(OneDriveAdapterFactory)],
        "dropbox" => [typeof(DropboxAdapterFactory)],
        "s3" => [typeof(S3AdapterFactory)],
        _ => [],
    };
}
