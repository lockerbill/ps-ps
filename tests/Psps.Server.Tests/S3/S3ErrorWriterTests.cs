using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Psps.Server.Api.S3;

namespace Psps.Server.Tests.S3;

/// <summary>The S3 XML error body itself (FS §14.3): its shape, the headers that go with a given status,
/// and the two cases where there is no body to write.</summary>
public sealed class S3ErrorWriterTests
{
    [Fact]
    public async Task An_error_is_xml_with_the_code_message_resource_and_request_id()
    {
        var http = Context("GET");

        await S3ErrorWriter.WriteAsync(
            http, new S3Exception(404, "NoSuchBucket", "The specified bucket does not exist.", "/photos"), TestContext.Current.CancellationToken);

        http.Response.StatusCode.Should().Be(404);
        http.Response.ContentType.Should().Be("application/xml");

        var error = XDocument.Parse(BodyOf(http)).Root!;
        error.Name.LocalName.Should().Be("Error");
        error.Name.NamespaceName.Should().BeEmpty("S3 error bodies carry no namespace");
        error.Element("Code")!.Value.Should().Be("NoSuchBucket");
        error.Element("Message")!.Value.Should().Be("The specified bucket does not exist.");
        error.Element("Resource")!.Value.Should().Be("/photos");
        error.Element("RequestId")!.Value.Should().Be(http.TraceIdentifier);
    }

    /// <summary>Every 503 in the mapping table — <c>ServiceUnavailable</c> and <c>SlowDown</c> alike — tells
    /// the client when to come back, because an S3 SDK's retry loop reads that header.</summary>
    [Theory]
    [InlineData(503, "ServiceUnavailable", "1")]
    [InlineData(503, "SlowDown", "1")]
    [InlineData(500, "InternalError", null)]
    [InlineData(404, "NoSuchKey", null)]
    public async Task Retry_after_is_set_for_503_and_for_nothing_else(int status, string code, string? retryAfter)
    {
        var http = Context("GET");

        await S3ErrorWriter.WriteAsync(http, new S3Exception(status, code, "no"), TestContext.Current.CancellationToken);

        http.Response.Headers.RetryAfter.ToString().Should().Be(retryAfter ?? "");
    }

    [Fact]
    public async Task Extra_elements_are_appended_inside_the_error()
    {
        var http = Context("GET");
        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["StringToSign"] = "AWS4-HMAC-SHA256\n20260908T000000Z",
        };

        await S3ErrorWriter.WriteAsync(
            http, new S3Exception(403, "SignatureDoesNotMatch", "no", "/", extra), TestContext.Current.CancellationToken);

        XDocument.Parse(BodyOf(http)).Root!.Element("StringToSign")!.Value.Should().StartWith("AWS4-HMAC-SHA256");
    }

    /// <summary>A HEAD response carries the headers a GET would, Content-Length included, and no body — so
    /// the status is the whole answer.</summary>
    [Fact]
    public async Task A_head_response_carries_the_headers_but_no_body()
    {
        var http = Context("HEAD");

        await S3ErrorWriter.WriteAsync(
            http, new S3Exception(404, "NoSuchBucket", "gone", "/photos"), TestContext.Current.CancellationToken);

        http.Response.StatusCode.Should().Be(404);
        http.Response.ContentLength.Should().BeGreaterThan(0);
        BodyOf(http).Should().BeEmpty();
    }

    /// <summary>Once bytes are on the wire the status line is spent, so the only honest answer left is to
    /// reset the connection. Nothing is written — a truncated response is what tells the client something
    /// went wrong. <c>S3Router</c> logs the reason first; see <c>S3RouterLoggingTests</c>.</summary>
    [Fact]
    public async Task A_started_response_is_aborted_rather_than_written_over()
    {
        var http = Context("GET");
        var response = new StartedResponseFeature();
        var lifetime = new RecordingLifetimeFeature();
        http.Features.Set<IHttpResponseFeature>(response);
        http.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(response.Written));
        http.Features.Set<IHttpRequestLifetimeFeature>(lifetime);

        await S3ErrorWriter.WriteAsync(
            http, new S3Exception(403, "SignatureDoesNotMatch", "no", "/"), TestContext.Current.CancellationToken);

        lifetime.Aborted.Should().BeTrue();
        response.Written.Length.Should().Be(0);
    }

    [Fact]
    public void HexBytes_renders_every_byte_of_the_string_to_sign_space_separated()
    {
        S3ErrorWriter.HexBytes("AB\n").Should().Be("41 42 0a");
    }

    private static DefaultHttpContext Context(string method)
    {
        var http = new DefaultHttpContext { TraceIdentifier = "01TESTREQUESTID" };
        http.Request.Method = method;
        http.Request.Path = "/photos";
        http.Response.Body = new MemoryStream();
        return http;
    }

    private static string BodyOf(HttpContext http)
    {
        var body = (MemoryStream)http.Response.Body;
        return Encoding.UTF8.GetString(body.ToArray());
    }

}
