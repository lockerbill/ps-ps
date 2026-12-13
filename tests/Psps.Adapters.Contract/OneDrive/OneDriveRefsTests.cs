using FluentAssertions;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>The onedrive <see cref="ProviderRef"/> shape (DS §7.4): a Graph item id, which survives a move
/// and a rename, never a path.</summary>
public sealed class OneDriveRefsTests
{
    [Fact]
    public void A_ref_round_trips()
    {
        var @ref = OneDriveRefs.ToRef("01ABCDEF!123");

        @ref.Json.Should().Be("{\"id\":\"01ABCDEF!123\"}");
        OneDriveRefs.FromRef(@ref).Should().Be("01ABCDEF!123");
    }

    [Fact]
    public void An_empty_id_is_refused_before_it_becomes_a_ref()
    {
        var act = () => OneDriveRefs.ToRef("");

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("{\"key\":\"some/object\"}")]   // an S3 ref
    [InlineData("{\"id\":\"\"}")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("not json at all")]
    public void A_foreign_or_broken_ref_is_refused(string json)
    {
        var act = () => OneDriveRefs.FromRef(new ProviderRef(json));

        act.Should().Throw<StorageException>().Which.Message.Should().Contain("invalid provider ref");
    }
}
