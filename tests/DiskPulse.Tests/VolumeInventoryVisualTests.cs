using Cleaner;
using DiskPulse.PulseModule.Views;
using Xunit;

namespace Cleaner.Tests;

public sealed class VolumeInventoryVisualTests
{
    [Theory]
    [InlineData(320, 320, 1)]
    [InlineData(679, 679, 1)]
    [InlineData(680, 340, 2)]
    [InlineData(900, 450, 2)]
    [InlineData(1020, 340, 3)]
    [InlineData(1359, 453, 3)]
    [InlineData(1360, 340, 4)]
    [InlineData(1835, 458, 4)]
    [InlineData(2600, 650, 4)]
    public void CardWidthAdaptsToViewportWithoutOverflow(double available, double expected, int columns)
    {
        double width = VolumeInventoryView.GetCardWidth(available);
        Assert.Equal(expected, width);
        Assert.True(width * columns <= available);
        Assert.True(width * (columns + 1) > available);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(340, false)]
    [InlineData(1059, false)]
    [InlineData(1060, true)]
    [InlineData(1440, true)]
    [InlineData(2048, true)]
    public void InspectorIsBesideCardsOnlyWhenTwoCardColumnsStillFit(double width, bool side)
    {
        Assert.Equal(side, VolumeInventoryView.UseSideInspector(width));
        if (side)
            Assert.True(VolumeInventoryView.GetCardWidth(width - 368 - 12) * 2 <= width - 368 - 12);
    }

    [Fact]
    public void UninitializedViewportDoesNotSetAnInvalidWidth()
    {
        Assert.Equal(0d, VolumeInventoryView.GetCardWidth(0));
        Assert.Equal(0d, VolumeInventoryView.GetCardWidth(-1));
        Assert.Equal(0d, VolumeInventoryView.GetCardWidth(double.NaN));
        Assert.Equal(0d, VolumeInventoryView.GetCardWidth(double.PositiveInfinity));
    }

    private static VolumeInventoryEntry Entry(long? total, long? free) =>
        new("synthetic", ["T:\\"], "Fixture", "NTFS", VolumeInventoryKind.Fixed,
            VolumeInventoryAvailability.Available, total, free, total.HasValue && free.HasValue && total.Value >= 0 && free.Value >= 0 && free.Value <= total.Value
                ? total.Value - free.Value : null, null);

    [Theory]
    [InlineData(1000L, 1000L, 0, "normal")]
    [InlineData(1000L, 500L, 50, "normal")]
    [InlineData(1000L, 151L, 84.9, "normal")]
    [InlineData(1000L, 150L, 85, "high")]
    [InlineData(1000L, 51L, 94.9, "high")]
    [InlineData(1000L, 50L, 95, "critical")]
    [InlineData(1000L, 0L, 100, "critical")]
    public void UsageColorReflectsOnlyObservedCapacity(long total, long free, double percent, string level)
    {
        var result = VolumeInventoryView.DescribeUsage(Entry(total, free));
        Assert.Equal<decimal?>((decimal)percent, result.UsedPercent);
        Assert.Equal(level, result.Level);
    }

    [Fact]
    public void UnknownZeroOrContradictoryCapacityNeverCreatesFakePercentage()
    {
        foreach (var volume in new[] { Entry(null, null), Entry(100, null), Entry(0, 0),
                     Entry(100, 101), Entry(100, -1), Entry(-1, 0) })
        {
            var result = VolumeInventoryView.DescribeUsage(volume);
            Assert.Null(result.UsedPercent);
            Assert.Equal("unknown", result.Level);
        }
        var largest = VolumeInventoryView.DescribeUsage(Entry(long.MaxValue, 0));
        Assert.Equal<decimal?>(100m, largest.UsedPercent);
        Assert.Equal("critical", largest.Level);
    }
}
