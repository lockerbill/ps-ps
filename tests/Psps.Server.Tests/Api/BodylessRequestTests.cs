using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Psps.Core.Jobs;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary>A POST or PATCH under <c>/v1</c> whose body is entirely optional, sent the way <c>curl -X
/// POST</c> and most HTTP clients send it: no body and no <c>Content-Type</c> (FS §13).
///
/// <para>Binding a JSON body parameter makes the route require <c>application/json</c>, so a request with no
/// content type never matched it and fell through to the S3 catch-all — which answers XML about signature
/// algorithms, and is unusable to a REST caller. The fix is central rather than per endpoint: a bodyless
/// <c>/v1</c> request is read as an empty JSON body, and every optional-body route answers its own JSON
/// again.</para></summary>
public sealed class BodylessRequestTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_rescan_with_no_body_and_no_content_type_starts_the_job()
    {
        using var client = _factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/partitions/local-1/rescan");
        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(
            HttpStatusCode.Accepted, "the body was: {0}", await response.Content.ReadAsStringAsync(Ct));
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");

        var json = await response.JsonAsync(Ct);
        json.GetProperty("kind").GetString().Should().Be(JobKinds.Rescan);
        json.GetProperty("id").GetString().Should().NotBeNullOrEmpty();
    }

    /// <summary><c>POST /v1/trash/purge</c> needs an <c>olderThan</c>, so a bodyless one is a 400 — but it is
    /// the ENDPOINT's 400, in the REST error envelope, naming the field that is missing. Before the fix it was
    /// an S3 XML document, which tells the caller nothing about the request they actually made.</summary>
    [Fact]
    public async Task A_trash_purge_with_no_body_and_no_content_type_answers_the_rest_envelope()
    {
        using var client = _factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/trash/purge");
        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");

        var error = (await response.JsonAsync(Ct)).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("Validation");
        error.GetProperty("message").GetString().Should().Contain("olderThan");
    }

    /// <summary>The empty-body rule is about requests that SENT nothing. One that declares a length and
    /// forgot the header still belongs to the REST endpoint, which reads it and refuses the JSON it is not —
    /// never to the S3 router, whose XML is about some bucket the caller never named.</summary>
    [Fact]
    public async Task A_v1_request_with_a_body_but_no_content_type_is_answered_by_the_endpoint()
    {
        using var client = _factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/partitions/local-1/rescan")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("this is not json")),
        };
        request.Content.Headers.ContentType = null;
        request.Content.Headers.ContentLength = "this is not json".Length;

        using var response = await client.SendAsync(request, Ct);

        var body = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().BeOneOf(
            [HttpStatusCode.BadRequest, HttpStatusCode.UnsupportedMediaType], "the body was: {0}", body);
        body.Should().NotContain("<Error>", "an S3 XML document is not an answer to a REST request");
        response.Content.Headers.ContentType?.MediaType.Should().NotBe("application/xml");
    }

    /// <summary>A body that IS sent still means what it says.</summary>
    [Fact]
    public async Task A_rescan_that_names_its_option_still_honours_it()
    {
        using var client = _factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/partitions/local-1/rescan")
        {
            Content = new StringContent("{\"adoptMissingAsDeleted\":true}", Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
        };
        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await response.JsonAsync(Ct)).GetProperty("kind").GetString().Should().Be(JobKinds.Rescan);
    }
}
