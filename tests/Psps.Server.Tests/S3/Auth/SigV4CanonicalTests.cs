using System.Text;
using FluentAssertions;
using Psps.Server.Api.S3.Auth;

namespace Psps.Server.Tests.S3.Auth;

/// <summary>DS §9.3 canonicalisation and signing, checked against the vectors transcribed from the AWS
/// documents "Examples: Signature Calculations in AWS Signature Version 4" (S3 developer guide) and the
/// AWS SigV4 test suite (<c>get-vanilla</c>). These are pure functions: no credential store, no clock.</summary>
public sealed class SigV4CanonicalTests
{
    private const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    [Fact]
    public void EncodePathSegment_encodes_space_and_plus_but_keeps_unreserved()
    {
        SigV4Canonical.EncodePathSegment("my photo+1.jpg").Should().Be("my%20photo%2B1.jpg");
        SigV4Canonical.EncodePathSegment("a~b-c_d.e").Should().Be("a~b-c_d.e");
    }

    [Fact]
    public void EncodePathSegment_uses_uppercase_hex_and_utf8_bytes()
    {
        SigV4Canonical.EncodePathSegment("ü").Should().Be("%C3%BC");
        SigV4Canonical.EncodePathSegment("a/b").Should().Be("a%2Fb");
    }

    [Fact]
    public void CanonicalUri_encodes_each_segment_and_keeps_the_separators()
    {
        SigV4Canonical.CanonicalUri("/photos/2025/a b.jpg").Should().Be("/photos/2025/a%20b.jpg");
        SigV4Canonical.CanonicalUri("/").Should().Be("/");
        SigV4Canonical.CanonicalUri("").Should().Be("/");
    }

    /// <summary>The path reaches us already decoded by the host, so a '%' in a segment is a literal percent
    /// from the object key and is encoded once more: the "never double-encode" rule of DS §9.3 read the other
    /// way round. A client that wants a literal '%2F' in a key sends '%252F', which arrives here as '%2F'.</summary>
    [Fact]
    public void CanonicalUri_encodes_a_literal_percent_once_more_because_the_segment_arrives_decoded()
    {
        SigV4Canonical.CanonicalUri("/photos/%2Fx").Should().Be("/photos/%252Fx");
    }

    [Fact]
    public void CanonicalQuery_sorts_by_encoded_key_and_encodes_values()
    {
        var query = new[]
        {
            new KeyValuePair<string, string?>("prefix", "a b"),
            new KeyValuePair<string, string?>("list-type", "2"),
            new KeyValuePair<string, string?>("delimiter", "/"),
        };

        SigV4Canonical.CanonicalQuery(query).Should().Be("delimiter=%2F&list-type=2&prefix=a%20b");
    }

    [Fact]
    public void CanonicalQuery_renders_a_valueless_key_as_key_equals_nothing()
    {
        var query = new[] { new KeyValuePair<string, string?>("uploads", null) };

        SigV4Canonical.CanonicalQuery(query).Should().Be("uploads=");
    }

    [Fact]
    public void CanonicalQuery_can_exclude_the_signature_parameter_and_sorts_repeats_by_value()
    {
        var query = new[]
        {
            new KeyValuePair<string, string?>("X-Amz-Signature", "deadbeef"),
            new KeyValuePair<string, string?>("k", "b"),
            new KeyValuePair<string, string?>("k", "a"),
        };

        SigV4Canonical.CanonicalQuery(query, "X-Amz-Signature").Should().Be("k=a&k=b");
    }

    [Fact]
    public void EncodeQueryValue_encodes_plus_as_a_literal_plus()
    {
        SigV4Canonical.EncodeQueryValue("a+b c=d&e").Should().Be("a%2Bb%20c%3Dd%26e");
    }

