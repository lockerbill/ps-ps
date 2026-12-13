using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Fakes;
using Psps.Server.Tests.S3;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Logging;

/// <summary>"Secrets are never logged" (DS §9.4, FS §12), proven end to end rather than per enricher: each
/// fact drives a real request that handles a credential — a partition's provider secret, a new API key, a new
/// S3 credential, a bearer token, a SigV4 signature, an OAuth code and client secret — with a unique canary
/// value, then reads back EVERYTHING the host logged since (rendered messages, every property value and every
/// exception, <see cref="CapturingLogSink.TextSince"/>) and asserts the canary is nowhere in it. The failure
/// paths are included on purpose: a refused add or a rejected signature is where a secret is most likely to
/// end up in an exception message or a warning.
///
/// <para>A real Kestrel listener, because the SigV4 facts sign the raw request target (see
/// <see cref="S3TestClient"/>).</para></summary>
public sealed partial class SecretsNeverLoggedTests : IAsyncLifetime
{
    private const string OAuthProvider = "fake";
    private const string RedirectUri = "http://127.0.0.1:1234/callback/";

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "psps-tests", "secrets-" + Ulid.NewString());
    private PspsFactory _factory = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.ConfigureServices = services =>
            {
                services.ReplaceAdapterFactory(new StubS3AdapterFactory(Path.Combine(_scratch, "s3")));
                services.ReplaceAdapterFactory(new FakeOAuthAdapterFactory());
            };
        });

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();

        try
        {
            if (Directory.Exists(_scratch))
            {
                Directory.Delete(_scratch, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Teardown tidiness only.
        }
    }

    [Fact]
    public async Task Adding_an_s3_partition_logs_neither_its_key_id_nor_its_secret_whether_it_succeeds_or_is_refused()
    {
        const string SecretCanary = "CANARY-s3-secret-2b91d7";
        const string KeyIdCanary = "CANARYAKID0000E2E";
        var mark = _factory.Logs.Mark();

        using var client = _factory.CreateClient();
        using (var created = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name = "canary-s3", provider = "s3", config = S3Config("psps-canary", KeyIdCanary, SecretCanary) },
            PspsJsonOptions.Web,
            Ct))
        {
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        }

        // Refused by the provider's own validation — a bucket name S3 does not allow — after the server has
        // held the plaintext config.
        using (var refused = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name = "canary-s3-bad", provider = "s3", config = S3Config("Not_A_Bucket", KeyIdCanary + "B", SecretCanary + "-b") },
            PspsJsonOptions.Web,
            Ct))
        {
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        AssertNotLogged(_factory, mark, SecretCanary, KeyIdCanary);
    }

    [Fact]
    public async Task A_new_api_key_is_never_logged_when_created_or_used()
    {
        var mark = _factory.Logs.Mark();

        var token = await _factory.CreateKeyAsync(ApiScope.Ro, name: "canary-key");
        using var client = _factory.CreateClient(token);
        using (var allowed = await client.GetAsync("/v1/status", Ct))
        {
            allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var forbidden = await client.PostAsJsonAsync("/v1/auth/keys", new { name = "nope", scope = "ro" }, PspsJsonOptions.Web, Ct))
        {
            forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a read-only key cannot mint keys");
        }

        AssertNotLogged(_factory, mark, token);
    }

    [Fact]
    public async Task A_new_s3_credential_secret_is_never_logged_when_created_or_used()
    {
        var mark = _factory.Logs.Mark();

        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw, name: "canary-s3-credential");
        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(_factory, HttpMethod.Get, "/", accessKeyId, secret);
        using (var response = await raw.SendAsync(request, Ct))
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK, "a correctly signed ListBuckets succeeds");
        }

        AssertNotLogged(_factory, mark, secret);
    }

    /// <summary>The other half of the rule: redaction masks secrets, not the identifiers an operator needs.
    /// A credential whose stored secret no longer decrypts is refused with a warning that must still name
    /// which credential it is — its row id and its access key id both survive the enricher — while the
    /// secret and the ciphertext stay out.</summary>
    [Fact]
    public async Task An_undecryptable_s3_credential_is_named_by_its_ids_in_the_warning_and_its_secret_is_not()
    {
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw, name: "canary-undecryptable");
        // nosemgrep: generic.secrets.security.detected-telegram-bot-api-key.detected-telegram-bot-api-key -- a deliberately undecryptable ciphertext of 'A's; the "1:" of the enc:v1: prefix is what the rule's digits-colon-35-chars pattern matches.
        const string Garbage = "enc:v1:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

        string credentialId;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IS3CredentialRepository>();
            var credential = (await repository.GetByAccessKeyIdAsync(accessKeyId, Ct))!;
            credentialId = credential.Id;
            credential.SecretEncrypted = Garbage;
            await repository.UpdateAsync(credential, Ct);
        }

        var mark = _factory.Logs.Mark();
        using var raw = _factory.CreateClient(token: "");
        using (var request = S3TestClient.Signed(_factory, HttpMethod.Get, "/", accessKeyId, secret))
        using (var response = await raw.SendAsync(request, Ct))
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        var warning = _factory.Logs.WarningsSince(mark)
            .Should().ContainSingle(w => w.Contains("could not be decrypted", StringComparison.Ordinal)).Subject;
        warning.Should().Contain(credentialId).And.Contain(accessKeyId);
        AssertNotLogged(_factory, mark, secret, Garbage);
    }

    [Theory]
    [InlineData("psps_CANARYbearer000000000000000000000000000000")]
    [InlineData("CANARY-not-even-a-psps-token-8c1f")]
    public async Task A_bearer_token_the_server_refuses_is_never_logged(string canary)
    {
        var mark = _factory.Logs.Mark();

        using var client = _factory.CreateClient(token: "");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/status");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", canary);
        using (var response = await client.SendAsync(request, Ct))
        {
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        AssertNotLogged(_factory, mark, canary);
    }

    [Fact]
    public async Task A_sigv4_request_with_a_bad_signature_logs_neither_the_signature_nor_the_secret()
    {
        // Hex, so the signature parses and the request reaches the comparison rather than failing earlier.
        const string HeaderCanary = "c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00deadbeef";
        const string QueryCanary = "facade00facade00facade00facade00facade00facade00facade00deadbeef";
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw, name: "canary-sigv4");
        var mark = _factory.Logs.Mark();

        using var raw = _factory.CreateClient(token: "");
        using (var request = S3TestClient.Signed(_factory, HttpMethod.Get, "/", accessKeyId, secret, forcedSignature: HeaderCanary))
        using (var response = await raw.SendAsync(request, Ct))
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("SignatureDoesNotMatch");
        }

        var presigned = S3TestClient.Presigned(_factory, HttpMethod.Get, "/", accessKeyId, secret);
        var tampered = SignatureParameter().Replace(presigned, "X-Amz-Signature=" + QueryCanary);
        using (var response = await raw.GetAsync(tampered, Ct))
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        AssertNotLogged(_factory, mark, HeaderCanary, QueryCanary, secret);
    }

    [Fact]
    public async Task An_oauth_add_and_reauth_log_neither_the_client_secret_nor_the_code()
    {
        const string ClientSecretCanary = "CANARY-oauth-client-secret-41aa";
        const string CodeCanary = "CANARY-oauth-code-93be";
        var mark = _factory.Logs.Mark();

        using var client = _factory.CreateClient();
        var state = await StartAsync(client, ClientSecretCanary);
        using var created = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name = "canary-oauth", provider = OAuthProvider, oauth = new { state, code = FakeOAuthFlow.GoodCode } },
            PspsJsonOptions.Web,
            Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var id = (await created.JsonAsync(Ct)).GetProperty("id").GetString()!;

        using var begun = await client.PostAsJsonAsync($"/v1/partitions/{id}/reauth", new { redirectUri = RedirectUri }, PspsJsonOptions.Web, Ct);
        begun.StatusCode.Should().Be(HttpStatusCode.OK, await begun.Content.ReadAsStringAsync(Ct));
        var reauthState = (await begun.JsonAsync(Ct)).GetProperty("state").GetString()!;

        // The fake provider refuses every code but its one good one, so this completion takes the failure
        // path — the one that has an exception to log.
        using var completed = await client.PostAsJsonAsync(
            $"/v1/partitions/{id}/reauth/complete",
            new { state = reauthState, code = CodeCanary },
            PspsJsonOptions.Web,
            Ct);
        completed.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        AssertNotLogged(_factory, mark, ClientSecretCanary, CodeCanary);
    }

    /// <summary>The add refused by the provider's pre-flight health check — after the server decrypted
    /// nothing but held the whole plaintext config — logs a warning or an error, and neither carries the
    /// secret. Its own factory: the stub's health is fixed per registration.</summary>
    [Fact]
    public async Task An_s3_add_refused_by_the_health_check_logs_no_secret()
    {
        const string SecretCanary = "CANARY-s3-unhealthy-secret-7d03";
        const string KeyIdCanary = "CANARYAKID0000SICK";

        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.CreateDefaultPartition = false;
            o.ConfigureServices = services =>
                services.ReplaceAdapterFactory(new StubS3AdapterFactory(Path.Combine(_scratch, "s3-sick"), healthy: false));
        });
        var mark = factory.Logs.Mark();

        using var client = factory.CreateClient();
        using var refused = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name = "canary-s3-sick", provider = "s3", config = S3Config("psps-sick", KeyIdCanary, SecretCanary) },
            PspsJsonOptions.Web,
            Ct);

        refused.IsSuccessStatusCode.Should().BeFalse();
        AssertNotLogged(factory, mark, SecretCanary, KeyIdCanary);
    }

    private static void AssertNotLogged(PspsFactory factory, long mark, params string[] canaries)
    {
        var logged = factory.Logs.TextSince(mark);
        logged.Should().NotBeEmpty("the requests above were logged at all — otherwise this proves nothing");

        foreach (var canary in canaries)
        {
            logged.Should().NotContain(canary);
        }
    }

    private static JsonObject S3Config(string bucket, string accessKeyId, string secretAccessKey) => new()
    {
        ["endpoint"] = "http://minio.invalid:9000",
        ["bucket"] = bucket,
        ["accessKeyId"] = accessKeyId,
        ["secretAccessKey"] = secretAccessKey,
        ["forcePathStyle"] = true,
        ["capacityBytes"] = 10L * 1024 * 1024 * 1024,
    };

    private static async Task<string> StartAsync(HttpClient client, string clientSecret)
    {
        using var response = await client.PostAsJsonAsync(
            "/v1/partitions/oauth/start",
            new { provider = OAuthProvider, redirectUri = RedirectUri, clientId = "canary-client", clientSecret },
            PspsJsonOptions.Web,
            Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));

        return (await response.JsonAsync(Ct)).GetProperty("state").GetString()!;
    }

    [GeneratedRegex("X-Amz-Signature=[0-9a-f]+")]
    private static partial Regex SignatureParameter();
}
