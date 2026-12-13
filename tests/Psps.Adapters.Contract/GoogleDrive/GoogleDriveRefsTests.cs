using FluentAssertions;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>The gdrive <see cref="ProviderRef"/> shape <c>{"id":"…"}</c> (DS §7.3). A ref is written to the
/// index and read back by whatever version of ps-ps runs next, so the JSON is part of the contract — and a
/// ref belonging to another provider has to be refused rather than silently misread.</summary>
public sealed class GoogleDriveRefsTests
{
    [Theory]
    [InlineData("1AbCdEfGhIjKlMnOp")]
    [InlineData("0B9-x_yZ")]
    [InlineData("root")]
    public void A_ref_round_trips(string fileId)
    {
        var @ref = GoogleDriveRefs.ToRef(fileId);

        GoogleDriveRefs.FromRef(@ref).Should().Be(fileId);
    }

    [Fact]
    public void A_ref_is_the_documented_json()
    {
        GoogleDriveRefs.ToRef("1AbC").Json.Should().Be("{\"id\":\"1AbC\"}");
    }

    [Theory]
    // An s3 ref: valid JSON, wrong provider.
    [InlineData("{\"key\":\"ps-ps/a/b.txt\"}")]
    // A localfs ref: valid JSON, wrong provider.
    [InlineData("{\"path\":\"a/b.txt\"}")]
    [InlineData("{\"id\":\"\"}")]
    [InlineData("{\"id\":null}")]
    [InlineData("null")]
    [InlineData("not json at all")]
    [InlineData("")]
    public void A_foreign_or_broken_ref_throws(string json)
    {
        var act = () => GoogleDriveRefs.FromRef(new ProviderRef(json));

        var thrown = act.Should().Throw<StorageException>().Which;
        thrown.Provider.Should().Be("gdrive");
        thrown.Message.Should().Contain("invalid provider ref");
    }

    [Fact]
    public void An_empty_file_id_cannot_be_turned_into_a_ref()
    {
        var act = () => GoogleDriveRefs.ToRef("");

        act.Should().Throw<ArgumentException>();
    }
}
