namespace Psps.Core.Abstractions.Index;

public interface ISchemaMetaRepository
{
    Task<string?> GetAsync(string key, CancellationToken ct);

    Task SetAsync(string key, string value, CancellationToken ct);
}
