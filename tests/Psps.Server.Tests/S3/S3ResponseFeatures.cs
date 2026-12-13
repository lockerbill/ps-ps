using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Psps.Server.Tests.S3;

/// <summary>A response that reports itself as already started, which <see cref="DefaultHttpContext"/> has no
/// way to express on its own. It is the one condition under which an S3 failure cannot be written to the
/// client at all, so it has to be reachable from a test.</summary>
internal sealed class StartedResponseFeature : IHttpResponseFeature
{
    public MemoryStream Written { get; } = new();

    public int StatusCode { get; set; } = 200;

    public string? ReasonPhrase { get; set; }

    public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

    public Stream Body
    {
        get => Written;
        set => throw new NotSupportedException();
    }

    public bool HasStarted => true;

    public void OnStarting(Func<object, Task> callback, object state)
    {
    }

    public void OnCompleted(Func<object, Task> callback, object state)
    {
    }
}

/// <summary>Records whether <c>HttpContext.Abort()</c> was called, and lets a test present a request that is
/// already aborted.</summary>
internal sealed class RecordingLifetimeFeature : IHttpRequestLifetimeFeature
{
    public bool Aborted { get; private set; }

    public CancellationToken RequestAborted { get; set; } = CancellationToken.None;

    public void Abort() => Aborted = true;
}
