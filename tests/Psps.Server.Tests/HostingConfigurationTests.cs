using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Server.Hosting;

namespace Psps.Server.Tests;

/// <summary>Host wiring that is not exercised through the usual <see cref="PspsFactory"/> pipeline: what
/// Kestrel binds (FS §18 <c>server.listen</c>) and what a provider failure is allowed to say (FS §15).</summary>
public sealed class HostingConfigurationTests
{
    [Fact]
    public async Task Server_listen_setting_is_what_Kestrel_binds_when_no_urls_argument_is_given()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataDir = Path.Combine(Path.GetTempPath(), "psps-tests", Ulid.NewString());
        Directory.CreateDirectory(dataDir);

        try
        {
            var app = PspsServer.BuildApp(
                ["--dataDir", dataDir],
                builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Server:Listen"] = "http://127.0.0.1:0",
                    ["Server:AllowInsecure"] = "true",
                }));

            await using (app)
            {
                await app.StartAsync(ct);

                // Without the fallback this would be the ASP.NET Core default (localhost:5000), and
                // server.listen would be dead config.
                app.Urls.Should().ContainSingle().Which.Should().StartWith("http://127.0.0.1:");
                await app.StopAsync(ct);
            }
        }
        finally
        {
            // Pooled SQLite connections keep psps.db open on Windows after the host is disposed; the temp
            // directory is best-effort cleanup either way, never the point of the test.
            // ClearPool, never ClearAllPools — see PspsFactory: clearing every pool in the process closes
            // other parallel test classes' live handles and can deadlock them.
            using (var connection = new SqliteConnection(Psps.Index.IndexServiceCollectionExtensions.BuildConnectionString(dataDir)))
            {
                SqliteConnection.ClearPool(connection);
            }

            try
            {
                if (Directory.Exists(dataDir))
                {
                    Directory.Delete(dataDir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task Provider_error_envelope_never_repeats_the_providers_own_message()
    {
        var context = new DefaultHttpContext { TraceIdentifier = "req-1" };
        using var body = new MemoryStream();
        context.Response.Body = body;

        var handler = new PspsExceptionHandler(NullLogger<PspsExceptionHandler>.Instance);
        var handled = await handler.TryHandleAsync(
            context,
            new StorageException("localfs", @"C:\secret\path\to\partition\file.txt"),
            TestContext.Current.CancellationToken);

        handled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(502);

        var json = JsonSerializer.Deserialize<JsonElement>(body.ToArray());
        var error = json.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("ProviderError");
        error.GetProperty("message").GetString().Should().Be("provider error");
        error.GetProperty("details").GetProperty("provider").GetString().Should().Be("localfs");

        // The whole body, not just the message: nothing may echo the path back to the caller.
        System.Text.Encoding.UTF8.GetString(body.ToArray()).Should().NotContain("secret");
    }

    [Fact]
    public async Task RateLimited_is_a_429_carrying_Retry_After()
    {
        var context = new DefaultHttpContext { TraceIdentifier = "req-2" };
        using var body = new MemoryStream();
        context.Response.Body = body;

        var handler = new PspsExceptionHandler(NullLogger<PspsExceptionHandler>.Instance);
        var handled = await handler.TryHandleAsync(
            context,
            new RateLimitedException("too many failed password attempts", TimeSpan.FromSeconds(90)),
            TestContext.Current.CancellationToken);

        handled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(429);
        context.Response.Headers.RetryAfter.ToString().Should().Be("90");

        var json = JsonSerializer.Deserialize<JsonElement>(body.ToArray());
        var error = json.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("RateLimited");
        error.GetProperty("message").GetString().Should().Be("too many failed password attempts");
    }
}
