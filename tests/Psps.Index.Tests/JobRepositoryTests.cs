using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

public sealed class JobRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static Job NewJob(string kind, string status, DateTimeOffset createdAt, string? id = null) =>
        new()
        {
            Id = id ?? Id.New(Id.Job),
            Kind = kind,
            Status = status,
            ParamsJson = "{}",
            PartitionIdsJson = "[]",
            LockedPrefixesJson = "[]",
            CreatedAt = createdAt,
        };

    [Fact]
    public async Task AddAsync_then_GetByIdAsync_roundtrips_fields()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var job = NewJob("rescan", "queued", DateTimeOffset.UtcNow);
        job.ParamsJson = "{\"path\":\"/x\"}";
        job.PartitionIdsJson = "[\"p_1\"]";
        job.LockedPrefixesJson = "[\"/x\"]";
        await repo.AddAsync(job, CancellationToken.None);

        var fetched = await repo.GetByIdAsync(job.Id, CancellationToken.None);

        fetched.Should().NotBeNull();
        fetched!.Kind.Should().Be("rescan");
        fetched.Status.Should().Be("queued");
        fetched.ParamsJson.Should().Be("{\"path\":\"/x\"}");
        fetched.PartitionIdsJson.Should().Be("[\"p_1\"]");
        fetched.LockedPrefixesJson.Should().Be("[\"/x\"]");
        fetched.ProgressJson.Should().BeNull();
        fetched.CheckpointJson.Should().BeNull();
        fetched.Error.Should().BeNull();
        fetched.StartedAt.Should().BeNull();
        fetched.FinishedAt.Should().BeNull();
        fetched.CancelRequested.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateAsync_persists_status_progress_and_timestamps()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var job = NewJob("scrub", "queued", DateTimeOffset.UtcNow);
        await repo.AddAsync(job, CancellationToken.None);

        job.Status = "running";
        job.ProgressJson = "{\"done\":5}";
        job.CheckpointJson = "{\"cursor\":\"abc\"}";
        job.StartedAt = DateTimeOffset.UtcNow;
        job.CancelRequested = true;
        await repo.UpdateAsync(job, CancellationToken.None);

        var fetched = await repo.GetByIdAsync(job.Id, CancellationToken.None);

        fetched!.Status.Should().Be("running");
        fetched.ProgressJson.Should().Be("{\"done\":5}");
        fetched.CheckpointJson.Should().Be("{\"cursor\":\"abc\"}");
        fetched.StartedAt.Should().NotBeNull();
        fetched.CancelRequested.Should().BeTrue();
    }

    /// <summary>The handler's own write (DS §8.9). It must reach the row without carrying the handler's
    /// stale snapshot of everything else with it — above all <c>cancel_requested</c>, which another scope
    /// sets while the handler is working.</summary>
    [Fact]
    public async Task UpdateProgressAsync_writes_only_progress_and_checkpoint()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var job = NewJob("drain", "running", DateTimeOffset.UtcNow);
        job.ProgressJson = "{\"done\":1}";
        job.CheckpointJson = "{\"cursor\":\"a\"}";
        await repo.AddAsync(job, CancellationToken.None);

        // Someone cancels while the handler is between items.
        job.CancelRequested = true;
        await repo.UpdateAsync(job, CancellationToken.None);

        // The handler checkpoints from the snapshot it has held since it started, which still says false.
        await repo.UpdateProgressAsync(job.Id, "{\"done\":2}", "{\"cursor\":\"b\"}", CancellationToken.None);

        var fetched = await repo.GetByIdAsync(job.Id, CancellationToken.None);
        fetched!.ProgressJson.Should().Be("{\"done\":2}");
        fetched.CheckpointJson.Should().Be("{\"cursor\":\"b\"}");
        fetched.CancelRequested.Should().BeTrue();
        fetched.Status.Should().Be("running");
    }

    [Fact]
    public async Task GetByIdAsync_returns_null_for_a_missing_id()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        (await repo.GetByIdAsync("j_does-not-exist", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ListAsync_returns_newest_first_by_created_at_then_id_descending()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var kind = $"order-{Guid.NewGuid():N}";
        var baseTime = DateTimeOffset.UtcNow;
        var oldest = NewJob(kind, "queued", baseTime);
        var middle = NewJob(kind, "queued", baseTime.AddSeconds(1));
        var newest = NewJob(kind, "queued", baseTime.AddSeconds(2));
        await repo.AddAsync(oldest, CancellationToken.None);
        await repo.AddAsync(middle, CancellationToken.None);
        await repo.AddAsync(newest, CancellationToken.None);

        var page = await repo.ListAsync(status: null, kind: kind, cursor: null, limit: 10, CancellationToken.None);

        page.Items.Select(j => j.Id).Should().Equal(newest.Id, middle.Id, oldest.Id);
        page.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task ListAsync_filters_by_status_and_kind()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var kindA = $"filter-a-{Guid.NewGuid():N}";
        var kindB = $"filter-b-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;

        var queuedA = NewJob(kindA, "queued", now);
        var runningA = NewJob(kindA, "running", now.AddSeconds(1));
        var queuedB = NewJob(kindB, "queued", now.AddSeconds(2));
        await repo.AddAsync(queuedA, CancellationToken.None);
        await repo.AddAsync(runningA, CancellationToken.None);
        await repo.AddAsync(queuedB, CancellationToken.None);

        var byStatus = await repo.ListAsync(status: "queued", kind: null, cursor: null, limit: 50, CancellationToken.None);
        byStatus.Items.Select(j => j.Id).Should().Contain([queuedA.Id, queuedB.Id]);
        byStatus.Items.Select(j => j.Id).Should().NotContain(runningA.Id);

        var byKind = await repo.ListAsync(status: null, kind: kindA, cursor: null, limit: 50, CancellationToken.None);
        byKind.Items.Select(j => j.Id).Should().BeEquivalentTo([queuedA.Id, runningA.Id]);

        var byBoth = await repo.ListAsync(status: "queued", kind: kindA, cursor: null, limit: 50, CancellationToken.None);
        byBoth.Items.Select(j => j.Id).Should().Equal(queuedA.Id);
    }

    [Fact]
    public async Task ListAsync_pages_through_with_a_cursor_and_covers_every_item_exactly_once()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var kind = $"page-{Guid.NewGuid():N}";
        var baseTime = DateTimeOffset.UtcNow;
        var jobs = Enumerable.Range(0, 5)
            .Select(i => NewJob(kind, "queued", baseTime.AddSeconds(i)))
            .ToList();
        foreach (var job in jobs)
        {
            await repo.AddAsync(job, CancellationToken.None);
        }

        var expectedOrder = jobs.OrderByDescending(j => j.CreatedAt).Select(j => j.Id).ToList();

        var collected = new List<string>();
        string? cursor = null;
        do
        {
            var page = await repo.ListAsync(status: null, kind: kind, cursor: cursor, limit: 2, CancellationToken.None);
            collected.AddRange(page.Items.Select(j => j.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        collected.Should().Equal(expectedOrder);
    }

    [Fact]
    public async Task ListActiveAsync_returns_queued_and_running_oldest_first()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var kind = $"active-{Guid.NewGuid():N}";
        var baseTime = DateTimeOffset.UtcNow;
        var running = NewJob(kind, "running", baseTime);
        var queued = NewJob(kind, "queued", baseTime.AddSeconds(1));
        var done = NewJob(kind, "succeeded", baseTime.AddSeconds(2));
        foreach (var job in new[] { running, queued, done })
        {
            await repo.AddAsync(job, CancellationToken.None);
        }

        var active = await repo.ListActiveAsync(CancellationToken.None);

        var mine = active.Where(j => j.Kind == kind).Select(j => j.Id).ToList();
        mine.Should().Equal(running.Id, queued.Id);
    }

    [Fact]
    public async Task ListRunningAsync_returns_only_running_rows()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var kind = $"running-{Guid.NewGuid():N}";
        var running = NewJob(kind, "running", DateTimeOffset.UtcNow);
        var queued = NewJob(kind, "queued", DateTimeOffset.UtcNow);
        await repo.AddAsync(running, CancellationToken.None);
        await repo.AddAsync(queued, CancellationToken.None);

        var rows = await repo.ListRunningAsync(CancellationToken.None);

        rows.Where(j => j.Kind == kind).Select(j => j.Id).Should().Equal(running.Id);
    }

    [Fact]
    public async Task CountActiveByKindAsync_counts_queued_and_running_of_that_kind_only()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var kind = $"count-{Guid.NewGuid():N}";
        var otherKind = $"count-other-{Guid.NewGuid():N}";
        await repo.AddAsync(NewJob(kind, "queued", DateTimeOffset.UtcNow), CancellationToken.None);
        await repo.AddAsync(NewJob(kind, "running", DateTimeOffset.UtcNow), CancellationToken.None);
        await repo.AddAsync(NewJob(kind, "cancelled", DateTimeOffset.UtcNow), CancellationToken.None);
        await repo.AddAsync(NewJob(otherKind, "queued", DateTimeOffset.UtcNow), CancellationToken.None);

        (await repo.CountActiveByKindAsync(kind, CancellationToken.None)).Should().Be(2);
        (await repo.CountActiveByKindAsync(otherKind, CancellationToken.None)).Should().Be(1);
    }

    [Fact]
    public async Task TryTransitionAsync_moves_the_row_only_from_the_expected_status()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var job = NewJob("folder-move", "queued", DateTimeOffset.UtcNow);
        await repo.AddAsync(job, CancellationToken.None);

        var startedAt = DateTimeOffset.UtcNow;
        var started = await repo.TryTransitionAsync(job.Id, "queued", "running", j => j.StartedAt = startedAt, CancellationToken.None);

        started.Should().NotBeNull();
        started!.Status.Should().Be("running");
        started.StartedAt.Should().NotBeNull();

        // The row has moved on, so a second claim — or a cancel that thought it was still queued — loses.
        var again = await repo.TryTransitionAsync(job.Id, "queued", "cancelled", null, CancellationToken.None);

        again.Should().BeNull();
        (await repo.GetByIdAsync(job.Id, CancellationToken.None))!.Status.Should().Be("running");
    }

    [Fact]
    public async Task TryTransitionAsync_returns_null_for_a_row_that_is_not_there()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var result = await repo.TryTransitionAsync(Id.New(Id.Job), "queued", "running", null, CancellationToken.None);

        result.Should().BeNull();
    }

    /// <summary>The <c>psps_jobs{kind,status}</c> gauge (DS §13) is one GROUP BY, not a listing of the whole
    /// job history — every (kind, status) pair that has rows, with its count, and nothing for a pair that has
    /// none.</summary>
    [Fact]
    public async Task CountByKindAndStatusAsync_groups_every_row_by_kind_and_status()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var a = "count-a-" + Id.New(Id.Job);
        var b = "count-b-" + Id.New(Id.Job);
        var now = DateTimeOffset.UtcNow;

        await repo.AddAsync(NewJob(a, "queued", now), CancellationToken.None);
        await repo.AddAsync(NewJob(a, "queued", now), CancellationToken.None);
        await repo.AddAsync(NewJob(a, "succeeded", now), CancellationToken.None);
        await repo.AddAsync(NewJob(b, "running", now), CancellationToken.None);

        var counts = await repo.CountByKindAndStatusAsync(CancellationToken.None);

        counts.Where(c => c.Kind == a || c.Kind == b).Should().BeEquivalentTo(
        [
            new JobCount(a, "queued", 2),
            new JobCount(a, "succeeded", 1),
            new JobCount(b, "running", 1),
        ]);
    }
}
