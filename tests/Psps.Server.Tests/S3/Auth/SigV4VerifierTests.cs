using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Security;
using Psps.Core.Domain;
using Psps.Core.Services;
using Psps.Core.Time;
using Psps.Server.Api.S3.Auth;

namespace Psps.Server.Tests.S3.Auth;

/// <summary>DS §9.3: end-to-end SigV4 verification over a fake credential store and a fake clock.
///
/// The AWS documented examples use the access key id <c>AKIAIOSFODNN7EXAMPLE</c>, which psps rejects on shape
/// before it ever reaches the store (FS §12.2 mints "PSPS" + 16 uppercase alphanumerics), so the examples run
/// here under a psps-shaped id. That changes nothing for the header form — the access key id is not part of
/// the canonical request — so the documented signature <c>f0e8bdb8…</c> is still asserted verbatim. The
/// presigned example does carry the id inside <c>X-Amz-Credential</c>, so its documented signature is pinned
/// in <see cref="SigV4CanonicalTests"/> instead and the case here re-signs with the psps id.
///
/// The canonical URI is the raw request path verbatim, so every case below signs exactly the path string it
/// then sends.</summary>
public sealed class SigV4VerifierTests
{
    private const string ExampleAccessKeyId = "PSPSEXAMPLEKEYID1234";
    private const string ExampleSecret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
    private const string ExampleHost = "examplebucket.s3.amazonaws.com";
    private const string ExampleTimestamp = "20130524T000000Z";

    private static readonly DateTimeOffset ExampleTime = new(2013, 5, 24, 0, 0, 0, TimeSpan.Zero);

    private static readonly SigV4Credential ExampleCredential =
        new(ExampleAccessKeyId, "20130524", "us-east-1", "s3");

    private sealed class PassthroughProtector : ISecretProtector
    {
        public string Protect(string plaintext) => "enc:" + plaintext;

        public string Unprotect(string protectedValue) => protectedValue["enc:".Length..];

        public bool IsProtected(string value) => value.StartsWith("enc:", StringComparison.Ordinal);
    }

    private sealed class InMemoryS3Credentials : IS3CredentialRepository
    {
        private readonly List<S3Credential> _rows = [];

        public Task<S3Credential?> GetByAccessKeyIdAsync(string accessKeyId, CancellationToken ct) =>
            Task.FromResult(_rows.FirstOrDefault(c => c.AccessKeyId == accessKeyId));

        public Task<S3Credential?> GetByIdAsync(string id, CancellationToken ct) =>
            Task.FromResult(_rows.FirstOrDefault(c => c.Id == id));

        public Task<IReadOnlyList<S3Credential>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<S3Credential>>(_rows);

        public Task AddAsync(S3Credential credential, CancellationToken ct)
        {
            _rows.Add(credential);
            return Task.CompletedTask;
        }

        public Task UpdateAsync(S3Credential credential, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class TestClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private static (SigV4Verifier Verifier, TestClock Clock) NewVerifier(
        string secret = ExampleSecret,
        string accessKeyId = ExampleAccessKeyId,
        DateTimeOffset? now = null)
    {
        var protector = new PassthroughProtector();
        var repository = new InMemoryS3Credentials();
        repository.AddAsync(
            new S3Credential
            {
                Id = "sc_test",
                Name = "example",
                AccessKeyId = accessKeyId,
                SecretEncrypted = protector.Protect(secret),
                Scope = ApiScope.Rw,
                CreatedAt = ExampleTime,
            },
            CancellationToken.None).GetAwaiter().GetResult();

        var clock = new TestClock(now ?? ExampleTime);
        return (new SigV4Verifier(new S3CredentialService(repository, protector, clock, NullLogger<S3CredentialService>.Instance), clock), clock);
    }

    private static SigV4RequestView View(
        string method,
        string path,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyList<KeyValuePair<string, string?>>? query = null) =>
        new(method, path, query ?? [], name => headers.GetValueOrDefault(name));

    private static Dictionary<string, string> ExampleHeaders() =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = ExampleHost,
            ["range"] = "bytes=0-9",
            ["x-amz-content-sha256"] = EmptySha256,
            ["x-amz-date"] = ExampleTimestamp,
        };

