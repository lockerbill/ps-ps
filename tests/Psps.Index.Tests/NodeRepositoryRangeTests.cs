using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

/// <summary>Covers <see cref="INodeRepository.ListLiveByPathRangeAsync"/>, the query behind
/// `ListObjects`/`ListObjectsV2`. Builds its own provider instead of using <see cref="SqliteFixture"/> so
/// EF's `Database.Command` log can be captured: that the range really is translated to a half-open
/// `path >= @p AND path &lt; @q` comparison (SQLite BINARY collation), and not evaluated on the client, is
/// part of the contract (DS §4).</summary>
public sealed class NodeRepositoryRangeTests : IAsyncLifetime
{
    private readonly CapturingLoggerProvider _sql = new();
    private readonly string _dataDir =
        Path.Combine(Path.GetTempPath(), "psps-index-tests", Guid.NewGuid().ToString("N"));

    private ServiceProvider? _services;

    private ServiceProvider Services => _services ?? throw new InvalidOperationException("Not initialized.");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_dataDir);

        var collection = new ServiceCollection();
        collection.AddPspsIndex(_dataDir);
        collection.AddLogging(b => b.AddProvider(_sql).SetMinimumLevel(LogLevel.Information));
        _services = collection.BuildServiceProvider();

        await IndexInitializer.MigrateAsync(_services, CancellationToken.None).ConfigureAwait(false);
        await SeedAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync().ConfigureAwait(false);
        }

        // ClearPool, never ClearAllPools — see SqliteFixture.DisposeAsync: clearing every pool in the process
        // can deadlock the parallel test classes' own connections.
        using (var connection = new SqliteConnection(IndexServiceCollectionExtensions.BuildConnectionString(_dataDir)))
        {
            SqliteConnection.ClearPool(connection);
        }

        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Files_are_limited_to_the_half_open_range()
    {
        var repo = Services.GetRequiredService<INodeRepository>();

        var result = await repo.ListLiveByPathRangeAsync(
            NodeKind.File, "/b/c/", "/b/c0", 10, TestContext.Current.CancellationToken);

        // "/b/c0" is the exclusive upper bound, so the sibling file of that exact name is left out.
        result.Select(n => n.Path).Should().Equal("/b/c/d.txt");
    }

    [Fact]
    public async Task Files_are_ordered_by_byte_order_and_exclude_dead_rows()
    {
        var repo = Services.GetRequiredService<INodeRepository>();

        var result = await repo.ListLiveByPathRangeAsync(
            NodeKind.File, "/b/", "/b0", 50, TestContext.Current.CancellationToken);

        // BINARY collation: 'Z' (0x5A) before 'a' (0x61); the trashed row never appears.
        result.Select(n => n.Path).Should()
            .Equal("/b/Z.txt", "/b/a.txt", "/b/c/d.txt", "/b/c0", "/b/e.txt");
    }

    [Fact]
    public async Task The_range_is_translated_to_sql_and_not_evaluated_on_the_client()
    {
        var repo = Services.GetRequiredService<INodeRepository>();
        _sql.Messages.Clear();

        await repo.ListLiveByPathRangeAsync(
            NodeKind.File, "/b/c/", "/b/c0", 10, TestContext.Current.CancellationToken);

        var command = _sql.Messages.Last(m => m.Contains("FROM \"nodes\"", StringComparison.Ordinal));
        command.Should()
            .MatchRegex(@"""path"" >= @")
            .And.MatchRegex(@"""path"" < @")
            .And.Contain("ORDER BY")
            .And.Contain("LIMIT");
    }

    /// <summary>T6: the Folder kind is the one worth pinning. Its bounds and its ordering are on
    /// <c>path || '/'</c> — the folder's S3 marker key (DS §4) — and the plain-<c>path</c> bounds beside them
    /// exist only so <c>ix_nodes_path</c> stays a range seek. If the expression stopped being translated,
    /// every folder row would be ordered on the client and the listing would page wrongly.</summary>
    [Fact]
    public async Task The_folder_marker_key_ordering_is_translated_to_sql()
    {
        var repo = Services.GetRequiredService<INodeRepository>();
        _sql.Messages.Clear();

        await repo.ListLiveByPathRangeAsync(
            NodeKind.Folder, "/ord/", "/ord0", 10, TestContext.Current.CancellationToken);

        var command = _sql.Messages.Last(m => m.Contains("FROM \"nodes\"", StringComparison.Ordinal));

        // The marker-key expression, on both bounds and on the ordering.
        command.Should()
            .MatchRegex(@"""path"" \|\| '/' >= @")
            .And.MatchRegex(@"""path"" \|\| '/' < @")
            .And.MatchRegex(@"ORDER BY [^\r\n]*""path"" \|\| '/'")
            .And.Contain("LIMIT");

        // And the plain-path seek bounds beside them, which keep the index usable.
        command.Should()
            .MatchRegex(@"""path"" >= @")
            .And.MatchRegex(@"""path"" < @");
    }

    [Fact]
    public async Task Limit_is_honoured()
    {
        var repo = Services.GetRequiredService<INodeRepository>();

        var result = await repo.ListLiveByPathRangeAsync(
            NodeKind.File, "/b/", "/b0", 2, TestContext.Current.CancellationToken);

        result.Select(n => n.Path).Should().Equal("/b/Z.txt", "/b/a.txt");
    }

    [Fact]
    public async Task Folders_are_returned_without_the_volume_itself()
    {
        var repo = Services.GetRequiredService<INodeRepository>();

        var result = await repo.ListLiveByPathRangeAsync(
            NodeKind.Folder, "/b/", "/b0", 10, TestContext.Current.CancellationToken);

        result.Select(n => n.Path).Should().Equal("/b/c");
    }

    [Fact]
    public async Task Folders_are_ordered_by_their_marker_key_not_by_their_path()
    {
        var repo = Services.GetRequiredService<INodeRepository>();

        var result = await repo.ListLiveByPathRangeAsync(
            NodeKind.Folder, "/ord/", "/ord0", 10, TestContext.Current.CancellationToken);

        // S3 keys are "2025-x/" and "2025/"; '-' (0x2D) < '/' (0x2F), so the hyphenated sibling lists first
        // even though its path sorts second.
        result.Select(n => n.Path).Should().Equal("/ord/2025-x", "/ord/2025", "/ord/2025/sub");
    }

    [Fact]
    public async Task A_folder_whose_marker_key_falls_outside_the_range_is_excluded()
    {
        var repo = Services.GetRequiredService<INodeRepository>();

        // Key range ["2025.", "2025/"): the folder "/ord/2025" has key "2025/", which is the exclusive
        // upper bound, so it must not come back even though its raw path is below it.
        var result = await repo.ListLiveByPathRangeAsync(
            NodeKind.Folder, "/ord/2025.", "/ord/2025/", 10, TestContext.Current.CancellationToken);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unbounded_upper_end_runs_to_the_end_of_the_table()
    {
        var repo = Services.GetRequiredService<INodeRepository>();

        var result = await repo.ListLiveByPathRangeAsync(
            NodeKind.File, "/b/e.txt", toExclusive: null, 10, TestContext.Current.CancellationToken);

        result.Select(n => n.Path).Should().Equal("/b/e.txt", "/ord/2025/sub/f.txt");
    }

    private async Task SeedAsync()
    {
        using var scope = Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var ct = CancellationToken.None;

        var b = await AddAsync(repo, null, "b", "/b", NodeKind.Folder, ct);
        await AddAsync(repo, b, "Z.txt", "/b/Z.txt", NodeKind.File, ct);
        await AddAsync(repo, b, "a.txt", "/b/a.txt", NodeKind.File, ct);
        var c = await AddAsync(repo, b, "c", "/b/c", NodeKind.Folder, ct);
        await AddAsync(repo, c, "d.txt", "/b/c/d.txt", NodeKind.File, ct);
        await AddAsync(repo, b, "c0", "/b/c0", NodeKind.File, ct);
        await AddAsync(repo, b, "e.txt", "/b/e.txt", NodeKind.File, ct);
        await AddAsync(repo, b, "dead.txt", "/b/dead.txt", NodeKind.File, ct, NodeState.Trashed);

        var ord = await AddAsync(repo, null, "ord", "/ord", NodeKind.Folder, ct);
        var y = await AddAsync(repo, ord, "2025", "/ord/2025", NodeKind.Folder, ct);
        await AddAsync(repo, ord, "2025-x", "/ord/2025-x", NodeKind.Folder, ct);
        var sub = await AddAsync(repo, y, "sub", "/ord/2025/sub", NodeKind.Folder, ct);
        await AddAsync(repo, sub, "f.txt", "/ord/2025/sub/f.txt", NodeKind.File, ct);
    }

    private static async Task<string> AddAsync(
        INodeRepository repo,
        string? parentId,
        string name,
        string path,
        NodeKind kind,
        CancellationToken ct,
        NodeState state = NodeState.Live)
    {
        var node = new Node
        {
            Id = Id.New(Id.Node),
            ParentId = parentId,
            Name = name,
            Kind = kind,
            Path = path,
            State = state,
            Mtime = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        await repo.AddAsync(node, ct).ConfigureAwait(false);
        return node.Id;
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) =>
            string.Equals(categoryName, DbLoggerCategory.Database.Command.Name, StringComparison.Ordinal)
                ? new Capture(Messages)
                : NullLogger.Instance;

        public void Dispose()
        {
        }

        private sealed class Capture(ConcurrentQueue<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) => sink.Enqueue(formatter(state, exception));
        }
    }
}
