using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;

namespace Psps.Server.Tests.Docs;

/// <summary>task-9-brief.md step 1: the served <c>/openapi/v1.json</c> document is checked against the FS
/// §13/§10.1 facts it must hold, then byte-for-byte (after JSON normalisation) against the committed
/// <c>docs/openapi/v1.json</c> — the file <c>.github/workflows/release.yml</c>'s <c>version</c> job refuses to
/// release without and whose copy the <c>release</c> job attaches as <c>openapi-v1.json</c>.
///
/// <para>Normalisation sorts every JSON object's keys and reformats without insignificant whitespace, so the
/// comparison is immune to property-ordering noise from the underlying OpenApi.NET object model; it does
/// <b>not</b> reorder JSON arrays, because an array's order is significant (parameters, path segments) or, for
/// the one array whose order was NOT meaningful — <c>document.Tags</c> — <see cref="Psps.Server.OpenApi.PspsOpenApiDocumentTransformer"/>
/// already sorts it deterministically before this test ever sees it.</para>
///
/// <para>With <c>PSPS_UPDATE_OPENAPI=1</c> set, a mismatch (or a missing file) is not a failure: the test
/// (re)writes <c>docs/openapi/v1.json</c> from what the server actually served and passes. That is the
/// intended way to regenerate the committed document after a deliberate API change.</para></summary>
public sealed class OpenApiDocumentTests
{
    private const string UpdateEnvironmentVariable = "PSPS_UPDATE_OPENAPI";
    private const string DriftMessage = "set PSPS_UPDATE_OPENAPI=1 and re-run to regenerate docs/openapi/v1.json";

    [Fact]
    public async Task Served_document_matches_the_FS_facts_and_the_committed_file()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var factory = await PspsFactory.CreateAsync(o => o.CreateDefaultPartition = false);

        // Empty token: CreateClient sends no Authorization header at all, so this also proves the route is
        // genuinely AllowAnonymous (FS §10.1) rather than merely reachable with this factory's admin key.
        using var client = factory.CreateClient(token: "");
        using var response = await client.GetAsync("/openapi/v1.json", ct);

        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        using var servedDocument = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var served = servedDocument.RootElement;

        served.GetProperty("openapi").GetString().Should().StartWith("3.", "the document must declare OpenAPI 3.x");
        served.GetProperty("info").GetProperty("version").GetString().Should().Be("v1", "info.version is pinned to the literal \"v1\", never the build version");

        var paths = served.GetProperty("paths");

        foreach (var expected in new[] { "/v1/status", "/v1/files", "/v1/uploads", "/v1/partitions", "/v1/shares" })
        {
            paths.TryGetProperty(expected, out _).Should().BeTrue($"the document must describe {expected}");
        }

        foreach (var pathProperty in paths.EnumerateObject())
        {
            pathProperty.Name.Should().NotContain("{bucket}", "the S3 catch-all is ExcludeFromDescription'd and must never leak into the document");
            pathProperty.Name.Should().NotContain("{**key}", "the S3 catch-all is ExcludeFromDescription'd and must never leak into the document");
        }

        paths.TryGetProperty("/s/{token}", out var shareRoute).Should().BeTrue("the public share route is public API and must be described");
        foreach (var operation in shareRoute.EnumerateObject())
        {
            HasBearerRequirement(operation.Value).Should().BeFalse($"{operation.Name} /s/{{token}} is AllowAnonymous and must carry no security requirement");
        }

        foreach (var pathProperty in paths.EnumerateObject())
        {
            if (!pathProperty.Name.StartsWith("/v1/", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var operation in pathProperty.Value.EnumerateObject())
            {
                HasBearerRequirement(operation.Value).Should().BeTrue(
                    $"{operation.Name} {pathProperty.Name} is under /v1 and must require the bearer scheme");
            }
        }

        var repoRoot = RepoRoot();
        var committedPath = Path.Combine(repoRoot, "docs", "openapi", "v1.json");
        var servedNormalized = Normalize(served);

        if (Environment.GetEnvironmentVariable(UpdateEnvironmentVariable) == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(committedPath)!);

            // Indented on disk for a reviewable diff; the drift check above (and below, on the next run)
            // re-parses and re-normalises both sides regardless, so this formatting choice cannot itself
            // cause a false mismatch.
            await File.WriteAllTextAsync(committedPath, Normalize(served, indented: true) + "\n", ct);
            return;
        }

        File.Exists(committedPath).Should().BeTrue(DriftMessage);

        using var committedDocument = JsonDocument.Parse(await File.ReadAllTextAsync(committedPath, ct));
        var committedNormalized = Normalize(committedDocument.RootElement);

        servedNormalized.Should().Be(committedNormalized, DriftMessage);
    }

    /// <summary>M12.8: <see cref="Utf8JsonWriter"/>'s indented output uses <see cref="Environment.NewLine"/>
    /// unless told otherwise, so a regeneration on Windows wrote CRLF into a file <c>.gitattributes</c> keeps
    /// as LF. The committed document is re-normalised here exactly as <c>PSPS_UPDATE_OPENAPI=1</c> writes it.</summary>
    [Fact]
    public async Task The_regenerated_document_uses_LF_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var committedPath = Path.Combine(RepoRoot(), "docs", "openapi", "v1.json");

        using var committed = JsonDocument.Parse(await File.ReadAllTextAsync(committedPath, ct));
        var regenerated = Normalize(committed.RootElement, indented: true);

        regenerated.Should().Contain("\n", "the indented form spans many lines");
        regenerated.Should().NotContain("\r", "the regenerated document must use LF line endings only, on every OS");
    }

    private static bool HasBearerRequirement(JsonElement operation)
    {
        if (!operation.TryGetProperty("security", out var security) || security.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var requirement in security.EnumerateArray())
        {
            if (requirement.ValueKind == JsonValueKind.Object && requirement.TryGetProperty("bearer", out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Sorts every JSON object's properties by name (recursively) and writes the result with no
    /// insignificant whitespace (or, indented, with LF line breaks on every OS — M12.8). Array element order is
    /// left exactly as given — see the type doc comment for why that is correct here.</summary>
    private static string Normalize(JsonElement element, bool indented = false)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented, NewLine = "\n" }))
        {
            WriteSorted(writer, element);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteSorted(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteSorted(writer, property.Value);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteSorted(writer, item);
                }

                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    /// <summary>Same walk-up-to-<c>psps.sln</c> approach as <see cref="Psps.Server.Tests.VersionTests"/>'s
    /// <c>RepoRoot</c>, so this test finds the real checkout's <c>docs/openapi/v1.json</c> regardless of the
    /// test runner's working directory.</summary>
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "psps.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not find psps.sln above " + AppContext.BaseDirectory);
    }
}
