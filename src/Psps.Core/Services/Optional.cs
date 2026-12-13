namespace Psps.Core.Services;

/// <summary>"Field absent" versus "field set to null", which a plain <c>T?</c> cannot express when
/// <c>T</c> is itself nullable. <c>PATCH /v1/partitions/{id}</c> needs exactly that for
/// <c>capacityOverrideBytes</c>: omitting it must leave the stored override alone, while sending
/// <c>null</c> must clear it (FS §4.1, contracts.md "Partition lifecycle").
///
/// <para><see cref="None"/> is <c>default</c>, so a patch record's unset fields need no ceremony.</para></summary>
public readonly record struct Optional<T>(bool HasValue, T Value)
{
    public static Optional<T> None => default;

    public static Optional<T> Some(T value) => new(true, value);

    /// <summary>The value when present, otherwise <paramref name="fallback"/>.</summary>
    public T OrElse(T fallback) => HasValue ? Value : fallback;
}
