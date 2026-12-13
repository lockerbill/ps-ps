using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Psps.Server.Api.S3;

namespace Psps.Server.Tests.S3;

/// <summary>The conditional headers on <c>GET</c>/<c>HEAD</c> and their <c>x-amz-copy-source-if-*</c>
/// counterparts (FS §14.2). Pure, because the interesting part is the precedence between the four — RFC 7232
/// says an entity-tag condition wins over the date one beside it — and because a copy never answers 304: a
/// condition that would have made a read a 304 makes a copy a 412.</summary>
public sealed class S3ConditionalTests
{
    private const string ETag = "\"d41d8cd98f00b204e9800998ecf8427e\"";

    private static readonly DateTimeOffset Modified = new(2023, 11, 14, 22, 13, 20, TimeSpan.Zero);

    [Fact]
    public void With_no_conditional_headers_the_read_goes_ahead()
    {
        S3Conditional.NotModified(Request(), ETag, Modified, "/b/k").Should().BeFalse();
    }

    [Fact]
    public void If_none_match_on_the_current_etag_is_not_modified()
    {
        S3Conditional.NotModified(Request(("If-None-Match", ETag)), ETag, Modified, "/b/k").Should().BeTrue();
        S3Conditional.NotModified(Request(("If-None-Match", "*")), ETag, Modified, "/b/k").Should().BeTrue();
        S3Conditional.NotModified(Request(("If-None-Match", "W/" + ETag)), ETag, Modified, "/b/k").Should().BeTrue();
    }

    [Fact]
    public void If_none_match_on_a_different_etag_reads_the_object()
    {
        S3Conditional.NotModified(Request(("If-None-Match", "\"other\"")), ETag, Modified, "/b/k").Should().BeFalse();
    }

    [Fact]
    public void If_match_on_a_different_etag_is_PreconditionFailed()
    {
        var error = Assert.Throws<S3Exception>(
            () => S3Conditional.NotModified(Request(("If-Match", "\"nope\"")), ETag, Modified, "/b/k"));

        error.Status.Should().Be(412);
        error.Code.Should().Be("PreconditionFailed");
        error.Resource.Should().Be("/b/k");
    }

    [Fact]
    public void If_match_on_the_current_etag_reads_the_object()
    {
        S3Conditional.NotModified(Request(("If-Match", $"\"other\", {ETag}")), ETag, Modified, "/b/k").Should().BeFalse();
    }

    [Fact]
    public void If_modified_since_after_the_mtime_is_not_modified()
    {
        var after = Modified.AddMinutes(1).ToString("R");

        S3Conditional.NotModified(Request(("If-Modified-Since", after)), ETag, Modified, "/b/k").Should().BeTrue();
    }

    [Fact]
    public void If_modified_since_before_the_mtime_reads_the_object()
    {
        var before = Modified.AddMinutes(-1).ToString("R");

        S3Conditional.NotModified(Request(("If-Modified-Since", before)), ETag, Modified, "/b/k").Should().BeFalse();
    }

    [Fact]
    public void If_unmodified_since_before_the_mtime_is_PreconditionFailed()
    {
        var before = Modified.AddMinutes(-1).ToString("R");

        Assert.Throws<S3Exception>(
            () => S3Conditional.NotModified(Request(("If-Unmodified-Since", before)), ETag, Modified, "/b/k"))
            .Code.Should().Be("PreconditionFailed");
    }

    /// <summary>RFC 7232 §6: an entity-tag condition is evaluated and the date condition beside it ignored,
    /// so an <c>If-Match</c> that holds beats an <c>If-Unmodified-Since</c> that does not.</summary>
    [Fact]
    public void An_entity_tag_condition_wins_over_the_date_beside_it()
    {
        var before = Modified.AddMinutes(-1).ToString("R");
        var after = Modified.AddMinutes(1).ToString("R");

        S3Conditional.NotModified(Request(("If-Match", ETag), ("If-Unmodified-Since", before)), ETag, Modified, "/b/k")
            .Should().BeFalse();

        S3Conditional.NotModified(Request(("If-None-Match", "\"other\""), ("If-Modified-Since", after)), ETag, Modified, "/b/k")
            .Should().BeFalse();
    }

    /// <summary>An unreadable date is ignored rather than refused (RFC 7232 §3.3), so a client with a broken
    /// clock format still gets its object.</summary>
    [Fact]
    public void An_unparseable_date_is_ignored()
    {
        S3Conditional.NotModified(Request(("If-Modified-Since", "yesterday")), ETag, Modified, "/b/k").Should().BeFalse();
    }

    [Fact]
    public void The_copy_source_conditions_never_answer_304()
    {
        var after = Modified.AddMinutes(1).ToString("R");

        Assert.Throws<S3Exception>(() => S3Conditional.CheckCopySource(
            Request(("x-amz-copy-source-if-none-match", ETag)), ETag, Modified, "/b/k")).Code
            .Should().Be("PreconditionFailed");

        Assert.Throws<S3Exception>(() => S3Conditional.CheckCopySource(
            Request(("x-amz-copy-source-if-modified-since", after)), ETag, Modified, "/b/k")).Code
            .Should().Be("PreconditionFailed");
    }

    [Fact]
    public void The_copy_source_conditions_that_hold_let_the_copy_through()
    {
        var before = Modified.AddMinutes(-1).ToString("R");
        var after = Modified.AddMinutes(1).ToString("R");

        S3Conditional.CheckCopySource(
            Request(
                ("x-amz-copy-source-if-match", ETag),
                ("x-amz-copy-source-if-none-match", "\"other\""),
                ("x-amz-copy-source-if-modified-since", before),
                ("x-amz-copy-source-if-unmodified-since", after)),
            ETag,
            Modified,
            "/b/k");
    }

    [Fact]
    public void A_copy_source_if_match_that_misses_is_PreconditionFailed()
    {
        Assert.Throws<S3Exception>(() => S3Conditional.CheckCopySource(
            Request(("x-amz-copy-source-if-match", "\"nope\"")), ETag, Modified, "/b/k")).Status
            .Should().Be(412);
    }

    private static HttpRequest Request(params (string Name, string Value)[] headers)
    {
        var request = new DefaultHttpContext().Request;
        foreach (var (name, value) in headers)
        {
            request.Headers[name] = value;
        }

        return request;
    }
}
