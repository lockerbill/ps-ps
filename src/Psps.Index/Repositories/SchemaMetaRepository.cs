using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class SchemaMetaRepository(PspsDbContext db) : ISchemaMetaRepository
{
    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        var meta = await db.SchemaMetas.AsNoTracking().FirstOrDefaultAsync(m => m.Key == key, ct).ConfigureAwait(false);
        return meta?.Value;
    }

    public async Task SetAsync(string key, string value, CancellationToken ct)
    {
        var existing = await db.SchemaMetas.FirstOrDefaultAsync(m => m.Key == key, ct).ConfigureAwait(false);

        if (existing is null)
        {
            db.SchemaMetas.Add(new SchemaMeta { Key = key, Value = value });
        }
        else
        {
            existing.Value = value;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
