using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

/// <summary>The snapshot's first step (DS §4, §8.8): <c>VACUUM INTO</c> a standalone copy of the index.
///
/// <para>The two properties that matter are that the copy is a REAL database (a gzip of a half-written file
/// would be a backup nobody can restore) and that it is a POINT-IN-TIME copy — writes that land after the
/// export are not in it, and a writer working during the export is not blocked or broken by it. That is why
/// the snapshot job may run while the server serves traffic.</para></summary>
public sealed class SqliteIndexExporterTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 9, 16, 3, 0, 0, TimeSpan.Zero);

    private string NewExportPath() =>
        Path.Combine(fixture.DataDir, "exports", Ulid.NewString() + ".db");

    [Fact]
    public async Task ExportAsync_writes_a_readable_database_holding_the_rows_it_was_taken_from()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = "exported-" + Ulid.NewString().ToLowerInvariant()[..8];
        await AddPartitionAsync(name, ct);

        var destination = NewExportPath();
        await Exporter().ExportAsync(destination, ct);

        File.Exists(destination).Should().BeTrue();
        IntegrityCheck(destination).Should().Be("ok");
        PartitionNames(destination).Should().Contain(name);
    }

    [Fact]
    public async Task The_export_is_a_separate_file_that_later_writes_do_not_reach()
    {
        var ct = TestContext.Current.CancellationToken;
        var before = "before-" + Ulid.NewString().ToLowerInvariant()[..8];
        await AddPartitionAsync(before, ct);

        var destination = NewExportPath();
        await Exporter().ExportAsync(destination, ct);

        var after = "after-" + Ulid.NewString().ToLowerInvariant()[..8];
        await AddPartitionAsync(after, ct);

        var exported = PartitionNames(destination);
        exported.Should().Contain(before);
        exported.Should().NotContain(after, "the snapshot is a point-in-time copy, not a second handle on the live file");
    }

    [Fact]
    public async Task A_writer_working_during_the_export_neither_fails_nor_blocks_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var destination = NewExportPath();
        var written = new List<string>();

        var writing = Task.Run(
            async () =>
            {
                for (var i = 0; i < 20; i++)
                {
                    var name = $"concurrent-{i}-{Ulid.NewString().ToLowerInvariant()}";
                    await AddPartitionAsync(name, ct);
                    written.Add(name);
                }
            },
            ct);

        await Exporter().ExportAsync(destination, ct);
        await writing;

        written.Should().HaveCount(20, "VACUUM INTO is online: it never takes the write lock away from the server");
        IntegrityCheck(destination).Should().Be("ok");
    }

    [Fact]
    public async Task A_destination_holding_a_NUL_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var exporter = Exporter();

        var act = async () => await exporter.ExportAsync(Path.Combine(fixture.DataDir, "bad\0name.db"), ct);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    /// <summary>The destination is a bound parameter, not text spliced into the statement, so a path holding
    /// SQL's own quote character is just a path.</summary>
    [Fact]
    public async Task A_destination_holding_a_single_quote_is_written_where_it_says()
    {
        var ct = TestContext.Current.CancellationToken;
        var destination = Path.Combine(fixture.DataDir, "exports", "it's-" + Ulid.NewString() + ".db");

        await Exporter().ExportAsync(destination, ct);

        IntegrityCheck(destination).Should().Be("ok");
    }

    [Fact]
    public async Task An_existing_destination_is_replaced_rather_than_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var destination = NewExportPath();
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await File.WriteAllTextAsync(destination, "left over from a crashed run", ct);

        await Exporter().ExportAsync(destination, ct);

        IntegrityCheck(destination).Should().Be("ok");
    }

    private IIndexExporter Exporter()
    {
        using var scope = fixture.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IIndexExporter>();
    }

    private async Task AddPartitionAsync(string name, CancellationToken ct)
    {
        using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPartitionRepository>().AddAsync(
            new Partition
            {
                Id = Id.New(Id.Partition),
                Name = name,
                Provider = "localfs",
                State = PartitionState.Active,
                CreatedAt = Now,
                UpdatedAt = Now,
            },
            ct);
    }

    private static string IntegrityCheck(string databaseFile)
    {
        using var connection = Open(databaseFile);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        return (string)command.ExecuteScalar()!;
    }

    private static List<string> PartitionNames(string databaseFile)
    {
        using var connection = Open(databaseFile);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM partitions";

        var names = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    /// <summary>Read-only and unpooled: the exported file is deleted by the fixture's teardown, and a pooled
    /// handle would still be holding it open on Windows.</summary>
    private static SqliteConnection Open(string databaseFile)
    {
        var connection = new SqliteConnection($"Data Source={databaseFile};Mode=ReadOnly;Pooling=false");
        connection.Open();
        return connection;
    }
}
