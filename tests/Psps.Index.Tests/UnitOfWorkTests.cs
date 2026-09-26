using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

public sealed class UnitOfWorkTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static Partition NewPartition(string id, string name) =>
        new()
        {
            Id = id,
            Name = name,
            Provider = "localfs",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    [Fact]
    public async Task RunInTransactionAsync_commits_writes_made_inside_it()
    {
        using var scope = fixture.CreateScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        await uow.RunInTransactionAsync(
            async ct => await partitions.AddAsync(NewPartition(id, $"commit-{id}"), ct),
            CancellationToken.None);

        (await partitions.GetByIdAsync(id, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task RunInTransactionAsync_rolls_back_all_writes_when_the_work_throws()
    {
        using var scope = fixture.CreateScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);

        var act = () => uow.RunInTransactionAsync(
            async ct =>
            {
                await partitions.AddAsync(NewPartition(id, $"rollback-{id}"), ct);
                throw new InvalidOperationException("boom");
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await partitions.GetByIdAsync(id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task RunInTransactionAsync_nested_call_joins_the_outer_transaction()
    {
        using var scope = fixture.CreateScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var db = scope.ServiceProvider.GetRequiredService<PspsDbContext>();

        IDbContextTransaction? outerTransaction = null;
        IDbContextTransaction? innerTransaction = null;

        await uow.RunInTransactionAsync(
            async outerCt =>
            {
                outerTransaction = db.Database.CurrentTransaction;

                await uow.RunInTransactionAsync(
                    innerCt =>
                    {
                        innerTransaction = db.Database.CurrentTransaction;
                        return Task.CompletedTask;
                    },
                    outerCt);
            },
            CancellationToken.None);

        outerTransaction.Should().NotBeNull();
        innerTransaction.Should().BeSameAs(outerTransaction);
        db.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task RunInTransactionAsync_nested_throw_rolls_back_the_outer_transaction_too()
    {
        using var scope = fixture.CreateScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var outerId = Id.New(Id.Partition);
        var innerId = Id.New(Id.Partition);

        var act = () => uow.RunInTransactionAsync(
            async outerCt =>
            {
                await partitions.AddAsync(NewPartition(outerId, $"nested-outer-{outerId}"), outerCt);

                await uow.RunInTransactionAsync(
                    async innerCt =>
                    {
                        await partitions.AddAsync(NewPartition(innerId, $"nested-inner-{innerId}"), innerCt);
                        throw new InvalidOperationException("nested boom");
                    },
                    outerCt);
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await partitions.GetByIdAsync(outerId, CancellationToken.None)).Should().BeNull();
        (await partitions.GetByIdAsync(innerId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Pragmas_from_DS_section_4_are_applied_to_every_connection()
    {
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PspsDbContext>();

        await db.Database.OpenConnectionAsync(CancellationToken.None);
        try
        {
            ReadPragma(db, "journal_mode").Should().Be("wal");
            ReadPragma(db, "foreign_keys").Should().Be("1");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    [Fact]
    public async Task OpenConnectionAsync_applies_the_same_pragmas_to_a_raw_connection()
    {
        var connection = await IndexInitializer.OpenConnectionAsync(fixture.DataDir, CancellationToken.None);
        await using (connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode";
            var journalMode = (string?)await command.ExecuteScalarAsync(CancellationToken.None);

            journalMode.Should().Be("wal");
        }
    }

    private static string? ReadPragma(PspsDbContext db, string pragma)
    {
        var connection = db.Database.GetDbConnection();
        using var command = connection.CreateCommand();
        // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli -- a PRAGMA name cannot be a bound parameter, and every caller passes a literal.
        command.CommandText = $"PRAGMA {pragma}";
        return command.ExecuteScalar()?.ToString();
    }
}
