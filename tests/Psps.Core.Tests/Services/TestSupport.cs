using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Core.Tests.Services;

internal static class TestSupport
{
    public static Task<PutOutcome> UploadAsync(
        ServiceTestHarness harness,
        string virtualPath,
        byte[] content,
        string? partitionOverride = null,
        bool failIfExists = false,
        string? expectedSha256 = null,
        string? contentType = null,
        DateTimeOffset? mtime = null,
        string? expectedMd5 = null)
    {
        var request = new PutRequest(
            VirtualPath.Parse(virtualPath),
            new MemoryStream(content),
            content.Length,
            contentType,
            mtime,
            expectedSha256,
            partitionOverride,
            failIfExists,
            UserMeta: null,
            expectedMd5);

        return harness.Upload.PutAsync(request, TestContext.Current.CancellationToken);
    }
}
