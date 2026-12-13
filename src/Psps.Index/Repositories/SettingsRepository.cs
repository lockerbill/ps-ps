using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class SettingsRepository(PspsDbContext db) : ISettingsRepository
{
    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        var setting = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct).ConfigureAwait(false);
        return setting?.ValueJson;
    }

    public async Task SetAsync(string key, string valueJson, CancellationToken ct)
    {
        var existing = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;

        if (existing is null)
        {
            db.Settings.Add(new Setting { Key = key, ValueJson = valueJson, UpdatedAt = now });
        }
        else
        {
            existing.ValueJson = valueJson;
            existing.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string key, CancellationToken ct) =>
        await db.Settings.Where(s => s.Key == key).ExecuteDeleteAsync(ct).ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct)
    {
        var settings = await db.Settings.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return settings.ToDictionary(s => s.Key, s => s.ValueJson, StringComparer.Ordinal);
    }
}
