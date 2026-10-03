using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Adapters;
using Psps.Core.Paths;

namespace Psps.Server.Hosting;

/// <summary>The host's <see cref="IOpenUploads"/>: the singleton <see cref="AdapterRegistry"/> hands it to every
/// adapter it builds, and it opens a DI scope per call to ask the scoped <see cref="IUploadRepository"/> (same
/// scope-per-call pattern as <see cref="ScopedJobRepository"/>). A failure propagates: the empty-folder delete
/// asking it is best effort at every caller, and a probe that could not answer leaves the folder (ADR-0032).</summary>
internal sealed class ScopedOpenUploads(IServiceScopeFactory scopeFactory) : IOpenUploads
{
    public async Task<bool> AnyUnderAsync(string partitionId, ProviderPath folder, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IUploadRepository>()
            .AnyOpenUnderAsync(partitionId, folder.Value, ct)
            .ConfigureAwait(false);
    }
}