    /// <summary>Builds an Authorization header the way a client would, using the same canonicalisation the
    /// verifier uses. The documented-vector cases below hard-code the signature instead.</summary>
    private static string SignHeaderAuth(
        string method,
        string path,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyList<string> signedHeaders,
        string secret = ExampleSecret,
        SigV4Credential? credential = null,
        IReadOnlyList<KeyValuePair<string, string?>>? query = null)
    {
        credential ??= ExampleCredential;
        var canonicalRequest = SigV4Signer.CanonicalRequest(
            method,
            path,
            SigV4Canonical.CanonicalQuery(query ?? []),
            SigV4Canonical.CanonicalHeaders(signedHeaders, name => headers.GetValueOrDefault(name)),
            string.Join(';', signedHeaders),
            headers["x-amz-content-sha256"]);

        var stringToSign = SigV4Signer.StringToSign(
            headers["x-amz-date"], SigV4Signer.Scope(credential), canonicalRequest);

        var signature = SigV4Signer.Sign(secret, credential, stringToSign);

        return $"{SigV4Signer.Algorithm} Credential={credential.AccessKeyId}/{SigV4Signer.Scope(credential)}, " +
               $"SignedHeaders={string.Join(';', signedHeaders)}, Signature={signature}";
    }

    private static List<KeyValuePair<string, string?>> PresignedQuery(
        string expires = "86400",
        string accessKeyId = ExampleAccessKeyId) =>
        [
            new("X-Amz-Algorithm", SigV4Signer.Algorithm),
            new("X-Amz-Credential", $"{accessKeyId}/20130524/us-east-1/s3/aws4_request"),
            new("X-Amz-Date", ExampleTimestamp),
            new("X-Amz-Expires", expires),
            new("X-Amz-SignedHeaders", "host"),
        ];

    private static List<KeyValuePair<string, string?>> SignPresigned(
        List<KeyValuePair<string, string?>> query,
        string secret = ExampleSecret,
        SigV4Credential? credential = null)
    {
        credential ??= ExampleCredential;
        var canonicalRequest = SigV4Signer.CanonicalRequest(
            "GET",
            "/test.txt",
            SigV4Canonical.CanonicalQuery(query, "X-Amz-Signature"),
            SigV4Canonical.CanonicalHeaders(["host"], _ => ExampleHost),
            "host",
            SigV4Parser.UnsignedPayload);

        var stringToSign = SigV4Signer.StringToSign(
            ExampleTimestamp, SigV4Signer.Scope(credential), canonicalRequest);

        return [.. query, new("X-Amz-Signature", SigV4Signer.Sign(secret, credential, stringToSign))];
    }

    /// <summary>The S3 developer guide "Authorization header" example, signature asserted verbatim.</summary>
    [Fact]
    public async Task Header_form_verifies_the_documented_s3_example_signature()
    {
        var (verifier, _) = NewVerifier();
        var headers = ExampleHeaders();
        headers["authorization"] =
            $"{SigV4Signer.Algorithm} Credential={ExampleAccessKeyId}/20130524/us-east-1/s3/aws4_request, " +
            "SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, " +
            "Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41";

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.None);
        result.Parsed!.Credential.AccessKeyId.Should().Be(ExampleAccessKeyId);
        result.Parsed.PayloadHash.Should().Be(EmptySha256);
        result.Principal!.CredentialId.Should().Be("sc_test");
        result.Principal.AccessKeyId.Should().Be(ExampleAccessKeyId);
        result.Principal.Scope.Should().Be(ApiScope.Rw);
    }

