using System.Globalization;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Psps.Server.Api.S3;

namespace Psps.Server.Tests.S3;

/// <summary><c>x-amz-meta-*</c> both ways (FS §14.3): off the request into the node's metadata, and back out
/// of it onto a <c>GET</c>/<c>HEAD</c> response. Pure — no server, no index — because every rule here (the
/// lower-casing, the 2 KiB cap, rclone's <c>mtime</c> spelling, the <c>psps-</c> system prefix) is a decision
/// about headers and nothing else.</summary>
public sealed class S3MetadataTests
{
    [Fact]
    public void Header_names_are_lower_cased_and_the_prefix_is_stripped()
    {
        var request = Request(("x-amz-meta-Foo", "bar"), ("X-Amz-Meta-mtime", "1700000000.5"));

        var meta = S3Metadata.Read(request, "/b/k");

        meta.UserMeta.Should().BeEquivalentTo(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["foo"] = "bar",
            ["mtime"] = "1700000000.5",
        });
    }

    /// <summary>rclone writes the modification time as unix seconds with an optional fraction, and expects
    /// to read back exactly what it wrote — so the value stays in the metadata set as well as becoming the
    /// node's mtime.</summary>
    [Fact]
    public void An_mtime_in_seconds_with_a_fraction_becomes_the_node_mtime()
    {
        var request = Request(("x-amz-meta-mtime", "1700000000.5"));

        var meta = S3Metadata.Read(request, "/b/k");

        meta.Mtime.Should().Be(new DateTimeOffset(2023, 11, 14, 22, 13, 20, 500, TimeSpan.Zero));
        meta.UserMeta!["mtime"].Should().Be("1700000000.5");
    }

    [Theory]
    [InlineData("1700000000")]
    [InlineData("2023-11-14T22:13:20Z")]
    [InlineData("2023-11-14T23:13:20+01:00")]
    public void Whole_seconds_and_rfc_3339_both_parse(string value)
    {
        var meta = S3Metadata.Read(Request(("x-amz-meta-mtime", value)), "/b/k");

        meta.Mtime.Should().Be(new DateTimeOffset(2023, 11, 14, 22, 13, 20, TimeSpan.Zero));
    }

    /// <summary>A bare number too small to be an epoch second is a year, or a mistake, and either way is not
    /// 33 minutes past 1970 — which is what reading it as seconds would silently stamp on the object.</summary>
    [Theory]
    [InlineData("2023")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("20231114")]
    public void A_bare_number_that_cannot_be_an_epoch_second_is_refused(string value)
    {
        var meta = S3Metadata.Read(Request(("x-amz-meta-mtime", value)), "/b/k");

        meta.Mtime.Should().BeNull();
        meta.UserMeta!["mtime"].Should().Be(value);
    }

    /// <summary>The floor itself is 1973-03-03, and one second past it is a timestamp again.</summary>
    [Fact]
    public void The_first_plausible_epoch_second_still_parses()
    {
        S3Metadata.ParseMtime(S3Metadata.MinPlausibleEpochSeconds.ToString(CultureInfo.InvariantCulture))
            .Should().Be(DateTimeOffset.UnixEpoch.AddSeconds(S3Metadata.MinPlausibleEpochSeconds));

        S3Metadata.ParseMtime((S3Metadata.MinPlausibleEpochSeconds - 1).ToString(CultureInfo.InvariantCulture))
            .Should().BeNull();
    }

    /// <summary>And at the other end: a number decimal can hold but a tick count cannot is null, not an
    /// <c>OverflowException</c> thrown out of the multiply and answered as a 500.</summary>
    [Theory]
    [InlineData("1000000000000")]
    [InlineData("79228162514264337593543950335")]
    public void A_bare_number_too_large_to_be_a_tick_count_is_refused(string value)
    {
        S3Metadata.ParseMtime(value).Should().BeNull();
    }

    /// <summary>An mtime nobody can read is not worth refusing an upload over: the object still arrives, the
    /// value is still echoed back verbatim, and the node keeps the server's own clock.</summary>
    [Fact]
    public void An_unreadable_mtime_is_kept_but_does_not_set_the_node_mtime()
    {
        var meta = S3Metadata.Read(Request(("x-amz-meta-mtime", "not-a-time")), "/b/k");

        meta.Mtime.Should().BeNull();
        meta.UserMeta!["mtime"].Should().Be("not-a-time");
    }

    [Fact]
    public void Metadata_over_two_kibibytes_is_MetadataTooLarge()
    {
        var request = Request(("x-amz-meta-big", new string('x', 2049)));

        var error = Assert.Throws<S3Exception>(() => S3Metadata.Read(request, "/b/k"));

        error.Status.Should().Be(400);
        error.Code.Should().Be("MetadataTooLarge");
        error.Resource.Should().Be("/b/k");
    }

    /// <summary>The cap is over the whole set, keys included, exactly as S3 counts it — otherwise a thousand
    /// tiny headers would slip past a per-header check.</summary>
    [Fact]
    public void The_cap_counts_every_key_and_value_together()
    {
        var headers = Enumerable
            .Range(0, 30)
            .Select(i => ($"x-amz-meta-k{i.ToString(CultureInfo.InvariantCulture)}", new string('v', 100)))
            .ToArray();

        Assert.Throws<S3Exception>(() => S3Metadata.Read(Request(headers), "/b/k")).Code
            .Should().Be("MetadataTooLarge");
    }

    [Fact]
    public void Exactly_two_kibibytes_is_accepted()
    {
        // "k" + 2047 value bytes = 2048.
        var request = Request(("x-amz-meta-k", new string('v', 2047)));

        S3Metadata.Read(request, "/b/k").UserMeta.Should().ContainKey("k");
    }

    /// <summary>T8/M1: the cap is over what the node ends up holding, and the encoded tag set is one of the
    /// entries it holds. Counted from the other end, ten maximal tags are ~3.8 KiB, so leaving them out of
    /// the sum let an object keep about three times the 2 KiB FS §14.3 publishes.</summary>
    [Fact]
    public void The_cap_counts_the_tag_set_the_x_amz_tagging_header_adds()
    {
        // "k" + value + "psps-tags" (9) + "k=v" (3) = 2049.
        var request = Request(("x-amz-meta-k", new string('v', 2036)), ("x-amz-tagging", "k=v"));

        var error = Assert.Throws<S3Exception>(
            () => S3Tags.WithRequestTags(S3Metadata.Read(request, "/b/k"), request, "/b/k"));

        error.Status.Should().Be(400);
        error.Code.Should().Be("MetadataTooLarge");
        error.Resource.Should().Be("/b/k");
    }

    [Fact]
    public void Exactly_two_kibibytes_including_the_tag_set_is_accepted()
    {
        // One byte less: 1 + 2035 + 9 + 3 = 2048.
        var request = Request(("x-amz-meta-k", new string('v', 2035)), ("x-amz-tagging", "k=v"));

        var meta = S3Tags.WithRequestTags(S3Metadata.Read(request, "/b/k"), request, "/b/k");

        S3Metadata.TotalBytes(meta.UserMeta).Should().Be(S3Metadata.MaxTotalBytes);
        S3Tags.Read(meta.UserMeta).Should().ContainSingle(t => t.Key == "k" && t.Value == "v");
    }

    [Fact]
    public void No_metadata_headers_leave_the_set_null()
    {
        var meta = S3Metadata.Read(Request(), "/b/k");

        meta.UserMeta.Should().BeNull();
        meta.Mtime.Should().BeNull();
    }

    [Fact]
    public void The_content_type_defaults_to_binary_octet_stream()
    {
        S3Metadata.Read(Request(), "/b/k").ContentType.Should().Be("binary/octet-stream");

        var typed = Request();
        typed.ContentType = "image/jpeg";
        S3Metadata.Read(typed, "/b/k").ContentType.Should().Be("image/jpeg");
    }

    [Fact]
    public void The_response_carries_one_x_amz_meta_header_per_entry()
    {
        var response = new DefaultHttpContext().Response;

        S3Metadata.Write(response, """{"foo":"bar"}""");

        response.Headers["x-amz-meta-foo"].ToString().Should().Be("bar");
    }

    /// <summary>System keys (Task 8's tagging, and the <c>psps-partition</c> placement hint) live in the same
    /// map but are ours, not the client's: echoing them back would have a tool copy them onto the next
    /// object it writes.</summary>
    [Fact]
    public void A_psps_prefixed_key_is_stored_but_never_echoed()
    {
        var request = Request(("x-amz-meta-psps-partition", "p2"), ("x-amz-meta-foo", "bar"));
        var meta = S3Metadata.Read(request, "/b/k");
        meta.UserMeta.Should().ContainKey("psps-partition");

        var response = new DefaultHttpContext().Response;
        S3Metadata.Write(response, """{"psps-partition":"p2","foo":"bar"}""");

        response.Headers.Should().NotContainKey("x-amz-meta-psps-partition");
        response.Headers["x-amz-meta-foo"].ToString().Should().Be("bar");
    }

    [Fact]
    public void The_partition_override_is_read_off_the_system_key()
    {
        var meta = S3Metadata.Read(Request(("x-amz-meta-psps-partition", "p2")), "/b/k");

        S3Metadata.PartitionOverride(meta.UserMeta).Should().Be("p2");
        S3Metadata.PartitionOverride(null).Should().BeNull();
    }

    [Fact]
    public void Writing_a_null_or_unreadable_metadata_document_adds_no_headers()
    {
        var response = new DefaultHttpContext().Response;

        S3Metadata.Write(response, null);
        S3Metadata.Write(response, "not json");

        response.Headers.Should().NotContain(h => h.Key.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase));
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
