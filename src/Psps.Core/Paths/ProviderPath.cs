using System.Collections.Immutable;
using System.Text;
using Psps.Core.Errors;

namespace Psps.Core.Paths;

/// <summary>A path relative to a partition's root, '/'-separated, no leading/trailing slash ("" for root).
/// Adapters only ever see this type; they internally prefix their configured root (DS §3.1).</summary>
public readonly record struct ProviderPath(string Value)
{
    public static ProviderPath Root { get; } = new("");

    public bool IsRoot => Value.Length == 0;

    public string Name => IsRoot ? "" : Value[(Value.LastIndexOf('/') + 1)..];

    public ProviderPath Parent
    {
        get
        {
            if (IsRoot)
            {
                return Root;
            }

            var separatorIndex = Value.LastIndexOf('/');
            return separatorIndex < 0 ? Root : new ProviderPath(Value[..separatorIndex]);
        }
    }

    public ImmutableArray<string> Segments =>
        IsRoot ? ImmutableArray<string>.Empty : ImmutableArray.Create(Value.Split('/'));

    /// <summary>Normalises "/a/b/" -&gt; "a/b". Rejects ".." segments, empty segments, and NUL characters.</summary>
    public static ProviderPath Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var trimmed = value.Trim('/');
        if (trimmed.Length == 0)
        {
            return Root;
        }

        var normalized = trimmed.Normalize(NormalizationForm.FormC);
        var segments = normalized.Split('/');

        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                throw new InvalidPathException("Empty", "Provider path contains an empty segment.");
            }

            if (segment == "..")
            {
                throw new InvalidPathException("Dot", "Provider path contains '..'.");
            }

            if (segment.Contains('\0', StringComparison.Ordinal))
            {
                throw new InvalidPathException("Control", "Provider path contains a NUL character.");
            }
        }

        return new ProviderPath(string.Join('/', segments));
    }

    /// <summary>The path made of the first <paramref name="segmentCount"/> segments: 0 is
    /// <see cref="Root"/>, and the segment count is the path itself.</summary>
    public ProviderPath Prefix(int segmentCount)
    {
        var segments = Segments;
        ArgumentOutOfRangeException.ThrowIfNegative(segmentCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(segmentCount, segments.Length);

        return segmentCount == segments.Length ? this : new ProviderPath(string.Join('/', segments.Take(segmentCount)));
    }

    public ProviderPath Combine(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        return IsRoot ? new ProviderPath(name) : new ProviderPath($"{Value}/{name}");
    }

    public ProviderPath Combine(ProviderPath relative)
    {
        if (relative.IsRoot)
        {
            return this;
        }

        return IsRoot ? relative : new ProviderPath($"{Value}/{relative.Value}");
    }

    public override string ToString() => Value;
}
