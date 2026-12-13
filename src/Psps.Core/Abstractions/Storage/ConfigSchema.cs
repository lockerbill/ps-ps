using System.Text.Json;
using System.Text.Json.Nodes;

namespace Psps.Core.Abstractions.Storage;

/// <summary>Describes one field of a provider's partition config. Type is "string"|"integer"|"boolean".</summary>
public sealed record ConfigField(string Name, string Type, bool Required, bool Secret, string? Description = null);

/// <summary>Validates and describes a provider's <c>config_json</c> shape (DS §5, §9.1).</summary>
public sealed record ConfigSchema(IReadOnlyList<ConfigField> Fields)
{
    public IEnumerable<string> SecretFieldNames => Fields.Where(f => f.Secret).Select(f => f.Name);

    /// <summary>Returns a list of problems; empty means the config is valid. Checks unknown fields, wrong
    /// types and missing required fields.</summary>
    public IReadOnlyList<string> Validate(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var problems = new List<string>();
        var known = new HashSet<string>(Fields.Select(f => f.Name), StringComparer.Ordinal);

        foreach (var field in Fields)
        {
            if (!config.TryGetPropertyValue(field.Name, out var node) || node is null)
            {
                if (field.Required)
                {
                    problems.Add($"'{field.Name}' is required.");
                }

                continue;
            }

            if (!MatchesType(node, field.Type))
            {
                problems.Add($"'{field.Name}' must be of type {field.Type}.");
            }
        }

        foreach (var (key, _) in config)
        {
            if (!known.Contains(key))
            {
                problems.Add($"'{key}' is not a recognised field.");
            }
        }

        return problems;
    }

    /// <summary>{"type":"object","properties":{...,"x-secret":true},"required":[...],"additionalProperties":false}</summary>
    public JsonObject ToJsonSchema()
    {
        var properties = new JsonObject();
        var required = new JsonArray();

        foreach (var field in Fields)
        {
            var property = new JsonObject { ["type"] = field.Type };
            if (field.Description is not null)
            {
                property["description"] = field.Description;
            }

            if (field.Secret)
            {
                property["x-secret"] = true;
            }

            properties[field.Name] = property;

            if (field.Required)
            {
                required.Add(field.Name);
            }
        }

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
            ["additionalProperties"] = false,
        };
    }

    private static bool MatchesType(JsonNode node, string type) => type switch
    {
        "string" => node.GetValueKind() == JsonValueKind.String,
        "integer" => node.GetValueKind() == JsonValueKind.Number && IsInteger(node),
        "boolean" => node.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        _ => true,
    };

    private static bool IsInteger(JsonNode node)
    {
        if (node is not JsonValue value)
        {
            return false;
        }

        // JsonValue.TryGetValue<T> only succeeds for the exact CLR type the value was created with
        // (unless it is JsonElement-backed), so probe the common numeric types individually.
        if (value.TryGetValue<int>(out _) || value.TryGetValue<long>(out _) ||
            value.TryGetValue<short>(out _) || value.TryGetValue<byte>(out _))
        {
            return true;
        }

        if (value.TryGetValue<double>(out var asDouble))
        {
            return asDouble == Math.Floor(asDouble);
        }

        return value.TryGetValue<decimal>(out var asDecimal) && asDecimal == Math.Floor(asDecimal);
    }
}
