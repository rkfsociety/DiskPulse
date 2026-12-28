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

    [Fact]
    public void PolicyIsExplicitBoundedAndPersistedWithoutPolling()
    {
        var service = new NvmeHealthHistoryService(_directory);
        Assert.Equal(NvmeHealthHistoryStatus.InvalidPolicy,
            service.Record(Observation(Epoch, FirstKey), true, Epoch, retentionDays:1).Status);
        Assert.Equal(NvmeHealthHistoryStatus.InvalidPolicy,
            service.Record(Observation(Epoch, FirstKey), true, Epoch, minimumIntervalMinutes:0).Status);
        Assert.False(Directory.Exists(_directory));
        var first = service.Record(Observation(Epoch, FirstKey), true, Epoch, retentionDays:7, minimumIntervalMinutes:15);
        Assert.Equal(new NvmeHealthHistoryPolicy(7,15), first.Policy);
        var second = service.Record(Observation(Epoch.AddMinutes(16), FirstKey), true, Epoch.AddMinutes(16));
        Assert.Equal(NvmeHealthHistoryStatus.Saved, second.Status);
        Assert.Equal(2, second.Samples.Count);
        Assert.Equal(new NvmeHealthHistoryPolicy(7,15), second.Policy);
        string raw = File.ReadAllText(HistoryPath);
        Assert.Equal(NvmeHealthHistoryStatus.ConsentRequired,
            service.Record(Observation(Epoch.AddMinutes(17), FirstKey),false,Epoch.AddMinutes(17), retentionDays:30).Status);
        Assert.Equal(raw, File.ReadAllText(HistoryPath));
        var policyOnly = service.Record(Observation(Epoch.AddMinutes(17), FirstKey),true,Epoch.AddMinutes(17), retentionDays:30);
        Assert.Equal(NvmeHealthHistoryStatus.PolicyUpdated, policyOnly.Status);
        Assert.Equal(2, policyOnly.Samples.Count);
        Assert.Equal(new NvmeHealthHistoryPolicy(30,15), policyOnly.Policy);
        Assert.Equal(new NvmeHealthHistoryPolicy(30,15), service.Read(Observation(Epoch.AddMinutes(17),FirstKey),Epoch.AddMinutes(17)).Policy);
    }

    [Fact]
    public void LegacyHistoryDefaultsAndNewRetentionPrunesOnlyOnConsent()
    {
        Directory.CreateDirectory(_directory);
        var sample = ChartSample(Epoch, 35, 10);
        File.WriteAllText(HistoryPath, System.Text.Json.JsonSerializer.Serialize(new { Version = 1, Samples = new[] { sample } }));
        var service = new NvmeHealthHistoryService(_directory);
        var now = Epoch.AddDays(8);
        var read = service.Read(Observation(now,FirstKey),now);
        Assert.Equal(NvmeHealthHistoryPolicy.Default,read.Policy);
        Assert.Single(read.Samples);
        var result = service.Record(Observation(now,FirstKey),true,now,retentionDays:7);
        Assert.Equal(new NvmeHealthHistoryPolicy(7,60),result.Policy);
        Assert.Equal(now, Assert.Single(result.Samples).ObservedAtUtc);
    }

    [Fact]
    public void ChartUsesActualTimeAndDoesNotInventTemperatureOrMixIdentities()
    {
        var points = new[] { ChartSample(Epoch, 20, 1),
            ChartSample(Epoch.AddHours(1), null, 2),
            ChartSample(Epoch.AddHours(4), 40, 3) };
        var temp = NvmeHealthHistoryChartView.Project(points,NvmeHistoryMetric.Temperature);
        Assert.Equal(2,temp.Points.Count);
        Assert.Equal<int?>(20,temp.Minimum);
        Assert.Equal<int?>(40,temp.Maximum);
        Assert.Equal(0d,temp.Points[0].TimeFraction);
        Assert.Equal(1d,temp.Points[1].TimeFraction);
        var wear = NvmeHealthHistoryChartView.Project(points,NvmeHistoryMetric.UsedEndurance);
        Assert.Equal(3,wear.Points.Count);
        Assert.Equal(0.25, wear.Points[1].TimeFraction);
        Assert.Empty(NvmeHealthHistoryChartView.Project(
            [points[0], points[1] with { DeviceKey = SecondKey }],NvmeHistoryMetric.Temperature).Points);
        Assert.Empty(NvmeHealthHistoryChartView.Project([points[1]],NvmeHistoryMetric.Temperature).Points);
        Assert.Equal(0.5, Assert.Single(NvmeHealthHistoryChartView.Project([points[0]],NvmeHistoryMetric.Temperature).Points).ValueFraction);
    }

    private static NvmeHealthSample ChartSample(DateTimeOffset time, short? temperature, byte used) =>
        new(FirstKey, time, 0,temperature,99,10,used,null,null,null,null,null,null,null);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive:true);
    }
}
