using DiskPulse.PulseModule.Views;
using Xunit;

namespace Cleaner.Tests;

public sealed class VolumeCapacityHistoryViewTests
{
    private static readonly DateTimeOffset Start = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string First = @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\";
    private const string Second = @"\\?\Volume{12345678-9abc-def0-1234-56789abcdef0}\";

    private static VolumeInventoryEntry Entry(string id = First, string mount = @"C:\") =>
        new(id, [mount], null, "NTFS", VolumeInventoryKind.Fixed, VolumeInventoryAvailability.Available,
            1000, 500, null, null);

    private static VolumeCapacitySample Sample(double hours, long free, long total = 1000, string id = First)
    {
        Assert.True(VolumeCapacityHistoryService.TryGetVolumeKey(Entry(id), out var key));
        return new(key, Start.AddHours(hours), total, free, null);
    }

    private static VolumeCapacityHistoryResult Result(params VolumeCapacitySample[] samples) =>
        new(VolumeCapacityHistoryStatus.Available, samples);

    [Fact]
    public void ActualTimePositionsAndGapsDoNotDependOnObservationIndex()
    {
        var result = Result(Sample(40, 350), Sample(5, 450), Sample(0, 500), Sample(10, 400),
            Sample(0, 99, id: Second));
        var projected = VolumeCapacityHistoryView.Project(Entry(mount: @"Z:\"), result);
        Assert.Equal(4, projected.Samples.Count);
        Assert.Equal(350L, projected.MinimumFreeBytes);
        Assert.Equal(500L, projected.MaximumFreeBytes);
        Assert.Equal(new[] { 0d, 0.125d, 0.25d, 1d }, projected.Points.Select(point => point.X));
        Assert.Equal(new[] { false, true, true, false }, projected.Points.Select(point => point.ConnectToPrevious));
        Assert.Equal(0d, projected.Points[0].Y);
        Assert.Equal(1d, projected.Points[3].Y);
        Assert.Equal(-150L, projected.Change!.FreeDeltaBytes);
    }

    [Fact]
    public void ReplacementsAndChangedCapacityAreNotCompared()
    {
        var result = Result(Sample(0, 500), Sample(1, 1000, 2000),
            Sample(2, 550), Sample(3, 900, id: Second));
        var projected = VolumeCapacityHistoryView.Project(Entry(), result);
        Assert.Equal(3, projected.Samples.Count);
        Assert.True(projected.CapacityChanged);
        Assert.Null(projected.Change);
        Assert.All(projected.Points, point => Assert.False(point.ConnectToPrevious));
        var replacement = VolumeCapacityHistoryView.Project(Entry(Second), result);
        Assert.Single(replacement.Samples);
        Assert.Null(replacement.Change);
        Assert.Equal(0.5d, Assert.Single(replacement.Points).X);
    }

    [Fact]
    public void EqualCapacityAndMeasuredZerosAreNotUnknownValues()
    {
        var result = Result(Sample(0, 0), Sample(24, 0));
        var projected = VolumeCapacityHistoryView.Project(Entry(), result);
        Assert.Equal(0L, projected.MinimumFreeBytes);
        Assert.Equal(0L, projected.MaximumFreeBytes);
        Assert.All(projected.Points, point => Assert.Equal(0.5d, point.Y));
        Assert.True(projected.Points[1].ConnectToPrevious); // exactly 24h
        Assert.Equal(0L, projected.Change!.FreeDeltaBytes);
    }

    [Fact]
    public void UnknownBusyAndUnstableVolumeSourcesNeverPlotData()
    {
        var sample = Sample(0, 100);
        foreach (var status in new[] { VolumeCapacityHistoryStatus.Empty,
            VolumeCapacityHistoryStatus.Busy, VolumeCapacityHistoryStatus.Unavailable })
        {
            var data = VolumeCapacityHistoryView.Project(Entry(), new(status, [sample]));
            Assert.Empty(data.Points);
            Assert.Null(data.MinimumFreeBytes);
            Assert.Null(data.Change);
        }
        Assert.Empty(VolumeCapacityHistoryView.Project(Entry(@"C:\"), Result(sample)).Samples);
        Assert.Empty(VolumeCapacityHistoryView.Project(Entry(), null).Samples);
    }

    [Fact]
    public void ConflictingSameTimeMeasurementsAreNotGuessed()
    {
        var result = Result(Sample(0, 500), Sample(0, 600), Sample(1, 450), Sample(1, 450));
        var projected = VolumeCapacityHistoryView.Project(Entry(), result);
        Assert.Equal(450L, Assert.Single(projected.Samples).FreeBytes);
        Assert.Null(projected.Change);
    }

    [Fact]
    public void BlockedWriteCanStillDisplayOnlyPreviouslySavedActualPoints()
    {
        var sample = Sample(0, 123);
        var data = VolumeCapacityHistoryView.Project(Entry(),
            new(VolumeCapacityHistoryStatus.WriteBlocked, [sample]));
        Assert.Single(data.Points);
        Assert.Equal(123L, Assert.Single(data.Samples).FreeBytes);
        Assert.Null(data.Change);
        Assert.Empty(VolumeCapacityHistoryView.Project(Entry(),
            new(VolumeCapacityHistoryStatus.WriteBlocked, [])).Points);
    }

    [Fact]
    public void RecoveryCanDisplayOnlyActuallyReturnedBackupPoints()
    {
        var sample = Sample(0, 123);
        var backup = VolumeCapacityHistoryView.Project(Entry(),
            new(VolumeCapacityHistoryStatus.BackupAvailable, [sample]));
        Assert.Single(backup.Points);
        var unreadable = VolumeCapacityHistoryView.Project(Entry(),
            new(VolumeCapacityHistoryStatus.RecoveryRequired, []));
        Assert.Empty(unreadable.Points);
        Assert.Null(unreadable.MinimumFreeBytes);
    }
}
