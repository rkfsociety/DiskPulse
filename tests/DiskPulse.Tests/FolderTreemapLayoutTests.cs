using Cleaner;
using Xunit;

namespace Cleaner.Tests;

public sealed class FolderTreemapLayoutTests
{
    private static VolumeAnalysisFolder Folder(string name, long bytes, long observed = 1, long known = 1,
        bool overflow = false) => new(name, observed, known, bytes, overflow);

    private static VolumeAnalysisResult Result(IReadOnlyList<VolumeAnalysisFolder> folders, long observedBytes,
        bool partial = false, bool overflow = false, long unknown = 0)
    {
        var summary = new VolumeTraversalSummary(
            partial ? VolumeTraversalEndReason.EntryLimit : VolumeTraversalEndReason.Exhausted,
            500, 300, 200, observedBytes, 0, 0, 0, 0, overflow,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        return new(summary, [], [], folders, unknown, overflow);
    }

    [Fact]
    public void Projection_UsesOnlyCompletePositiveNonOverflowedFolderLengths()
    {
        var data = FolderTreemapLayout.Project(Result(
        [
            Folder("good", 400),
            Folder("known subset", 100, observed: 2, known: 1),
            Folder("overflow", long.MaxValue, overflow: true),
            Folder("zero", 0),
            Folder("negative", -5),
            Folder("duplicate", 10), Folder("duplicate", 10)
        ], observedBytes: 1000, partial: true, unknown: 1));

        Assert.Equal("good", Assert.Single(data.Entries).RelativePath);
        Assert.Equal(7, data.SourceCount);
        Assert.Equal(1, data.UnknownCount);
        Assert.Equal(1, data.OverflowCount);
        Assert.Equal(1, data.ZeroCount);
        Assert.Equal(3, data.InvalidCount);
        Assert.True(data.PartialScan);
        var map = FolderTreemapLayout.Arrange(data, 500, 200);
        Assert.Equal(400, map.DisplayedLogicalBytes);
        Assert.Equal(40d, map.ObservedKnownCoveragePercent);
    }

    [Fact]
    public void Projection_StableOrdinalTieOrderAndExplicitDisplayLimit()
    {
        var input = Enumerable.Range(0, 40).Reverse()
            .Select(i => Folder($"folder-{i:D2}", 10)).ToArray();
        var first = FolderTreemapLayout.Project(Result(input, 400));
        var second = FolderTreemapLayout.Project(Result(input.Reverse().ToArray(), 400));
        Assert.Equal(32, first.Entries.Count);
        Assert.Equal(8, first.BeyondDisplayLimitCount);
        Assert.Equal("folder-00", first.Entries[0].RelativePath);
        Assert.Equal("folder-31", first.Entries[^1].RelativePath);
        Assert.Equal(first.Entries.ToArray(), second.Entries.ToArray());
        var firstLayout = FolderTreemapLayout.Arrange(first, 900, 420);
        var secondLayout = FolderTreemapLayout.Arrange(second, 900, 420);
        Assert.Equal(firstLayout.Tiles.ToArray(), secondLayout.Tiles.ToArray());
    }

    [Fact]
    public void BinaryTreemap_IsPositiveDisjointInBoundsAndProportional()
    {
        var projection = FolderTreemapLayout.Project(Result(
            [Folder("c", 100), Folder("b", 200), Folder("a", 500)], 900));
        var map = FolderTreemapLayout.Arrange(projection, 800, 400);
        Assert.Equal(3, map.Tiles.Count);
        Assert.Equal(0, map.OmittedSmallCount);
        Assert.Equal(800, map.DisplayedLogicalBytes);

        foreach (var tile in map.Tiles)
        {
            Assert.True(double.IsFinite(tile.X + tile.Y + tile.Width + tile.Height));
            Assert.True(tile.Width > 0 && tile.Height > 0);
            Assert.InRange(tile.X, 0d, 800d);
            Assert.InRange(tile.Y, 0d, 400d);
            Assert.InRange(tile.X + tile.Width, 0d, 800.000001d);
            Assert.InRange(tile.Y + tile.Height, 0d, 400.000001d);
            double expectedArea = (double)tile.Entry.LogicalBytes / 800 * 800 * 400;
            Assert.InRange(tile.Width * tile.Height, expectedArea - 0.00001, expectedArea + 0.00001);
        }

        for (int i = 0; i < map.Tiles.Count; i++)
        for (int j = i + 1; j < map.Tiles.Count; j++)
        {
            var a = map.Tiles[i];
            var b = map.Tiles[j];
            double overlapWidth = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
            double overlapHeight = Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
            Assert.True(overlapWidth <= 0.000001 || overlapHeight <= 0.000001);
        }
    }

    [Fact]
    public void TinyWeights_AreNotInflatedAndRemainInTheProjectionForPicker()
    {
        var projection = FolderTreemapLayout.Project(Result(
            [Folder("large", long.MaxValue - 1), Folder("tiny", 1)], long.MaxValue));
        var map = FolderTreemapLayout.Arrange(projection, 500, 200);
        Assert.Equal(2, projection.Entries.Count);
        Assert.Equal("large", Assert.Single(map.Tiles).Entry.RelativePath);
        Assert.Equal(1, map.OmittedSmallCount);
        Assert.Equal(long.MaxValue - 1, map.DisplayedLogicalBytes);
        Assert.InRange(map.ObservedKnownCoveragePercent!.Value, 0d, 100d);
    }

    [Fact]
    public void AggregateOverflowOrUnreliableDenominatorNeverCreatesFakeTotal()
    {
        var cannotSum = FolderTreemapLayout.Project(Result(
            [Folder("a", long.MaxValue), Folder("b", 10)], long.MaxValue, overflow: true));
        Assert.True(cannotSum.AggregateOverflow);
        Assert.Empty(cannotSum.Entries);
        Assert.Null(FolderTreemapLayout.Arrange(cannotSum, 500, 180).ObservedKnownCoveragePercent);

        var badTotal = FolderTreemapLayout.Project(Result([Folder("a", 100)], observedBytes: 10));
        Assert.Null(badTotal.ObservedKnownLogicalBytes);
        var badCoverage = FolderTreemapLayout.Arrange(badTotal, 500, 180);
        Assert.Equal(100, badCoverage.DisplayedLogicalBytes);
        Assert.Null(badCoverage.ObservedKnownCoveragePercent);

        var overflow = FolderTreemapLayout.Project(Result([Folder("a", 100)], long.MaxValue, overflow: true));
        Assert.Null(FolderTreemapLayout.Arrange(overflow, 500, 180).ObservedKnownCoveragePercent);
    }

    [Theory]
    [InlineData(double.NaN, 200)]
    [InlineData(double.PositiveInfinity, 200)]
    [InlineData(0, 200)]
    [InlineData(200, -1)]
    [InlineData(4, 200)]
    public void InvalidOrTooSmallBoundsNeverProduceInvalidRectangle(double width, double height)
    {
        var projection = FolderTreemapLayout.Project(Result([Folder("a", 100)], 100));
        var map = FolderTreemapLayout.Arrange(projection, width, height);
        Assert.Empty(map.Tiles);
        Assert.Equal(1, map.OmittedSmallCount);
        Assert.Equal(0, map.DisplayedLogicalBytes);
        Assert.Null(map.ObservedKnownCoveragePercent);
    }
}