    [Fact]
    public void CanonicalHeaders_trims_and_collapses_inner_spaces_and_sorts_by_name()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-amz-meta-note"] = "  a   b  ",
            ["host"] = "example.amazonaws.com",
        };

        var canonical = SigV4Canonical.CanonicalHeaders(
            ["x-amz-meta-note", "host"],
            name => headers.GetValueOrDefault(name));

        canonical.Should().Be("host:example.amazonaws.com\nx-amz-meta-note:a b\n");
    }

    /// <summary>AWS "Deriving the signing key" worked example. The published hex is for service <c>iam</c>
    /// (region us-east-1, date 20150830); the <c>get-vanilla</c> case below pins the same chain for service
    /// "service", so both the key derivation and the signature are covered.</summary>
    [Fact]
    public void SigningKey_matches_the_aws_documented_derivation_example()
    {
        var key = SigV4Canonical.SigningKey(
            "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY", "20150830", "us-east-1", "iam");

        SigV4Canonical.Hex(key).Should()
            .Be("c4afb1cc5771d871763a393e44b703571b55cc28424d1a5e86da6ed3c154a4b9");
    }

    [Fact]
    public void Sha256Hex_of_the_empty_payload_is_the_documented_constant()
    {
        SigV4Canonical.Sha256Hex(ReadOnlySpan<byte>.Empty).Should().Be(EmptySha256);
    }

    /// <summary>AWS SigV4 test suite, case <c>get-vanilla</c> (service "service", region us-east-1).</summary>
    [Fact]
    public void Get_vanilla_test_suite_vector_reproduces_the_documented_signature()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = "example.amazonaws.com",
            ["x-amz-date"] = "20150830T123600Z",
        };
        string[] signedHeaders = ["host", "x-amz-date"];

        var canonicalRequest = SigV4Signer.CanonicalRequest(
            "GET",
            SigV4Canonical.CanonicalUri("/"),
            SigV4Canonical.CanonicalQuery([]),
            SigV4Canonical.CanonicalHeaders(signedHeaders, name => headers.GetValueOrDefault(name)),
            string.Join(';', signedHeaders),
            EmptySha256);

        canonicalRequest.Should().Be(
            "GET\n/\n\nhost:example.amazonaws.com\nx-amz-date:20150830T123600Z\n\nhost;x-amz-date\n" + EmptySha256);

        var credential = new SigV4Credential("AKIDEXAMPLE", "20150830", "us-east-1", "service");
        var stringToSign = SigV4Signer.StringToSign("20150830T123600Z", SigV4Signer.Scope(credential), canonicalRequest);

        stringToSign.Should().Be(
            "AWS4-HMAC-SHA256\n20150830T123600Z\n20150830/us-east-1/service/aws4_request\n" +
            "bb579772317eb040ac9ed261061d46c1f17a8133879d6129b6e1c25292927e63");

        SigV4Signer.Sign("wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY", credential, stringToSign).Should()
            .Be("5fa00fa31553b73ebf1942676e86291e8372ff2a2260956d9b8aae1d763fbf31");
    }

    /// <summary>S3 developer guide, "Signature Calculations for the Authorization Header": GET Object with a
    /// Range header.</summary>
    [Fact]
    public void S3_header_authorization_example_reproduces_the_documented_signature()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = "examplebucket.s3.amazonaws.com",
            ["range"] = "bytes=0-9",
            ["x-amz-content-sha256"] = EmptySha256,
            ["x-amz-date"] = "20130524T000000Z",
        };
        string[] signedHeaders = ["host", "range", "x-amz-content-sha256", "x-amz-date"];

        var canonicalRequest = SigV4Signer.CanonicalRequest(
            "GET",
            SigV4Canonical.CanonicalUri("/test.txt"),
            SigV4Canonical.CanonicalQuery([]),
            SigV4Canonical.CanonicalHeaders(signedHeaders, name => headers.GetValueOrDefault(name)),
            string.Join(';', signedHeaders),
            EmptySha256);

        var credential = new SigV4Credential("AKIAIOSFODNN7EXAMPLE", "20130524", "us-east-1", "s3");
        var stringToSign = SigV4Signer.StringToSign("20130524T000000Z", SigV4Signer.Scope(credential), canonicalRequest);

        SigV4Signer.Sign("wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", credential, stringToSign).Should()
            .Be("f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41");
    }

    /// <summary>S3 developer guide, "Signature Calculations for Query Parameters": presigned GET Object.</summary>
    [Fact]
    public void S3_presigned_example_reproduces_the_documented_signature()
    {
        var query = new[]
        {
            new KeyValuePair<string, string?>("X-Amz-Algorithm", "AWS4-HMAC-SHA256"),
            new KeyValuePair<string, string?>("X-Amz-Credential", "AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request"),
            new KeyValuePair<string, string?>("X-Amz-Date", "20130524T000000Z"),
            new KeyValuePair<string, string?>("X-Amz-Expires", "86400"),
            new KeyValuePair<string, string?>("X-Amz-SignedHeaders", "host"),
        };

        var canonicalQuery = SigV4Canonical.CanonicalQuery(query, "X-Amz-Signature");
        canonicalQuery.Should().Be(
            "X-Amz-Algorithm=AWS4-HMAC-SHA256" +
            "&X-Amz-Credential=AKIAIOSFODNN7EXAMPLE%2F20130524%2Fus-east-1%2Fs3%2Faws4_request" +
            "&X-Amz-Date=20130524T000000Z&X-Amz-Expires=86400&X-Amz-SignedHeaders=host");

        var canonicalRequest = SigV4Signer.CanonicalRequest(
            "GET",
            SigV4Canonical.CanonicalUri("/test.txt"),
            canonicalQuery,
            SigV4Canonical.CanonicalHeaders(["host"], _ => "examplebucket.s3.amazonaws.com"),
            "host",
            "UNSIGNED-PAYLOAD");

        var credential = new SigV4Credential("AKIAIOSFODNN7EXAMPLE", "20130524", "us-east-1", "s3");
        var stringToSign = SigV4Signer.StringToSign("20130524T000000Z", SigV4Signer.Scope(credential), canonicalRequest);

        SigV4Signer.Sign("wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", credential, stringToSign).Should()
            .Be("aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404");
    }

    [Fact]
    public void Hex_is_lowercase()
    {
        SigV4Canonical.Hex(Encoding.ASCII.GetBytes("ÿ")).Should().NotBeNull();
        SigV4Canonical.Hex(new byte[] { 0xAB, 0x0F }).Should().Be("ab0f");
    }
}
