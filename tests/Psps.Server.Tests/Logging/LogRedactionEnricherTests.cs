using System.Globalization;
using FluentAssertions;
using Psps.Server.Hosting;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace Psps.Server.Tests.Logging;

/// <summary>Unit-level coverage of <see cref="LogRedactionEnricher"/> (DS §9.4, M11.7): a property whose NAME
/// looks like a credential has its value masked — at the top level of an event and at every depth inside a
/// destructured object, a dictionary or a sequence — while everything else stays legible. Events are built
/// by hand so each shape can be pinned whether or not any call site logs it today.</summary>
public sealed class LogRedactionEnricherTests
{
    private const string Canary = "CANARY-redaction-6f1e";
    private static readonly MessageTemplateParser Parser = new();

    [Theory]
    [InlineData("ClientSecret")]
    [InlineData("refresh_token")]
    [InlineData("Authorization")]
    [InlineData("apiKey")]
    [InlineData("Password")]
    [InlineData("passphrase")]
    [InlineData("S3Credential")]
    public void A_top_level_property_named_like_a_secret_is_masked(string name)
    {
        var logEvent = Event(new LogEventProperty(name, new ScalarValue(Canary)));

        Enrich(logEvent);

        Render(logEvent).Should().NotContain(Canary);
        logEvent.Properties[name].Should().BeOfType<ScalarValue>().Which.Value.Should().Be("***");
    }

    [Fact]
    public void A_non_matching_property_is_left_untouched()
    {
        var logEvent = Event(new LogEventProperty("Partition", new ScalarValue("minio-1")));

        Enrich(logEvent);

        logEvent.Properties["Partition"].Should().BeOfType<ScalarValue>().Which.Value.Should().Be("minio-1");
    }

    [Fact]
    public void A_destructured_object_has_its_nested_secret_masked_and_the_rest_kept()
    {
        var config = new StructureValue(
            [
                new LogEventProperty("Name", new ScalarValue("minio-1")),
                new LogEventProperty("SecretAccessKey", new ScalarValue(Canary)),
            ],
            "S3Config");
        var logEvent = Event(new LogEventProperty("Config", config));

        Enrich(logEvent);

        var rendered = Render(logEvent);
        rendered.Should().NotContain(Canary);
        rendered.Should().Contain("minio-1", "a non-secret field of the object is still worth logging");

        var structure = logEvent.Properties["Config"].Should().BeOfType<StructureValue>().Subject;
        structure.TypeTag.Should().Be("S3Config");
        structure.Properties.Single(p => p.Name == "Name").Value.Should().BeOfType<ScalarValue>().Which.Value.Should().Be("minio-1");
        structure.Properties.Single(p => p.Name == "SecretAccessKey").Value.Should().BeOfType<ScalarValue>().Which.Value.Should().Be("***");
    }

    [Fact]
    public void A_dictionary_entry_keyed_like_a_secret_is_masked()
    {
        var headers = new DictionaryValue(
        [
            new KeyValuePair<ScalarValue, LogEventPropertyValue>(new ScalarValue("token"), new ScalarValue(Canary)),
            new KeyValuePair<ScalarValue, LogEventPropertyValue>(new ScalarValue("region"), new ScalarValue("us-east-1")),
        ]);
        var logEvent = Event(new LogEventProperty("Values", headers));

        Enrich(logEvent);

        var rendered = Render(logEvent);
        rendered.Should().NotContain(Canary);
        rendered.Should().Contain("us-east-1");
    }

    [Fact]
    public void A_sequence_of_structures_is_walked()
    {
        var items = new SequenceValue(
        [
            new StructureValue([new LogEventProperty("Name", new ScalarValue("first")), new LogEventProperty("Token", new ScalarValue(Canary))]),
            new StructureValue([new LogEventProperty("Name", new ScalarValue("second")), new LogEventProperty("Password", new ScalarValue(Canary + "-2"))]),
        ]);
        var logEvent = Event(new LogEventProperty("Items", items));

        Enrich(logEvent);

        var rendered = Render(logEvent);
        rendered.Should().NotContain(Canary);
        rendered.Should().Contain("first").And.Contain("second");
    }

    /// <summary>Several levels down — a structure inside a sequence inside a dictionary inside a structure —
    /// is still "every depth".</summary>
    [Fact]
    public void A_secret_deep_inside_mixed_nesting_is_masked()
    {
        var deep = new StructureValue(
        [
            new LogEventProperty("Outer", new DictionaryValue(
            [
                new KeyValuePair<ScalarValue, LogEventPropertyValue>(
                    new ScalarValue("list"),
                    new SequenceValue([new StructureValue([new LogEventProperty("clientSecret", new ScalarValue(Canary))])])),
            ])),
        ]);
        var logEvent = Event(new LogEventProperty("Payload", deep));

        Enrich(logEvent);

        Render(logEvent).Should().NotContain(Canary);
    }

    /// <summary>A secret-named property is masked whole, whatever shape its value has: a destructured
    /// <c>Credentials</c> object loses every field, not just the ones whose own names match.</summary>
    [Fact]
    public void A_secret_named_property_with_a_structured_value_is_masked_whole()
    {
        var credentials = new StructureValue([new LogEventProperty("Value", new ScalarValue(Canary))]);
        var logEvent = Event(new LogEventProperty("Credentials", credentials));

        Enrich(logEvent);

        logEvent.Properties["Credentials"].Should().BeOfType<ScalarValue>().Which.Value.Should().Be("***");
    }

    [Fact]
    public void An_event_with_nothing_to_redact_keeps_the_very_same_property_values()
    {
        var value = new StructureValue([new LogEventProperty("Name", new ScalarValue("x"))]);
        var logEvent = Event(new LogEventProperty("Thing", value));

        Enrich(logEvent);

        logEvent.Properties["Thing"].Should().BeSameAs(value, "nothing to redact means nothing is rebuilt");
    }

    private static LogEvent Event(params LogEventProperty[] properties) =>
        new(DateTimeOffset.UtcNow, LogEventLevel.Information, null, Parser.Parse("test"), properties);

    private static void Enrich(LogEvent logEvent) => new LogRedactionEnricher().Enrich(logEvent, new PropertyFactory());

    private static string Render(LogEvent logEvent)
    {
        var writer = new StringWriter(CultureInfo.InvariantCulture);
        foreach (var (name, value) in logEvent.Properties)
        {
            writer.Write(name);
            writer.Write('=');
            value.Render(writer, formatProvider: CultureInfo.InvariantCulture);
            writer.WriteLine();
        }

        return writer.ToString();
    }

    private sealed class PropertyFactory : ILogEventPropertyFactory
    {
        public LogEventProperty CreateProperty(string name, object? value, bool destructureObjects = false) =>
            new(name, new ScalarValue(value));
    }
}
