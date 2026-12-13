using FluentAssertions;
using Psps.Core.Paths;

namespace Psps.Core.Tests.Paths;

/// <summary>Where an index snapshot lives on a partition, and which reserved first segments the rescan must
/// walk past rather than import (DS §8.11, FS §11).</summary>
public sealed class IndexPathsTests
{
    [Fact]
    public void SnapshotName_is_the_instant_in_basic_UTC_form()
    {
        var at = new DateTimeOffset(2026, 9, 16, 3, 0, 0, TimeSpan.Zero);

        IndexPaths.SnapshotName(at).Should().Be("psps-index-20260916T030000Z.db.gz");
    }

    [Fact]
    public void SnapshotName_is_UTC_whatever_offset_it_is_given()
    {
        var at = new DateTimeOffset(2026, 9, 16, 5, 0, 0, TimeSpan.FromHours(2));

        IndexPaths.SnapshotName(at).Should().Be("psps-index-20260916T030000Z.db.gz");
    }

    [Theory]
    [InlineData("psps-index-20260916T030000Z.db.gz", true)]
    [InlineData("psps-index-20260101T000000Z.db.gz", true)]
    [InlineData("psps-index-x.db", false)]
    [InlineData("psps-index-20260916T030000Z.db", false)]
    [InlineData("psps-index-20261316T030000Z.db.gz", false)]
    [InlineData("foo.db.gz", false)]
    [InlineData("", false)]
    public void IsSnapshotName_accepts_only_what_SnapshotName_produces(string name, bool expected) =>
        IndexPaths.IsSnapshotName(name).Should().Be(expected);

    [Fact]
    public void Snapshot_sits_under_the_reserved_prefix()
    {
        IndexPaths.Prefix.Should().Be(".psps-index");
        IndexPaths.PrefixPath.Value.Should().Be(".psps-index");
        IndexPaths.Snapshot("psps-index-20260916T030000Z.db.gz").Value
            .Should().Be(".psps-index/psps-index-20260916T030000Z.db.gz");
    }

    [Theory]
    [InlineData(".psps-trash", true)]
    [InlineData(".psps-index", true)]
    [InlineData(".psps-upload-01JABCDEF0123456789-photo.jpg", true)]
    [InlineData("photos", false)]
    [InlineData(".psps-meta.json", false)]
    [InlineData(".psps", false)]
    [InlineData("", false)]
    public void IsSpecial_judges_a_paths_first_segment(string segment, bool expected) =>
        // The trash sidecar is NOT special: it lives INSIDE .psps-trash/<nodeId>/, so it is never anyone's
        // first segment, and a user file called .psps-meta.json at the root would be real data.
        SpecialNames.IsSpecial(segment).Should().Be(expected);
}