    /// <summary>The signing key is handed back on success so an <c>aws-chunked</c> body's per-chunk
    /// signatures can be verified without looking the credential up (and decrypting the secret) a second
    /// time. It is derived from the secret but not reversible to it.</summary>
    [Fact]
    public async Task A_verified_request_carries_the_signing_key_for_its_credential_scope()
    {
        var (verifier, _) = NewVerifier();
        var headers = ExampleHeaders();
        headers["authorization"] =
            $"{SigV4Signer.Algorithm} Credential={ExampleAccessKeyId}/20130524/us-east-1/s3/aws4_request, " +
            "SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, " +
            "Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41";

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.None);
        result.SigningKey.Should().Equal(
            SigV4Canonical.SigningKey(ExampleSecret, "20130524", "us-east-1", "s3"));
    }

    [Fact]
    public async Task A_refused_request_carries_no_signing_key()
    {
        var (verifier, _) = NewVerifier();
        var headers = ExampleHeaders();
        headers["authorization"] =
            $"{SigV4Signer.Algorithm} Credential={ExampleAccessKeyId}/20130524/us-east-1/s3/aws4_request, " +
            "SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, " +
            $"Signature={new string('a', 64)}";

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.SignatureDoesNotMatch);
        result.SigningKey.Should().BeNull();
        result.Principal.Should().BeNull();
    }

    [Fact]
    public async Task Presigned_form_verifies()
    {
        var (verifier, _) = NewVerifier();
        var query = SignPresigned(PresignedQuery());
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["host"] = ExampleHost };

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers, query), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.None);
        result.Parsed!.IsPresigned.Should().BeTrue();
        result.Parsed.Expires.Should().Be(TimeSpan.FromSeconds(86400));
        result.Parsed.PayloadHash.Should().Be(SigV4Parser.UnsignedPayload);
    }

    [Fact]
    public async Task Wrong_secret_fails_with_SignatureDoesNotMatch_and_reports_what_was_signed()
    {
        var (verifier, _) = NewVerifier(secret: "0123456789012345678901234567890123456789");
        var headers = ExampleHeaders();
        headers["authorization"] = SignHeaderAuth(
            "GET", "/test.txt", headers, ["host", "range", "x-amz-content-sha256", "x-amz-date"]);

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.SignatureDoesNotMatch);
        result.CanonicalRequest.Should().StartWith("GET\n/test.txt\n\nhost:");
        result.StringToSign.Should().StartWith("AWS4-HMAC-SHA256\n20130524T000000Z\n");
    }

    [Fact]
    public async Task Unknown_access_key_id_fails_with_InvalidAccessKeyId()
    {
        var (verifier, _) = NewVerifier(accessKeyId: "PSPSSOMEOTHERKEY1234");
        var headers = ExampleHeaders();
        headers["authorization"] = SignHeaderAuth(
            "GET", "/test.txt", headers, ["host", "range", "x-amz-content-sha256", "x-amz-date"]);

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.InvalidAccessKeyId);
    }

    [Fact]
    public async Task A_clock_more_than_fifteen_minutes_off_fails_with_RequestTimeTooSkewed()
    {
        var (verifier, _) = NewVerifier(now: ExampleTime.AddMinutes(16));
        var headers = ExampleHeaders();
        headers["authorization"] = SignHeaderAuth(
            "GET", "/test.txt", headers, ["host", "range", "x-amz-content-sha256", "x-amz-date"]);

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.RequestTimeTooSkewed);
    }

    [Fact]
    public async Task A_clock_inside_the_skew_window_still_verifies()
    {
        var (verifier, _) = NewVerifier(now: ExampleTime.AddMinutes(14));
        var headers = ExampleHeaders();
        headers["authorization"] = SignHeaderAuth(
            "GET", "/test.txt", headers, ["host", "range", "x-amz-content-sha256", "x-amz-date"]);

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.None);
    }

    [Fact]
    public async Task A_presigned_url_past_its_expiry_fails_with_ExpiredPresign()
    {
        var (verifier, _) = NewVerifier(now: ExampleTime.AddSeconds(86401));
        var query = SignPresigned(PresignedQuery());
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["host"] = ExampleHost };

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers, query), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.ExpiredPresign);
        result.Message.Should().Be("Request has expired");
    }

    [Fact]
    public async Task A_presigned_expiry_over_seven_days_fails_with_MalformedAuth()
    {
        var (verifier, _) = NewVerifier();
        var query = SignPresigned(PresignedQuery(expires: "604801"));
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["host"] = ExampleHost };

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers, query), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.MalformedAuth);
    }

    [Fact]
    public async Task A_signed_header_the_request_does_not_carry_fails_with_SignatureDoesNotMatch()
    {
        var (verifier, _) = NewVerifier();
        var signedHeaders = new[] { "host", "range", "x-amz-content-sha256", "x-amz-date", "x-amz-meta-tag" };

        var signing = ExampleHeaders();
        signing["x-amz-meta-tag"] = "present-when-signed";
        var authorization = SignHeaderAuth("GET", "/test.txt", signing, signedHeaders);

        var sent = ExampleHeaders();
        sent["authorization"] = authorization;

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", sent), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.SignatureDoesNotMatch);
    }

    [Fact]
    public async Task SignedHeaders_without_host_fails_with_MalformedAuth()
    {
        var (verifier, _) = NewVerifier();
        var headers = ExampleHeaders();
        headers["authorization"] =
            $"{SigV4Signer.Algorithm} Credential={ExampleAccessKeyId}/20130524/us-east-1/s3/aws4_request, " +
            "SignedHeaders=x-amz-content-sha256;x-amz-date, " +
            "Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41";

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.MalformedAuth);
    }

    [Fact]
    public async Task Header_values_are_trimmed_and_inner_spaces_collapsed_before_signing()
    {
        var (verifier, _) = NewVerifier();
        var signedHeaders = new[] { "host", "x-amz-content-sha256", "x-amz-date", "x-amz-meta-note" };

        // The client signs the canonical value "a b"; the wire carries the padded original.
        var signing = ExampleHeaders();
        signing["x-amz-meta-note"] = "a b";
        var authorization = SignHeaderAuth("GET", "/test.txt", signing, signedHeaders);

        var sent = ExampleHeaders();
        sent["x-amz-meta-note"] = "  a   b  ";
        sent["authorization"] = authorization;

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", sent), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.None);
    }

    [Fact]
    public async Task A_missing_content_sha256_header_fails_with_MalformedAuth_and_names_the_header()
    {
        var (verifier, _) = NewVerifier();
        var headers = ExampleHeaders();
        headers["authorization"] = SignHeaderAuth(
            "GET", "/test.txt", headers, ["host", "range", "x-amz-content-sha256", "x-amz-date"]);
        headers.Remove("x-amz-content-sha256");

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.MalformedAuth);
        result.Message.Should().Be("Missing required header for this request: x-amz-content-sha256");
    }

    [Fact]
    public async Task A_service_other_than_s3_fails_with_InvalidService()
    {
        var (verifier, _) = NewVerifier();
        var headers = ExampleHeaders();
        headers["authorization"] =
            $"{SigV4Signer.Algorithm} Credential={ExampleAccessKeyId}/20130524/us-east-1/iam/aws4_request, " +
            "SignedHeaders=host;x-amz-content-sha256;x-amz-date, " +
            "Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41";

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.InvalidService);
    }

    [Fact]
    public async Task A_credential_scope_that_is_not_five_parts_fails_with_MalformedAuth()
    {
        var (verifier, _) = NewVerifier();
        var headers = ExampleHeaders();
        headers["authorization"] =
            $"{SigV4Signer.Algorithm} Credential={ExampleAccessKeyId}/20130524/us-east-1/s3, " +
            "SignedHeaders=host;x-amz-content-sha256;x-amz-date, " +
            "Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41";

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.MalformedAuth);
    }

    [Fact]
    public async Task No_authorization_at_all_fails_with_MissingAuth()
    {
        var (verifier, _) = NewVerifier();

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", ExampleHeaders()), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.MissingAuth);
    }

    [Fact]
    public async Task A_non_sigv4_algorithm_fails_with_UnsupportedAlgorithm()
    {
        var (verifier, _) = NewVerifier();
        var headers = ExampleHeaders();
        headers["authorization"] = "AWS PSPSEXAMPLEKEYID1234:c2lnbmF0dXJl";

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.UnsupportedAlgorithm);
    }

    [Fact]
    public async Task Authorization_elements_may_arrive_in_any_order_and_without_spaces()
    {
        var (verifier, _) = NewVerifier();
        var headers = ExampleHeaders();
        headers["authorization"] =
            "AWS4-HMAC-SHA256 " +
            "Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41," +
            "SignedHeaders=host;range;x-amz-content-sha256;x-amz-date," +
            $"Credential={ExampleAccessKeyId}/20130524/us-east-1/s3/aws4_request";

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.None);
    }

    [Fact]
    public async Task A_query_string_is_part_of_what_is_signed()
    {
        var (verifier, _) = NewVerifier();
        var query = new List<KeyValuePair<string, string?>>
        {
            new("list-type", "2"),
            new("prefix", "a b"),
        };

        var headers = ExampleHeaders();
        headers["authorization"] = SignHeaderAuth(
            "GET", "/", headers, ["host", "range", "x-amz-content-sha256", "x-amz-date"], query: query);

        var good = await verifier.VerifyAsync(
            View("GET", "/", headers, query), TestContext.Current.CancellationToken);
        good.Failure.Should().Be(SigV4Failure.None);

        var tampered = await verifier.VerifyAsync(
            View("GET", "/", headers, [new("list-type", "2"), new("prefix", "b b")]),
            TestContext.Current.CancellationToken);
        tampered.Failure.Should().Be(SigV4Failure.SignatureDoesNotMatch);
    }

    /// <summary>A key whose name contains a '/' reaches us as the raw path the client encoded and signed;
    /// verification must take that string as the canonical URI and neither decode nor re-encode it.</summary>
    [Fact]
    public async Task A_raw_path_with_a_percent_encoded_slash_verifies_against_the_path_as_sent()
    {
        var (verifier, _) = NewVerifier();
        const string rawPath = "/photos/a%2Fb%20c.jpg";

        var headers = ExampleHeaders();
        headers["authorization"] = SignHeaderAuth(
            "GET", rawPath, headers, ["host", "range", "x-amz-content-sha256", "x-amz-date"]);

        var result = await verifier.VerifyAsync(
            View("GET", rawPath, headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.None);
        result.CanonicalRequest.Should().StartWith("GET\n" + rawPath + "\n");
    }

    /// <summary>The same bytes signed under the decoded path do not verify: re-encoding the client's path
    /// would be the double-encoding DS §9.3 forbids.</summary>
    [Fact]
    public async Task A_signature_over_the_decoded_path_does_not_verify_against_the_raw_path()
    {
        var (verifier, _) = NewVerifier();

        var headers = ExampleHeaders();
        headers["authorization"] = SignHeaderAuth(
            "GET", "/photos/a/b c.jpg", headers, ["host", "range", "x-amz-content-sha256", "x-amz-date"]);

        var result = await verifier.VerifyAsync(
            View("GET", "/photos/a%2Fb%20c.jpg", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.SignatureDoesNotMatch);
    }

    /// <summary>DS §9.3: with no <c>x-amz-date</c>, the RFC 1123 <c>Date</c> header carries the timestamp,
    /// and the string to sign still uses its ISO 8601 basic form.</summary>
    [Fact]
    public async Task The_Date_header_is_used_when_x_amz_date_is_absent()
    {
        var (verifier, _) = NewVerifier();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = ExampleHost,
            ["x-amz-content-sha256"] = EmptySha256,
            ["x-amz-date"] = ExampleTimestamp,
        };

        // Sign with x-amz-date present, then send the same timestamp as an RFC 1123 Date header instead.
        var authorization = SignHeaderAuth(
            "GET", "/test.txt", headers, ["host", "x-amz-content-sha256"]);

        var sent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = ExampleHost,
            ["x-amz-content-sha256"] = EmptySha256,
            ["date"] = "Fri, 24 May 2013 00:00:00 GMT",
            ["authorization"] = authorization,
        };

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", sent), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.None);
        result.Parsed!.Timestamp.Should().Be(ExampleTime);
    }

    [Fact]
    public async Task A_request_with_neither_x_amz_date_nor_Date_fails_with_MalformedAuth()
    {
        var (verifier, _) = NewVerifier();
        var headers = ExampleHeaders();
        headers["authorization"] = SignHeaderAuth(
            "GET", "/test.txt", headers, ["host", "range", "x-amz-content-sha256", "x-amz-date"]);
        headers.Remove("x-amz-date");

        var result = await verifier.VerifyAsync(
            View("GET", "/test.txt", headers), TestContext.Current.CancellationToken);

        result.Failure.Should().Be(SigV4Failure.MalformedAuth);
    }
}
