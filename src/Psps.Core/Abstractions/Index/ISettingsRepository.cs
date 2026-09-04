namespace Psps.Core.Abstractions.Index;

public interface ISettingsRepository
{
    Task<string?> GetAsync(string key, CancellationToken ct);

    Task SetAsync(string key, string valueJson, CancellationToken ct);

    /// <summary>Removes an override so the key falls back to the file/environment/default value again
    /// (<c>PATCH /v1/config</c> with a null value, FS §18). Idempotent.</summary>
    Task DeleteAsync(string key, CancellationToken ct);

    Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct);
}
