namespace Psps.Core.Abstractions.Index;

public interface ISettingsRepository
{
    Task<string?> GetAsync(string key, CancellationToken ct);

    Task SetAsync(string key, string valueJson, CancellationToken ct);

    Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct);
}
