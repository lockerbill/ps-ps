using System.Globalization;
using System.Text.Json;
using Psps.Core.Abstractions.Index;

namespace Psps.Core.Jobs;

/// <summary>Where <see cref="SchedulerService"/> keeps the last tick it claimed for each scheduled ENTRY
/// (DS §8.9). One value per entry, not per kind: two entries can enqueue the same kind on different
/// schedules, and a shared baseline would let the first one evaluated consume the other's occurrence.
///
/// <para>It exists so the baseline outlives the process. With an in-memory baseline alone, a server that was
/// down across its nightly sweep re-establishes the baseline from <c>now</c> on its first tick and simply
/// never runs that sweep; with the stored one, the missed occurrence is due at once — and still only
/// once.</para></summary>
public interface ISchedulerBaselineStore
{
    /// <summary>The stored baseline for <paramref name="entry"/>, or null when there is none (a first start,
    /// or a new entry). A stored value that cannot be read as a timestamp is null too: an unreadable row is
    /// "no baseline", never a reason to fail a tick.</summary>
    Task<DateTimeOffset?> GetAsync(string entry, CancellationToken ct);

    Task SetAsync(string entry, DateTimeOffset lastTick, CancellationToken ct);
}

/// <summary>The baseline store over the index's <c>settings</c> table, under
/// <c>scheduler.lastTick.&lt;entry&gt;</c>. Those keys are deliberately NOT in <c>SettingsCatalog</c>: the
/// configuration provider only maps catalogued keys into the configuration root and <c>GET /v1/config</c>
/// only renders catalogued ones, so the scheduler's bookkeeping stays out of the operator's settings
/// surface while still living in the one table that survives a restart.</summary>
public sealed class SettingsSchedulerBaselineStore(ISettingsRepository settings) : ISchedulerBaselineStore
{
    public const string KeyPrefix = "scheduler.lastTick.";

    public static string KeyFor(string entry) => KeyPrefix + entry;

    public async Task<DateTimeOffset?> GetAsync(string entry, CancellationToken ct)
    {
        var stored = await settings.GetAsync(KeyFor(entry), ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(stored))
        {
            return null;
        }

        try
        {
            var text = JsonSerializer.Deserialize<string>(stored);
            return text is null
                ? null
                : DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            // A hand-edited row. Treated as "no baseline", which re-establishes it from the current tick.
            return null;
        }
    }

    /// <summary>Stored as a JSON string holding a round-trip timestamp, so the row reads the same way as
    /// every other <c>value_json</c> and survives a hand inspection of the table.</summary>
    public Task SetAsync(string entry, DateTimeOffset lastTick, CancellationToken ct) =>
        settings.SetAsync(
            KeyFor(entry),
            JsonSerializer.Serialize(lastTick.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
            ct);
}
