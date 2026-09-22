using FluentAssertions;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>The dropbox <see cref="ProviderRef"/> shape (DS §7.5): a Dropbox file id (<c>id:…</c>), which
/// survives a move and a rename and which every path-taking endpoint accepts in place of a path.</summary>
public sealed class DropboxRefsTests
{
    [Fact]
    public void A_ref_round_trips()
    {
        var @ref = DropboxRefs.ToRef("id:AAA");

        @ref.Json.Should().Be("{\"id\":\"id:AAA\"}");
        DropboxRefs.FromRef(@ref).Should().Be("id:AAA");
    }

    [Fact]
    public void An_empty_id_is_refused_before_it_becomes_a_ref()
    {
        var act = () => DropboxRefs.ToRef("");

        act.Should().Throw<ArgumentException>();
    }

    /// <summary>A ref whose id is not an <c>id:</c> string is somebody else's — and it matters here more
    /// than elsewhere, because Dropbox reads the same argument as a PATH when it starts with <c>/</c>. A
    /// tampered ref must never turn into an address the adapter did not choose.</summary>
    [Theory]
    [InlineData("{\"key\":\"some/object\"}")]      // an S3 ref
    [InlineData("{\"id\":\"01ABCDEF!123\"}")]       // a OneDrive ref
    [InlineData("{\"id\":\"/ps-ps/a.txt\"}")]       // a path dressed up as an id
    [InlineData("{\"id\":\"id:\"}")]
    [InlineData("{\"id\":\"\"}")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("not json at all")]
    public void A_foreign_or_broken_ref_is_refused(string json)
    {
        var act = () => DropboxRefs.FromRef(new ProviderRef(json));

        act.Should().Throw<StorageException>().Which.Message.Should().Contain("invalid provider ref");
    }
}
