using System.Text.Json;
using FluentAssertions;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Core.Tests.Services;

/// <summary>The S3 <c>x-amz-meta-*</c> set rides all the way from <see cref="PutRequest"/> to
/// <c>nodes.user_meta_json</c> (FS §14.3). Only the S3 surface sends one; REST passes null, and null must
/// leave whatever is already on the node alone.</summary>
public sealed class UploadServiceUserMetaTests
{
    [Fact]
    public async Task PutAsync_stores_the_user_meta_on_the_node()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var outcome = await PutAsync(
            harness,
            "/vol/meta.txt",
            "hello"u8.ToArray(),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "1" });

        outcome.Node.Node.UserMetaJson.Should().Be("""{"a":"1"}""");
    }

    [Fact]
    public async Task PutAsync_with_no_user_meta_leaves_the_column_null()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var outcome = await PutAsync(harness, "/vol/plain.txt", "hello"u8.ToArray(), userMeta: null);

        outcome.Node.Node.UserMetaJson.Should().BeNull();
    }

    /// <summary>An overwrite carrying its own metadata replaces the previous set outright — S3 has no way to
    /// merge two metadata sets, so a <c>PutObject</c> is always the whole answer for the key.</summary>
    [Fact]
    public async Task An_overwrite_replaces_the_previous_user_meta()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        await PutAsync(
            harness,
            "/vol/over.txt",
            "one"u8.ToArray(),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["first"] = "1" });

        var second = await PutAsync(
            harness,
            "/vol/over.txt",
            "two"u8.ToArray(),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["second"] = "2" });

        second.Node.Node.UserMetaJson.Should().Be("""{"second":"2"}""");
    }

    /// <summary>Index-only: <see cref="NamespaceService.UpdateMetaAsync"/> is what a <c>CopyObject</c> with
    /// <c>x-amz-metadata-directive: REPLACE</c> runs, and it must not touch the bytes at the provider.</summary>
    [Fact]
    public async Task UpdateMetaAsync_replaces_the_content_type_mtime_and_user_meta_without_touching_the_object()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        await PutAsync(
            harness,
            "/vol/replace.txt",
            "bytes"u8.ToArray(),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["old"] = "1" });

        var before = adapter.Calls.Count;
        var mtime = new DateTimeOffset(2023, 11, 14, 22, 13, 20, TimeSpan.Zero);

        var updated = await harness.Namespace.UpdateMetaAsync(
            VirtualPath.Parse("/vol/replace.txt"),
            new NodeMeta("image/jpeg", mtime, new Dictionary<string, string>(StringComparer.Ordinal) { ["new"] = "2" }),
            TestContext.Current.CancellationToken);

        updated.Node.ContentType.Should().Be("image/jpeg");
        updated.Node.Mtime.Should().Be(mtime);
        JsonSerializer.Deserialize<Dictionary<string, string>>(updated.Node.UserMetaJson!)
            .Should().ContainKey("new").And.NotContainKey("old");
        adapter.Calls.Count.Should().Be(before);
    }

    /// <summary>A null field means "leave it alone", which is what a <c>COPY</c> directive needs when it
    /// only wants the mtime refreshed.</summary>
    [Fact]
    public async Task UpdateMetaAsync_leaves_a_null_field_alone()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        await PutAsync(
            harness,
            "/vol/keep.txt",
            "bytes"u8.ToArray(),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["keep"] = "yes" },
            contentType: "text/plain");

        var updated = await harness.Namespace.UpdateMetaAsync(
            VirtualPath.Parse("/vol/keep.txt"),
            new NodeMeta(null, null, null),
            TestContext.Current.CancellationToken);

        updated.Node.ContentType.Should().Be("text/plain");
        updated.Node.UserMetaJson.Should().Be("""{"keep":"yes"}""");
    }

    [Fact]
    public async Task UpdateMetaAsync_on_a_missing_path_is_NotFound()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var act = () => harness.Namespace.UpdateMetaAsync(
            VirtualPath.Parse("/vol/absent.txt"),
            new NodeMeta("text/plain", null, null),
            TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    private static Task<PutOutcome> PutAsync(
        ServiceTestHarness harness,
        string path,
        byte[] content,
        IReadOnlyDictionary<string, string>? userMeta,
        string? contentType = null)
    {
        var request = new PutRequest(
            VirtualPath.Parse(path),
            new MemoryStream(content),
            content.Length,
            contentType,
            Mtime: null,
            ExpectedSha256: null,
            PartitionOverride: null,
            FailIfExists: false,
            UserMeta: userMeta);

        return harness.Upload.PutAsync(request, TestContext.Current.CancellationToken);
    }
}
