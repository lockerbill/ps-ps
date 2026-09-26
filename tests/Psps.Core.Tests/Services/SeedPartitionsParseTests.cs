using FluentAssertions;
using Psps.Core.Errors;
using Psps.Core.Services;

namespace Psps.Core.Tests.Services;

/// <summary><c>PSPS_SEED_PARTITIONS</c> (FS §18, M11.5): a JSON array of partitions the server creates on
/// start. The parse is strict — exactly the camelCase properties of <see cref="SeedPartition"/>, the required
/// ones present, no two seeds with one name — and every refusal names the index and the property, never a
/// value: a seed's <c>config</c> routinely carries a provider secret, and the exception fails startup, which
/// the host logs.</summary>
public sealed class SeedPartitionsParseTests
{
    private const string Canary = "CANARY-seed-secret-7f3a91";

    [Fact]
    public void A_valid_array_parses_every_property()
    {
        var seeds = SeedPartitions.Parse("""
            [
              { "name": "local-a", "provider": "localfs", "config": { "path": "/data/local-a", "capacityBytes": 5368709120 },
                "tags": ["fast", "local"], "priority": 10 },
              { "name": "minio", "provider": "s3", "root": "psps-root",
                "config": { "endpoint": "http://minio:9000", "secretAccessKey": "s" } }
            ]
            """);

        seeds.Should().HaveCount(2);

        seeds[0].Name.Should().Be("local-a");
        seeds[0].Provider.Should().Be("localfs");
        seeds[0].Root.Should().BeNull();
        seeds[0].Config["path"]!.GetValue<string>().Should().Be("/data/local-a");
        seeds[0].Config["capacityBytes"]!.GetValue<long>().Should().Be(5368709120);
        seeds[0].Tags.Should().Equal("fast", "local");
        seeds[0].Priority.Should().Be(10);

        seeds[1].Root.Should().Be("psps-root");
        seeds[1].Tags.Should().BeNull();
        seeds[1].Priority.Should().BeNull();
        seeds[1].Config["endpoint"]!.GetValue<string>().Should().Be("http://minio:9000");
    }

    [Fact]
    public void An_empty_array_is_no_seeds()
    {
        SeedPartitions.Parse("[]").Should().BeEmpty();
    }

    [Fact]
    public void A_seed_maps_onto_the_same_create_the_REST_endpoint_builds()
    {
        var seed = SeedPartitions.Parse("""[{ "name": "a", "provider": "localfs", "config": { "path": "/x" }, "tags": ["t"], "priority": 3 }]""")[0];

        var create = seed.ToCreate();

        create.Name.Should().Be("a");
        create.Provider.Should().Be("localfs");
        create.Root.Should().BeNull();
        create.Config.Should().BeSameAs(seed.Config);
        create.Tags.Should().Equal("t");
        create.Priority.Should().Be(3);
    }

    [Fact]
    public void An_unknown_property_is_refused_by_index_and_name()
    {
        var act = () => SeedPartitions.Parse($$"""
            [
              { "name": "a", "provider": "localfs", "config": { "path": "/a", "secret": "{{Canary}}" } },
              { "name": "b", "provider": "localfs", "config": { "path": "/b" }, "colour": "{{Canary}}" }
            ]
            """);

        var message = act.Should().Throw<ValidationException>().Which.Message;
        message.Should().Contain("[1].colour");
        message.Should().NotContain(Canary);
    }

    [Fact]
    public void A_property_in_the_wrong_case_is_unknown()
    {
        var act = () => SeedPartitions.Parse("""[{ "Name": "a", "provider": "localfs", "config": {} }]""");

        act.Should().Throw<ValidationException>().Which.Message.Should().Contain("[0].Name");
    }

