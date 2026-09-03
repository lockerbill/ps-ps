namespace Psps.Core.Domain;

/// <summary>DS §3.2 "settings" entity: runtime-tunable settings (FS §18) that override file/env config when present.</summary>
public sealed class Setting
{
    public required string Key { get; set; }

    public required string ValueJson { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
