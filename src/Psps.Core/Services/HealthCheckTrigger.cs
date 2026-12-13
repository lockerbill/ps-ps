using System.Threading.Channels;

namespace Psps.Core.Services;

/// <summary>In-process signal for an out-of-band health check (contracts.md "Health checks": "on demand
/// … after any upload-path failure via an in-process <c>Channel&lt;string partitionId&gt;</c>"). Lives in
/// Core (not the hosted health service) so <see cref="UploadService"/> can request a check straight from the
/// upload path without depending on ASP.NET Core; the server's <c>HealthCheckService</c> is the one reader,
/// registered as a singleton alongside this type.</summary>
public sealed class HealthCheckTrigger
{
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
    {
        SingleReader = true,
    });

    /// <summary>Requests an out-of-band check for this partition id. Never blocks and never throws (the
    /// channel is unbounded) — safe to call from a failure path that must not itself fail.</summary>
    public void Request(string partitionId) => _channel.Writer.TryWrite(partitionId);

    /// <summary>The one reader's loop: every requested partition id, in order, until <paramref name="ct"/>
    /// is cancelled.</summary>
    public IAsyncEnumerable<string> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);

    /// <summary>Non-blocking read of the next requested partition id, or false if none is queued. Exists for
    /// tests that assert what a failure path did or did not enqueue without standing up the hosted reader
    /// loop; production code always reads through <see cref="ReadAllAsync"/> instead.</summary>
    public bool TryRead(out string? partitionId) => _channel.Reader.TryRead(out partitionId);
}
