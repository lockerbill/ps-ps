using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Psps.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps share create|list|revoke</c> (task-4-brief.md; FS §10, §17), driven in process through
/// <c>Program.RunAsync</c> against a real server.</summary>
public sealed class ShareCommandsTests : IAsyncLifetime
{
    private const string PublicUrl = "https://files.example";

    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o => o.ExtraConfig["Server:PublicUrl"] = PublicUrl);
        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task UploadAsync(string path, int seed)
    {
        var payload = TestData.RandomBytes(64, seed: seed);
        using var client = _factory.CreateClient();
        using var response = await client.PutContentAsync(path, payload, ct: Ct);
        response.IsSuccessStatusCode.Should().BeTrue();
    }

    [Fact]
    public async Task Create_prints_the_url_then_the_default_seven_day_expiry()
    {
        await UploadAsync("/vol/a.txt", seed: 801);

        var run = await _cli.RunAsync(Ct, "share", "create", "ps:/vol/a.txt");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        var lines = Lines(run.Out);
        lines[0].Should().StartWith(PublicUrl + "/s/");
        var token = lines[0][(PublicUrl.Length + "/s/".Length)..];
        Regex.IsMatch(token, "^[A-Za-z0-9_-]{43}$").Should().BeTrue($"'{token}' should be a 43-character base64url token");

        var expiresAt = ParseExpiresLine(lines[1]);
        expiresAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(7), TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task Create_expires_accepts_the_hour_shorthand()
    {
        await UploadAsync("/vol/b.txt", seed: 802);

        var run = await _cli.RunAsync(Ct, "share", "create", "ps:/vol/b.txt", "--expires", "12h");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        ParseExpiresLine(Lines(run.Out)[1]).Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(12), TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task Create_expires_accepts_an_iso8601_duration()
    {
        await UploadAsync("/vol/c.txt", seed: 803);

        var run = await _cli.RunAsync(Ct, "share", "create", "ps:/vol/c.txt", "--expires", "PT30M");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        ParseExpiresLine(Lines(run.Out)[1]).Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(30), TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task Create_expires_at_uses_that_exact_instant()
    {
        await UploadAsync("/vol/d.txt", seed: 804);

        var run = await _cli.RunAsync(Ct, "share", "create", "ps:/vol/d.txt", "--expires-at", "2030-01-01T00:00:00Z");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        ParseExpiresLine(Lines(run.Out)[1])
            .Should().BeCloseTo(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), TimeSpan.FromMinutes(1));
    }

    /// <summary>A duration the shorthand MATCHES but no <c>TimeSpan</c> can hold is still the user mistyping
    /// a duration, so it is exit 2 with the usage message — not exit 1 carrying a raw .NET overflow. The
    /// guard has to wrap the shorthand branch too, which is the whole of this fact.</summary>
    [Theory]
    [InlineData("99999999999d")]  // overflows int.Parse
    [InlineData("2000000000d")]   // parses as an int, then overflows TimeSpan
    [InlineData("2000000000h")]
    [InlineData("P99999999999D")] // the ISO-8601 branch, which was already guarded
    [InlineData("not-a-duration")]
    public async Task Create_rejects_an_unusable_expires_as_a_usage_error(string expires)
    {
        // No upload: --expires is parsed before the request is built, so the path never has to exist.
        var run = await _cli.RunAsync(Ct, "share", "create", "ps:/vol/overflow.txt", "--expires", expires);

        run.Exit.Should().Be(ExitCodes.Usage, run.Err);
        run.Err.Should().Contain("is not a valid duration");
    }

    [Fact]
    public async Task Create_rejects_expires_and_expires_at_together()
    {
        await UploadAsync("/vol/e.txt", seed: 805);

        var run = await _cli.RunAsync(Ct, "share", "create", "ps:/vol/e.txt", "--expires", "1d", "--expires-at", "2030-01-01T00:00:00Z");

        run.Exit.Should().Be(ExitCodes.Usage);
        run.Err.Should().Contain("--expires");
        run.Err.Should().Contain("--expires-at");
    }

    /// <summary>Pins the one sanctioned exposure (the URL, which carries the token) against the secret that
    /// must never leak: the password never appears in either stream.</summary>
    [Fact]
    public async Task Create_reports_max_downloads_and_password_protected_without_ever_printing_the_password()
    {
        await UploadAsync("/vol/f.txt", seed: 806);

        var run = await _cli.RunAsync(Ct, "share", "create", "ps:/vol/f.txt", "--max-downloads", "3", "--password", "s3cret");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("max downloads 3");
        run.Out.Should().Contain("password protected");
        run.Out.Should().NotContain("s3cret");
        run.Err.Should().NotContain("s3cret");
    }

    [Fact]
    public async Task Create_json_prints_the_created_share_model()
    {
        await UploadAsync("/vol/g.txt", seed: 807);

        var run = await _cli.RunAsync(Ct, "--json", "share", "create", "ps:/vol/g.txt");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        var json = JsonDocument.Parse(run.Out).RootElement;
        json.GetProperty("id").GetString().Should().StartWith("sh_");
        json.GetProperty("url").GetString().Should().StartWith(PublicUrl + "/s/");
        json.GetProperty("path").GetString().Should().Be("/vol/g.txt");
    }

    /// <summary>The server answers a folder with 400 <c>Validation</c> ("only files can be shared" — Task 2's
    /// contract). <see cref="ExitCodes.From"/> maps every <c>Validation</c> code to
    /// <see cref="ExitCodes.Usage"/> (2) already — see <c>TrashCommandsTests.Trash_purge_rejects_a_window_that_is_not_a_duration</c>
    /// for the same mapping on another command's server-side validation error — so this command is not special-cased.</summary>
    [Fact]
    public async Task Create_over_a_folder_surfaces_the_servers_validation_message()
    {
        var mkdir = await _cli.RunAsync(Ct, "mkdir", "ps:/vol/cli-share-folder");
        mkdir.Exit.Should().Be(ExitCodes.Ok, mkdir.Err);

        var run = await _cli.RunAsync(Ct, "share", "create", "ps:/vol/cli-share-folder");

        run.Exit.Should().Be(ExitCodes.Usage);
        run.Err.Should().Contain("only files can be shared");
    }

    [Fact]
    public async Task Create_over_an_unknown_path_exits_not_found()
    {
        var run = await _cli.RunAsync(Ct, "share", "create", "ps:/vol/does-not-exist.bin");

        run.Exit.Should().Be(ExitCodes.NotFound);
    }

    [Fact]
    public async Task List_prints_a_header_and_a_row_per_share()
    {
        await UploadAsync("/vol/h.txt", seed: 808);
        var created = await _cli.RunAsync(Ct, "--json", "share", "create", "ps:/vol/h.txt", "--max-downloads", "3");
        created.Exit.Should().Be(ExitCodes.Ok, created.Err);
        var id = JsonDocument.Parse(created.Out).RootElement.GetProperty("id").GetString()!;

        var run = await _cli.RunAsync(Ct, "share", "list");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("ID");
        run.Out.Should().Contain("STATE");
        run.Out.Should().Contain(id);
        run.Out.Should().Contain("active");
        run.Out.Should().Contain("/vol/h.txt");
        run.Out.Should().Contain("0/3");

        // A share id is "sh_" + a 26-character ULID = 29 characters, so an ID column narrower than that
        // pushes every row's remaining columns out of line with the header.
        var lines = Lines(run.Out);
        var row = lines.Single(l => l.StartsWith(id, StringComparison.Ordinal));
        id.Length.Should().Be(29);
        row.IndexOf("active", StringComparison.Ordinal)
            .Should().Be(lines[0].IndexOf("STATE", StringComparison.Ordinal), "the STATE column has to line up with its header");
    }

    [Fact]
    public async Task List_never_prints_a_token_or_a_url()
    {
        await UploadAsync("/vol/h2.txt", seed: 8085);
        (await _cli.RunAsync(Ct, "share", "create", "ps:/vol/h2.txt")).Exit.Should().Be(ExitCodes.Ok);

        var run = await _cli.RunAsync(Ct, "share", "list");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().NotContain(PublicUrl);
        run.Out.Should().NotContain("/s/");
    }

    [Fact]
    public async Task List_json_is_the_raw_page()
    {
        await UploadAsync("/vol/i.txt", seed: 809);
        (await _cli.RunAsync(Ct, "share", "create", "ps:/vol/i.txt")).Exit.Should().Be(ExitCodes.Ok);

        var run = await _cli.RunAsync(Ct, "--json", "share", "list");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        var items = JsonDocument.Parse(run.Out).RootElement.GetProperty("items");
        items.GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Revoke_prints_revoked_and_list_then_shows_it_revoked()
    {
        await UploadAsync("/vol/j.txt", seed: 810);
        var created = await _cli.RunAsync(Ct, "--json", "share", "create", "ps:/vol/j.txt");
        var id = JsonDocument.Parse(created.Out).RootElement.GetProperty("id").GetString()!;

        var run = await _cli.RunAsync(Ct, "share", "revoke", id);

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain($"revoked {id}");

        var listed = await _cli.RunAsync(Ct, "--json", "share", "list");
        var items = JsonDocument.Parse(listed.Out).RootElement.GetProperty("items").EnumerateArray();
        items.Single(i => i.GetProperty("id").GetString() == id).GetProperty("state").GetString().Should().Be("revoked");
    }

    [Fact]
    public async Task Revoke_of_an_unknown_id_exits_not_found()
    {
        var run = await _cli.RunAsync(Ct, "share", "revoke", "sh_01J9X4M2K7Q8R3T5V6W7Y8Z9AB");

        run.Exit.Should().Be(ExitCodes.NotFound);
    }

    private static string[] Lines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r'))
            .ToArray();

    private static DateTimeOffset ParseExpiresLine(string line)
    {
        line.Should().StartWith("expires ").And.EndWith(" UTC");
        var text = line["expires ".Length..^" UTC".Length];
        return DateTimeOffset.ParseExact(text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }
}
