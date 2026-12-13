using FluentAssertions;
using Psps.Server.Hosting;
using Serilog.Events;
using Serilog.Parsing;

namespace Psps.Server.Tests.Logging;

/// <summary>Unit-level coverage of <see cref="RequestPathRedactionEnricher"/> itself (task-1-brief.md step 1):
/// constructing the <see cref="LogEvent"/> directly, rather than driving it through a real request, is what
/// lets this pin the enricher's contract — "redact these query values wherever they appear, whatever property
/// they ride in on" — independently of whether today's pipeline configuration (with
/// <c>IncludeQueryInRequestPath</c> at its default) currently produces a <c>RequestPath</c> carrying a query
/// string for any given route.</summary>
public sealed class RequestPathRedactionEnricherTests
{
    private const string Property = "RequestPath";
    private static readonly MessageTemplateParser Parser = new();

    [Fact]
    public void A_presigned_signature_and_credential_are_redacted_by_name_wherever_they_appear()
    {
        const string Canary = "CANARY-SIGNATURE-VALUE";
        const string KeyId = "AKIDEXAMPLE";
        var path =
            $"/mybucket/mykey?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential={KeyId}%2F20260921%2Fus-east-1%2Fs3%2Faws4_request" +
            $"&X-Amz-Date=20260921T000000Z&X-Amz-Expires=60&X-Amz-SignedHeaders=host&X-Amz-Signature={Canary}";

        var result = Redact(path);

        result.Should().NotContain(Canary, "the signature is a bearer credential and must never reach a log");
        result.Should().NotContain(KeyId, "the credential's key id must never reach a log");
        result.Should().Contain("/mybucket/mykey", "the path itself is not a secret");
        result.Should().Contain("X-Amz-Algorithm=AWS4-HMAC-SHA256", "a non-secret query parameter stays legible");
        result.Should().Contain("X-Amz-Signature=***");
        result.Should().Contain($"X-Amz-Credential=***");
    }

    [Fact]
    public void A_security_token_is_redacted_case_insensitively()
    {
        var result = Redact("/bucket/key?x-amz-security-token=SESSION-TOKEN-VALUE");

        result.Should().NotContain("SESSION-TOKEN-VALUE");
        result.Should().Contain("x-amz-security-token=***");
    }

    [Fact]
    public void A_path_with_no_secret_query_parameter_is_left_untouched()
    {
        const string Path = "/v1/files/content?path=%2Fvol%2Fa.txt";

        var result = Redact(Path);

        result.Should().Be(Path);
    }

    [Fact]
    public void A_bare_share_token_is_replaced_with_the_route()
    {
        var result = Redact("/s/" + new string('a', 43));

        result.Should().Be("/s/{token}");
    }

    [Fact]
    public void An_uppercase_share_prefix_is_redacted_the_same_way()
    {
        var result = Redact("/S/" + new string('a', 43));

        result.Should().Be("/s/{token}");
    }

    /// <summary>The fix for the brief's <c>/s/a/b</c> over-redaction: only the first segment after
    /// <c>/s/</c> is the token, so a second segment is not swallowed with it.</summary>
    [Fact]
    public void A_share_path_with_a_second_segment_keeps_that_segment()
    {
        var result = Redact("/s/atoken/b");

        result.Should().Be("/s/{token}/b");
    }

    /// <summary>A share URL's query string may carry the password as <c>?p=</c>, which is a wholly different
    /// class of secret from the three named S3 keys — so unlike the parameter-by-name redaction every other
    /// path gets, a share request's entire query string is dropped, not selectively kept.</summary>
    [Fact]
    public void A_share_path_s_query_string_is_dropped_entirely_not_selectively_redacted()
    {
        var result = Redact("/s/atoken?p=hunter2");

        result.Should().Be("/s/{token}");
        result.Should().NotContain("hunter2");
        result.Should().NotContain("p=");
    }

    [Fact]
    public void A_share_path_with_a_second_segment_and_a_query_string_drops_only_the_query()
    {
        var result = Redact("/s/atoken/b?p=hunter2");

        result.Should().Be("/s/{token}/b");
    }

    [Fact]
    public void A_non_request_path_property_is_left_alone()
    {
        var template = Parser.Parse("{OtherProperty}");
        var properties = new[] { new LogEventProperty("OtherProperty", new ScalarValue("/mybucket/mykey?X-Amz-Signature=leak")) };
        var logEvent = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null, template, properties);

        new RequestPathRedactionEnricher().Enrich(logEvent, null!);

        logEvent.Properties["OtherProperty"].Should().BeOfType<ScalarValue>()
            .Which.Value.Should().Be("/mybucket/mykey?X-Amz-Signature=leak");
    }

    private static string Redact(string requestPath)
    {
        var template = Parser.Parse($"{{{Property}}}");
        var properties = new[] { new LogEventProperty(Property, new ScalarValue(requestPath)) };
        var logEvent = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null, template, properties);

        new RequestPathRedactionEnricher().Enrich(logEvent, null!);

        return ((ScalarValue)logEvent.Properties[Property]).Value as string
            ?? throw new InvalidOperationException($"'{Property}' was not a string after enrichment.");
    }
}
