using Cleaner;
using DiskPulse.PulseModule.Views;
using Xunit;

namespace Cleaner.Tests;

public sealed class NvmeHealthHistoryServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "DiskPulseHealthFixture-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string FirstKey = new('a',64);
    private static readonly string SecondKey = new('b',64);
    private string HistoryPath => Path.Combine(_directory, "nvme-health-history.json");

    private static WindowsDiskTemperatureObservation Observation(DateTimeOffset time, string? key = null) =>
        new(3, WindowsDiskTemperatureStatus.Observed, [new(0,40)], time)
        {
            Health = WindowsNvmeHealthQueryTests.ParseFixture(),
            StableHistoryKey = key
        };

    [Fact]
    public void ConsentAndStableIdentityRequiredBeforeAnyFilesystemAccess()
    {
        var history = new NvmeHealthHistoryService(_directory);
        Assert.Equal(NvmeHealthHistoryStatus.ConsentRequired, history.Record(Observation(Epoch, FirstKey), false, Epoch).Status);
        Assert.Equal(NvmeHealthHistoryStatus.IdentityUnavailable, history.Record(Observation(Epoch), true, Epoch).Status);
        Assert.Equal(NvmeHealthHistoryStatus.IdentityUnavailable, history.Record(Observation(Epoch, "../outside"), true, Epoch).Status);
        Assert.Equal(NvmeHealthHistoryStatus.IdentityUnavailable, history.Record(Observation(Epoch.AddMinutes(1), FirstKey), true, Epoch).Status);
        Assert.Equal(NvmeHealthHistoryStatus.IdentityUnavailable,
            history.Record(Observation(Epoch, FirstKey) with { Status = WindowsDiskTemperatureStatus.Changed }, true, Epoch).Status);
        Assert.False(Directory.Exists(_directory));
        Assert.Equal(NvmeHealthHistoryStatus.Empty, history.Read(Observation(Epoch,FirstKey),Epoch).Status);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void WritesBoundedNumericSamplesAndOnlyReturnsCurrentDevice()
    {
        var history = new NvmeHealthHistoryService(_directory);
        var first = history.Record(Observation(Epoch, FirstKey), true, Epoch);
        Assert.Equal(NvmeHealthHistoryStatus.Saved, first.Status);
        var sample = Assert.Single(first.Samples);
        Assert.Equal((byte)63, sample.PercentageUsed);
        Assert.Equal<ulong?>(512000, sample.HostReadBytesRoundedUp);
        Assert.Null(sample.HostWrittenBytesRoundedUp); // 128-bit counter cannot fit history schema
        Assert.Equal<ulong?>(0, sample.MediaErrors);
        var other = history.Record(Observation(Epoch, SecondKey), true, Epoch);
        Assert.Equal(SecondKey, Assert.Single(other.Samples).DeviceKey);
        var repeated = history.Record(Observation(Epoch.AddMinutes(30), FirstKey), true, Epoch.AddMinutes(30));
        Assert.Equal(NvmeHealthHistoryStatus.Unchanged, repeated.Status);
        Assert.Equal(FirstKey, Assert.Single(repeated.Samples).DeviceKey);
        var later = history.Record(Observation(Epoch.AddHours(1), FirstKey), true, Epoch.AddHours(1));
        Assert.Equal(2, later.Samples.Count);
        Assert.Equal(NvmeHealthHistoryStatus.Saved, later.Status);
        Assert.All(later.Samples, s => Assert.Equal(FirstKey, s.DeviceKey));
        Assert.True(new FileInfo(HistoryPath).Length <= NvmeHealthHistoryService.MaximumFileBytes);
        var raw = File.ReadAllText(HistoryPath);
        Assert.DoesNotContain("DiskNumber", raw);
        Assert.DoesNotContain("Serial", raw);
        Assert.DoesNotContain("PhysicalDrive", raw);
        Assert.DoesNotContain(FirstKey, VolumeInventoryView.FormatNvmeHistory(later));
        var beforeRead = File.ReadAllText(HistoryPath);
        var saved = history.Read(Observation(Epoch.AddHours(1), FirstKey), Epoch.AddHours(1));
        Assert.Equal(NvmeHealthHistoryStatus.Available, saved.Status);
        Assert.Equal(later.Samples.ToArray(), saved.Samples.ToArray());
        Assert.Equal(beforeRead, File.ReadAllText(HistoryPath));
    }

    [Fact]
    public void RetentionPrunesOnNextSaveAndClockRollbackPreservesFile()
    {
        var history = new NvmeHealthHistoryService(_directory);
        Assert.Equal(NvmeHealthHistoryStatus.Saved, history.Record(Observation(Epoch, FirstKey), true, Epoch).Status);
        var now = Epoch.AddDays(91);
        var fresh = history.Record(Observation(now, SecondKey), true, now);
        Assert.Equal(NvmeHealthHistoryStatus.Saved, fresh.Status);
        Assert.DoesNotContain(FirstKey, File.ReadAllText(HistoryPath));
        var raw = File.ReadAllText(HistoryPath);
        var rollback = history.Record(Observation(Epoch, FirstKey), true, Epoch);
        Assert.Equal(NvmeHealthHistoryStatus.Unchanged, rollback.Status);
        Assert.Equal(raw, File.ReadAllText(HistoryPath));
        Assert.Empty(rollback.Samples);
    }

    [Fact]
    public void CorruptOrOversizedHistoryIsNeverOverwritten()
    {
        Directory.CreateDirectory(_directory);
        var history = new NvmeHealthHistoryService(_directory);
        File.WriteAllText(HistoryPath,"{\"Version\":1,\"Samples\":[] ,\"privatePath\":\"not allowed\"}");
        var raw = File.ReadAllText(HistoryPath);
        var result = history.Record(Observation(Epoch, FirstKey), true, Epoch);
        Assert.NotEqual(NvmeHealthHistoryStatus.Saved, result.Status);
        Assert.Equal(raw, File.ReadAllText(HistoryPath));
        using (var stream = File.Create(HistoryPath))
            stream.SetLength(NvmeHealthHistoryService.MaximumFileBytes + 1L);
        Assert.Equal(NvmeHealthHistoryStatus.InvalidHistory, history.Record(Observation(Epoch, FirstKey),true,Epoch).Status);
        Assert.Equal(NvmeHealthHistoryService.MaximumFileBytes + 1L, new FileInfo(HistoryPath).Length);
    }

    [Fact]
    public void ExistingStagingIsPreservedAndDoesNotProduceFalseSavedStatus()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(HistoryPath + ".tmp", "unknown staging");
        var history = new NvmeHealthHistoryService(_directory);
        Assert.Equal(NvmeHealthHistoryStatus.WriteBlocked, history.Record(Observation(Epoch, FirstKey), true, Epoch).Status);
        Assert.Equal("unknown staging", File.ReadAllText(HistoryPath + ".tmp"));
        Assert.False(File.Exists(HistoryPath));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive:true);
    }
}