    [Theory]
    [InlineData("name")]
    [InlineData("provider")]
    [InlineData("config")]
    public void A_missing_required_property_is_refused_naming_it(string missing)
    {
        var properties = new Dictionary<string, string>
        {
            ["name"] = "\"b\"",
            ["provider"] = "\"s3\"",
            ["config"] = $$"""{ "secretAccessKey": "{{Canary}}" }""",
        };
        properties.Remove(missing);
        var second = "{ " + string.Join(", ", properties.Select(p => $"\"{p.Key}\": {p.Value}")) + " }";

        var act = () => SeedPartitions.Parse($$"""[{ "name": "a", "provider": "localfs", "config": { "path": "/a" } }, {{second}}]""");

        var message = act.Should().Throw<ValidationException>().Which.Message;
        message.Should().Contain($"[1].{missing}");
        message.Should().NotContain(Canary);
    }

    [Theory]
    [InlineData("\"name\": 7")]
    [InlineData("\"name\": \"\"")]
    [InlineData("\"provider\": null")]
    [InlineData("\"config\": \"CANARY-seed-secret-7f3a91\"")]
    [InlineData("\"config\": [1]")]
    [InlineData("\"root\": 5")]
    [InlineData("\"tags\": \"CANARY-seed-secret-7f3a91\"")]
    [InlineData("\"tags\": [\"ok\", 5]")]
    [InlineData("\"priority\": \"CANARY-seed-secret-7f3a91\"")]
    [InlineData("\"priority\": 1.5")]
    public void A_property_of_the_wrong_type_is_refused_without_echoing_it(string property)
    {
        var name = property.Split(':')[0].Trim('"');
        var baseProps = new Dictionary<string, string>
        {
            ["name"] = "\"a\"",
            ["provider"] = "\"localfs\"",
            ["config"] = $$"""{ "path": "/a", "token": "{{Canary}}" }""",
        };
        baseProps.Remove(name);
        var body = string.Join(", ", baseProps.Select(p => $"\"{p.Key}\": {p.Value}").Append(property));

        var act = () => SeedPartitions.Parse($"[{{ {body} }}]");

        var message = act.Should().Throw<ValidationException>().Which.Message;
        message.Should().Contain($"[0].{name}");
        message.Should().NotContain(Canary);
    }

    [Fact]
    public void Two_seeds_with_one_name_are_refused()
    {
        var act = () => SeedPartitions.Parse("""
            [
              { "name": "dup", "provider": "localfs", "config": { "path": "/a" } },
              { "name": "other", "provider": "localfs", "config": { "path": "/b" } },
              { "name": "dup", "provider": "localfs", "config": { "path": "/c" } }
            ]
            """);

        var message = act.Should().Throw<ValidationException>().Which.Message;
        message.Should().Contain("[2].name");
        message.Should().Contain("[0]");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("\"a string\"")]
    [InlineData("[1]")]
    [InlineData("[null]")]
    public void Anything_but_an_array_of_objects_is_refused(string json)
    {
        var act = () => SeedPartitions.Parse(json);

        act.Should().Throw<ValidationException>().Which.Message.Should().Contain(SeedPartitions.EnvironmentVariable);
    }

    /// <summary>System.Text.Json's own message for a bad token quotes the character it choked on — the first
    /// letter of an unquoted secret, here — so a JSON syntax error is reported by position only.</summary>
    [Fact]
    public void Malformed_JSON_is_refused_by_position_without_the_parser_quoting_it()
    {
        var act = () => SeedPartitions.Parse($$"""[{ "name": "a", "provider": "s3", "config": { "secretAccessKey": {{Canary}} } }]""");

        var ex = act.Should().Throw<ValidationException>().Which;
        ex.Message.Should().Contain(SeedPartitions.EnvironmentVariable);
        ex.Message.Should().NotContain(Canary);
        ex.Message.Should().NotContain("'C'", "the parser's own message quotes the offending character");
        ex.InnerException.Should().BeNull("the parser's exception carries the text the message withholds");
    }

    [Fact]
    public void A_duplicate_property_is_refused_rather_than_last_one_wins()
    {
        var act = () => SeedPartitions.Parse($$"""[{ "name": "a", "provider": "localfs", "config": { "path": "/a" }, "name": "{{Canary}}" }]""");

        act.Should().Throw<ValidationException>().Which.Message.Should().NotContain(Canary);
    }
}
