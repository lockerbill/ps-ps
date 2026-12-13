using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>Dropbox path spelling (DS §7.5): the account root is <c>""</c>, everything else is
/// <c>/</c>-rooted, and the partition's own root is the first segment of everything it owns. Also the
/// <c>Dropbox-API-Arg</c> header, whose JSON must be pure ASCII.</summary>
public sealed class DropboxPathsTests
{
    [Fact]
    public void The_account_root_is_the_empty_string()
    {
        DropboxPaths.ToApiPath(ProviderPath.Root).Should().Be("");
    }

    [Fact]
    public void A_path_is_rooted_with_a_slash()
    {
        DropboxPaths.ToApiPath(ProviderPath.Parse("ps-ps/a/b")).Should().Be("/ps-ps/a/b");
    }

    [Fact]
    public void A_partition_path_goes_under_the_partition_root()
    {
        DropboxPaths.ToApiPath("ps-ps", ProviderPath.Parse("a/b")).Should().Be("/ps-ps/a/b");
        DropboxPaths.ToApiPath("ps-ps", ProviderPath.Root).Should().Be("/ps-ps");
        DropboxPaths.ToApiPath("team/ps-ps", ProviderPath.Parse("a")).Should().Be("/team/ps-ps/a");
    }

    /// <summary>Dropbox refuses a name ending in a space or a period — it would not survive a sync to
    /// Windows — so the adapter refuses it first, with a message naming the RULE rather than the name.</summary>
    [Theory]
    [InlineData("a/b ")]
    [InlineData("a/b.")]
    [InlineData("a./b")]
    [InlineData("trailing space /b")]
    [InlineData(".")]
    public void A_name_ending_in_a_space_or_a_period_is_refused(string path)
    {
        var act = () => DropboxPaths.ToApiPath("ps-ps", new ProviderPath(path));

        var thrown = act.Should().Throw<StorageException>().Which;
        thrown.Message.Should().Contain("space or a period");
        thrown.Provider.Should().Be("dropbox");
    }

    [Theory]
    [InlineData("a/.hidden")]
    [InlineData("a/b.txt")]
    [InlineData("a/ leading space")]
    public void A_name_that_merely_contains_a_space_or_a_period_is_fine(string path)
    {
        DropboxPaths.ToApiPath("ps-ps", ProviderPath.Parse(path)).Should().Be("/ps-ps/" + path);
    }

    [Theory]
    [InlineData("/ps-ps/a/b.txt", "a/b.txt")]
    [InlineData("/ps-ps/Docs/Report.TXT", "Docs/Report.TXT")]
    [InlineData("/ps-ps", "")]
    public void A_path_display_round_trips_back_to_a_provider_path(string display, string expected)
    {
        var path = DropboxPaths.FromApiPath("ps-ps", display);

        path.Value.Should().Be(expected);
        if (!path.IsRoot)
        {
            DropboxPaths.ToApiPath("ps-ps", path).Should().Be(display);
        }
    }

    /// <summary>Only the LAST component of <c>path_display</c> is promised the stored casing; the root may
    /// come back spelled differently, so it is stripped by segment count, not by string equality.</summary>
    [Fact]
    public void The_root_is_stripped_whatever_case_dropbox_spells_it_in()
    {
        DropboxPaths.FromApiPath("ps-ps", "/PS-PS/a/b.txt").Value.Should().Be("a/b.txt");
    }

    [Fact]
    public void A_path_display_decomposed_by_a_mac_is_normalised_to_nfc()
    {
        var decomposed = "/ps-ps/Café.txt";

        DropboxPaths.FromApiPath("ps-ps", decomposed).Value.Should().Be("Café.txt");
    }

    [Theory]
    [InlineData("/ps-ps/../other/a.txt")]
    [InlineData("/ps-ps/./a.txt")]
    [InlineData("/ps-ps/a/..")]
    public void A_path_with_a_dot_segment_is_refused(string apiPath)
    {
        var act = () => DropboxPaths.FromApiPath("ps-ps", apiPath);

        act.Should().Throw<StorageException>();
    }

    [Fact]
    public void A_path_display_outside_the_partition_root_is_refused()
    {
        var act = () => DropboxPaths.FromApiPath("ps-ps", "/elsewhere/a.txt");

        act.Should().Throw<StorageException>();
    }

    // ---- Dropbox-API-Arg ---------------------------------------------------

    /// <summary>Dropbox rejects raw UTF-8 in a header, so every character outside printable ASCII goes out
    /// as <c>\uXXXX</c> — and the JSON still parses back to exactly the path that was meant.</summary>
    [Fact]
    public void The_arg_header_escapes_non_ascii_and_survives_the_round_trip()
    {
        var path = "/ps-ps/Müller \"quoted\" \U0001F600.txt";

        var header = DropboxClient.ArgHeader(new JsonObject { ["path"] = path });

        header.Should().ContainEquivalentOf(@"\u00fc", "a JSON escape is case-insensitive");
        header.Should().ContainEquivalentOf(@"\ud83d\ude00", "a character beyond the BMP is a surrogate pair");
        header.All(c => c >= 0x20 && c < 0x7F).Should().BeTrue("the header must be pure printable ASCII");

        using var parsed = JsonDocument.Parse(header);
        parsed.RootElement.GetProperty("path").GetString().Should().Be(path);
    }

    [Fact]
    public void The_arg_header_escapes_del_and_control_characters_too()
    {
        var header = DropboxClient.ArgHeader(new JsonObject { ["path"] = "/a\u007fb\tc" });

        header.Should().ContainEquivalentOf(@"\u007f");
        header.All(c => c >= 0x20 && c < 0x7F).Should().BeTrue();

        using var parsed = JsonDocument.Parse(header);
        parsed.RootElement.GetProperty("path").GetString().Should().Be("/a\u007fb\tc");
    }
}
