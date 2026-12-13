using Microsoft.Extensions.DependencyInjection;

namespace Psps.Server.Tests;

/// <summary>Options for <see cref="PspsFactory.CreateAsync"/>.</summary>
public sealed class PspsFactoryOptions
{
    /// <summary>False (default): run the server in-process on <see cref="Microsoft.AspNetCore.TestHost.TestServer"/>.
    /// True: bind a real Kestrel listener on <c>http://127.0.0.1:0</c> — used by tests that need a real socket
    /// (e.g. the M1 perf test).</summary>
    public bool UseKestrel { get; set; }

    /// <summary>Only meaningful with <see cref="UseKestrel"/>. False (default): Kestrel binds
    /// <c>http://127.0.0.1:0</c>, reachable from this process only. True: it binds
    /// <c>http://0.0.0.0:0</c>, so a Docker container can reach the server through
    /// <c>host.docker.internal</c> (`Psps.S3Conformance`). <see cref="PspsFactory.BaseAddress"/> still
    /// reports <c>http://127.0.0.1:&lt;port&gt;/</c> either way; <see cref="PspsFactory.PublicPort"/> gives
    /// the port to build any other authority from.</summary>
    public bool ListenAllInterfaces { get; set; }

    /// <summary>Caps the default partition's reported capacity (localfs config field <c>capacityBytes</c>).
    /// Only applies when <see cref="CreateDefaultPartition"/> is true.</summary>
    public long? PartitionCapacityBytes { get; set; }

    /// <summary>Creates a LocalFs partition named <c>local-1</c>, backed by a fresh temp directory, during
    /// <see cref="PspsFactory.CreateAsync"/>.</summary>
    public bool CreateDefaultPartition { get; set; } = true;

    /// <summary><c>Server:AllowInsecure</c> (FS §12.4). Defaults to true because a TestServer request carries
    /// no remote IP and <c>InsecureTransportMiddleware</c> otherwise fails closed on every request; set to
    /// false only to exercise that guard itself.</summary>
    public bool AllowInsecure { get; set; } = true;

    /// <summary>Registers <c>Psps.Adapters.Contract.Fakes.FaultyLocalFsAdapterFactory</c> (provider kind
    /// <c>localfs-faulty</c>) alongside the real one, so a test can create a partition whose provider calls
    /// fail on demand via <c>FaultyAdapterControl.For(name)</c>.</summary>
    public bool RegisterFaultyLocalFs { get; set; }

    /// <summary>Runs on the host's <see cref="IServiceCollection"/> just before <c>Build()</c>, so a test can
    /// register services of its own — an <c>IJobHandler</c> for a test-only job kind, for instance.</summary>
    public Action<IServiceCollection>? ConfigureServices { get; set; }

    /// <summary>Extra configuration entries layered on top of the above via an in-memory source (same
    /// mechanism <c>PspsServer.BuildApp</c>'s <c>configure</c> callback uses) — highest precedence.</summary>
    public Dictionary<string, string?> ExtraConfig { get; set; } = [];

    /// <summary>Starts the server over an EXISTING data directory instead of a fresh temp one — what a
    /// restore test needs, where the index was put there by something other than this factory. The directory
    /// is still deleted on dispose.
    ///
    /// <para>The bootstrap admin key only applies to an index with no keys in it, so a factory over a
    /// restored index authenticates with the token that index already holds:
    /// <c>PspsFactory.CreateClient(thatToken)</c>.</para></summary>
    public string? DataDir { get; set; }

    /// <summary><c>PSPS_RESTORE_FROM</c> (FS §11, §18): the snapshot file the server installs as its index on
    /// start. Set as a real process environment variable — <c>StartupInitializer</c> reads it off the
    /// environment, not from <c>IConfiguration</c> — under the same gate as the bootstrap admin key.</summary>
    public string? RestoreFrom { get; set; }

    /// <summary><c>PSPS_SEED_PARTITIONS</c> (FS §18, M11.5): the JSON array of partitions the server creates
    /// on start. Environment-only like <see cref="RestoreFrom"/>, so it is set and restored under the same
    /// gate — and set again on every <see cref="PspsFactory.RestartAsync"/>, which is what a Compose restart
    /// does. The options object is read at each start, so a test that keeps a reference to it can change the
    /// seed between restarts.</summary>
    public string? SeedPartitionsJson { get; set; }

    /// <summary>The log capture <see cref="PspsFactory.Logs"/> uses. Null (default): the factory makes its
    /// own. Supplied by a test whose host is EXPECTED to fail to start — <see cref="PspsFactory.CreateAsync"/>
    /// then throws and never hands back a factory to read the logs from.</summary>
    public Support.CapturingLogSink? LogSink { get; set; }
}
