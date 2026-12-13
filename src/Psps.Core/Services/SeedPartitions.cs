using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Core.Errors;

namespace Psps.Core.Services;

/// <summary>One entry of <c>PSPS_SEED_PARTITIONS</c> (FS §18): the same fields <c>POST /v1/partitions</c>
/// takes, so a seed is created by exactly the path an operator's own add takes
/// (<see cref="PartitionService.AddAsync"/> — schema validation, secret encryption, pre-flight).</summary>
public sealed record SeedPartition(string Name, string Provider, string? Root, JsonObject Config, IReadOnlyList<string>? Tags, int? Priority)
{
    public PartitionCreate ToCreate() => new(Name, Provider, Root, Config, Tags, Priority);
}

/// <summary>Parses <c>PSPS_SEED_PARTITIONS</c>: a JSON array of objects with exactly the camelCase properties
/// of <see cref="SeedPartition"/> — <c>name</c>, <c>provider</c> and <c>config</c> required; <c>root</c>,
/// <c>tags</c> and <c>priority</c> optional.
///
/// <para>Strict, because a typo in a variable that is read once at start must not turn into a partition
/// quietly created without the tag the operator meant to give it. Every refusal is a
/// <see cref="ValidationException"/> naming the entry's index and the property — never a value, because a
/// seed's <c>config</c> routinely carries a provider secret and the exception fails startup, which the host
/// logs. That includes JSON syntax errors: the parser's own message quotes the character it stopped at, so
/// only its position is reported, and its exception is not attached.</para></summary>
public static class SeedPartitions
{
    public const string EnvironmentVariable = "PSPS_SEED_PARTITIONS";

    private static readonly HashSet<string> KnownProperties =
        new(["name", "provider", "root", "config", "tags", "priority"], StringComparer.Ordinal);

    public static IReadOnlyList<SeedPartition> Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException ex)
        {
            // Position only: ex.Message quotes the offending token, which may be the start of a secret.
            throw new ValidationException(
                $"{EnvironmentVariable} is not valid JSON (line {(ex.LineNumber ?? 0) + 1}, byte {(ex.BytePositionInLine ?? 0) + 1}).");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ValidationException($"{EnvironmentVariable} must be a JSON array of partition objects.");
            }

            var seeds = new List<SeedPartition>();
            var firstIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
            var index = 0;

            foreach (var element in document.RootElement.EnumerateArray())
            {
                var seed = ParseOne(element, index);

                if (firstIndexByName.TryGetValue(seed.Name, out var first))
                {
                    throw new ValidationException($"{Where(index, "name")} duplicates {EnvironmentVariable}[{first}].name ('{seed.Name}').");
                }

                firstIndexByName[seed.Name] = index;
                seeds.Add(seed);
                index++;
            }

            return seeds;
        }
    }

    private static SeedPartition ParseOne(JsonElement element, int index)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ValidationException($"{EnvironmentVariable}[{index}] must be a JSON object.");
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!KnownProperties.Contains(property.Name))
            {
                throw new ValidationException($"{Where(index, property.Name)} is not a known property (expected name, provider, root, config, tags, priority).");
            }
        }

        var name = RequiredString(element, index, "name");
        var provider = RequiredString(element, index, "provider");
        var root = OptionalString(element, index, "root");

        if (!element.TryGetProperty("config", out var configElement) || configElement.ValueKind == JsonValueKind.Null)
        {
            throw new ValidationException($"{Where(index, "config")} is required.");
        }

        if (configElement.ValueKind != JsonValueKind.Object)
        {
            throw new ValidationException($"{Where(index, "config")} must be a JSON object.");
        }

        // A detached copy: the JsonDocument is disposed when Parse returns.
        var config = JsonNode.Parse(configElement.GetRawText()) as JsonObject ?? [];

        return new SeedPartition(name, provider, root, config, Tags(element, index), Priority(element, index));
    }

    private static string RequiredString(JsonElement element, int index, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            throw new ValidationException($"{Where(index, property)} is required.");
        }

        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new ValidationException($"{Where(index, property)} must be a non-empty string.");
        }

        return value.GetString()!;
    }

    private static string? OptionalString(JsonElement element, int index, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new ValidationException($"{Where(index, property)} must be a string.");
    }

    private static List<string>? Tags(JsonElement element, int index)
    {
        if (!element.TryGetProperty("tags", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new ValidationException($"{Where(index, "tags")} must be an array of strings.");
        }

        var tags = new List<string>();
        var position = 0;
        foreach (var tag in value.EnumerateArray())
        {
            if (tag.ValueKind != JsonValueKind.String)
            {
                throw new ValidationException($"{Where(index, "tags")}[{position}] must be a string.");
            }

            tags.Add(tag.GetString()!);
            position++;
        }

        return tags;
    }

    private static int? Priority(JsonElement element, int index)
    {
        if (!element.TryGetProperty("priority", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var priority)
            ? priority
            : throw new ValidationException($"{Where(index, "priority")} must be an integer.");
    }

    private static string Where(int index, string property) => $"{EnvironmentVariable}[{index}].{property}";
}
