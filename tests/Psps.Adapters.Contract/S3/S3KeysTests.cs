using FluentAssertions;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.S3;

/// <summary>Key ⇄ path mapping and the provider-ref codec — pure, no bucket.</summary>
public sealed class S3KeysTests
{
    private const string RootPrefix = "ps-ps/";

    [Fact]
    public void ToKey_prefixes_the_root()
    {
        S3Keys.ToKey(RootPrefix, ProviderPath.Parse("a/b.txt")).Should().Be("ps-ps/a/b.txt");
    }

    [Fact]
    public void ToKey_of_the_root_is_the_prefix_itself()
    {
        S3Keys.ToKey(RootPrefix, ProviderPath.Root).Should().Be("ps-ps/");
    }

    [Theory]
    [InlineData("a/b.txt")]
    [InlineData("file.txt")]
    [InlineData("deep/nested/folder/file.txt")]
    [InlineData("café.txt")]
    public void ToPath_round_trips_ToKey(string path)
    {
        var parsed = ProviderPath.Parse(path);

        S3Keys.ToPath(RootPrefix, S3Keys.ToKey(RootPrefix, parsed)).Should().Be(parsed);
    }

    [Fact]
    public void ToPath_trims_a_folder_marker_slash()
    {
        S3Keys.ToPath(RootPrefix, "ps-ps/a/b/").Should().Be(ProviderPath.Parse("a/b"));
    }

    [Fact]
    public void ProviderRef_is_the_documented_json_shape_and_round_trips()
    {
        var @ref = S3Keys.ToRef("ps-ps/a/b.txt");

        @ref.Json.Should().Be("{\"key\":\"ps-ps/a/b.txt\"}");
        S3Keys.FromRef(@ref).Should().Be("ps-ps/a/b.txt");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    public void FromRef_rejects_a_corrupt_ref(string json)
    {
        var act = () => S3Keys.FromRef(new ProviderRef(json));

        act.Should().Throw<StorageException>();
    }
}
