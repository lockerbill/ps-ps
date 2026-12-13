using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Core.Abstractions.Storage;

namespace Psps.Core.Tests.Abstractions;

public sealed class ConfigSchemaTests
{
    private static ConfigSchema CreateSchema() => new(
    [
        new ConfigField("root", "string", Required: true, Secret: false),
        new ConfigField("apiKey", "string", Required: true, Secret: true),
        new ConfigField("readOnly", "boolean", Required: false, Secret: false),
        new ConfigField("maxRetries", "integer", Required: false, Secret: false),
    ]);

    [Fact]
    public void Validate_returns_no_problems_for_a_well_formed_config()
    {
        var schema = CreateSchema();
        var config = new JsonObject
        {
            ["root"] = "/data",
            ["apiKey"] = "secret-value",
            ["readOnly"] = false,
            ["maxRetries"] = 3,
        };

        schema.Validate(config).Should().BeEmpty();
    }

    [Fact]
    public void Validate_reports_missing_required_fields()
    {
        var schema = CreateSchema();
        var config = new JsonObject { ["root"] = "/data" };

        schema.Validate(config).Should().Contain(p => p.Contains("apiKey", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_reports_unknown_fields()
    {
        var schema = CreateSchema();
        var config = new JsonObject
        {
            ["root"] = "/data",
            ["apiKey"] = "x",
            ["extra"] = "not allowed",
        };

        schema.Validate(config).Should().Contain(p => p.Contains("extra", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_reports_wrong_types()
    {
        var schema = CreateSchema();
        var config = new JsonObject
        {
            ["root"] = 123,
            ["apiKey"] = "x",
        };

        schema.Validate(config).Should().Contain(p => p.Contains("root", StringComparison.Ordinal));
    }

    [Fact]
    public void SecretFieldNames_lists_only_secret_fields()
    {
        CreateSchema().SecretFieldNames.Should().BeEquivalentTo(["apiKey"]);
    }

    [Fact]
    public void ToJsonSchema_marks_secret_fields_with_x_secret()
    {
        var jsonSchema = CreateSchema().ToJsonSchema();

        jsonSchema["type"]!.GetValue<string>().Should().Be("object");

        var properties = jsonSchema["properties"]!.AsObject();
        properties["apiKey"]!["x-secret"]!.GetValue<bool>().Should().BeTrue();
        properties["root"]!.AsObject().ContainsKey("x-secret").Should().BeFalse();

        var required = jsonSchema["required"]!.AsArray().Select(n => n!.GetValue<string>());
        required.Should().Contain(["root", "apiKey"]);

        jsonSchema["additionalProperties"]!.GetValue<bool>().Should().BeFalse();
    }
}
