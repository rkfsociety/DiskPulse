using Xunit;

namespace Cleaner.Tests;

public sealed class VolumeCapacityHistoryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "DiskPulse-capacity-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Start = new(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private const string VolumeA = @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\";
    private const string VolumeB = @"\\?\Volume{12345678-9abc-def0-1234-56789abcdef0}\";

    private string Primary => Path.Combine(_directory, "volume-capacity-history.json");
    private VolumeCapacityHistoryService Service => VolumeCapacityHistoryService.FromDataDirectory(_directory);

    private static VolumeInventoryEntry Entry(
        string id = VolumeA, long? total = 1000, long? free = 600, long? available = 500,
        VolumeInventoryKind kind = VolumeInventoryKind.Fixed, string mount = @"C:\") =>
        new(id, [mount], "PrivateLabel", "NTFS", kind, VolumeInventoryAvailability.Available,
            total, free, available, "/private/source");

    private static VolumeInventorySnapshot Snapshot(DateTimeOffset at, params VolumeInventoryEntry[] entries) =>
        new(at, entries, true);

    [Fact]
    public void VolumeIdentityIsCanonicalAndNeverDependsOnMountOrPhysicalName()
    {
        Assert.True(VolumeCapacityHistoryService.TryGetVolumeKey(Entry(), out var key));
        Assert.True(VolumeCapacityHistoryService.TryGetVolumeKey(
            Entry(VolumeA.ToUpperInvariant(), mount: @"Z:\"), out var remounted));
        Assert.Equal(key, remounted);
        Assert.True(VolumeCapacityHistoryService.TryGetVolumeKey(Entry(VolumeB), out var replacement));
        Assert.NotEqual(key, replacement);
        Assert.Equal(64, key.Length);
        foreach (var id in new[] { @"C:\", "42", "/dev/sda1", @"\\.\PhysicalDrive2", VolumeA.TrimEnd('\\'),
                     @"\\?\Volume{00000000-0000-0000-0000-000000000000}\", VolumeA + "extra" })
            Assert.False(VolumeCapacityHistoryService.TryGetVolumeKey(Entry(id), out _));
        Assert.False(VolumeCapacityHistoryService.TryGetVolumeKey(
            Entry(kind: VolumeInventoryKind.Network), out _));
        Assert.False(VolumeCapacityHistoryService.TryGetVolumeKey(
            Entry(kind: VolumeInventoryKind.RamDisk), out _));
    }

    [Fact]
    public void RecordActualCountersAndThrottleWithoutMixingVolumesOrMounts()
    {
        Assert.Equal(VolumeCapacityHistoryStatus.Empty, Service.Read(Start).Status);
        var first = Service.Record(Snapshot(Start, Entry()), Start);
        Assert.Equal(VolumeCapacityHistoryStatus.Saved, first.Status);
        Assert.Equal(400, Assert.Single(first.Samples).UsedBytes);
        var soon = Start.AddMinutes(30);
        Assert.Equal(VolumeCapacityHistoryStatus.Unchanged,
            Service.Record(Snapshot(soon, Entry(free: 550)), soon).Status);
        var later = Start.AddHours(1);
        var second = Service.Record(Snapshot(later, Entry(free: 500, available: null, mount: @"Z:\"),
            Entry(VolumeB, free: 700)), later);
        Assert.Equal(3, second.Samples.Count);
        Assert.True(VolumeCapacityHistoryService.TryGetVolumeKey(Entry(), out var key));
        var samples = Service.Read(later).Samples.Where(sample => sample.VolumeKey == key)
            .OrderBy(sample => sample.ObservedAt).ToArray();
        Assert.Equal(2, samples.Length);
        var change = VolumeCapacityHistoryService.Compare(samples[0], samples[1]);
        Assert.NotNull(change);
        Assert.Equal(TimeSpan.FromHours(1), change.Elapsed);
        Assert.Equal(100, change.UsedDeltaBytes);
        Assert.Equal(-100, change.FreeDeltaBytes);
        Assert.Null(change.AvailableDeltaBytes);
        Assert.Null(VolumeCapacityHistoryService.Compare(samples[1], samples[0]));
        Assert.Null(VolumeCapacityHistoryService.Compare(samples[0],
            second.Samples.Single(sample => sample.VolumeKey != key)));
        var json = File.ReadAllText(Primary);
        Assert.DoesNotContain("PrivateLabel", json);
        Assert.DoesNotContain("NTFS", json);
        Assert.DoesNotContain("private/source", json);
        Assert.DoesNotContain("01234567", json);
        Assert.DoesNotContain("MountPaths", json);
    }

    [Fact]
    public void UnknownInvalidAndAmbiguousRowsNeverBecomeMeasurements()
    {
        var result = Service.Record(Snapshot(Start,
            Entry(), Entry(VolumeA.ToUpperInvariant(), total: null),
            Entry(VolumeB, free: 1001),
            Entry(@"C:\"), Entry("23"), Entry(kind: VolumeInventoryKind.Optical)), Start);
        Assert.Equal(VolumeCapacityHistoryStatus.Unchanged, result.Status);
        Assert.Empty(result.Samples);
        Assert.False(File.Exists(Primary));

        var valid = Service.Record(Snapshot(Start, Entry(total: 0, free: 0, available: 0)), Start);
        Assert.Equal(0, Assert.Single(valid.Samples).UsedBytes);
        // Missing and invalid data does not delete the previous real observation.
        var later = Start.AddHours(1);
        Assert.Single(Service.Record(Snapshot(later, Entry(total: null)), later).Samples);
        Assert.Single(Service.Record(Snapshot(later, Entry(available: 601)), later).Samples);
    }

    [Fact]
    public void CorruptionIsExplicitAndRecoveryPreservesOriginal()
    {
        Service.Record(Snapshot(Start, Entry()), Start);
        var later = Start.AddHours(1);
        Service.Record(Snapshot(later, Entry(free: 500)), later);
        const string corrupt = "{\"Version\":1,\"Samples\":[{\"VolumeKey\":\"bad\"}]}";
        File.WriteAllText(Primary, corrupt);
        var read = Service.Read(later);
        Assert.Equal(VolumeCapacityHistoryStatus.BackupAvailable, read.Status);
        Assert.Equal(600, Assert.Single(read.Samples).FreeBytes);
        Assert.Equal(VolumeCapacityHistoryStatus.BackupAvailable,
            Service.Record(Snapshot(later.AddHours(1), Entry()), later.AddHours(1)).Status);
        Assert.Equal(corrupt, File.ReadAllText(Primary));
        Assert.Equal(VolumeCapacityHistoryStatus.Saved, Service.RecoverBackup(later).Status);
        Assert.Equal(corrupt, File.ReadAllText(Primary + ".corrupt"));
        Assert.Equal(600, Assert.Single(Service.Read(later).Samples).FreeBytes);
        File.WriteAllText(Primary, "again");
        Assert.Equal(VolumeCapacityHistoryStatus.RecoveryRequired, Service.RecoverBackup(later).Status);
        Assert.Equal("again", File.ReadAllText(Primary));
    }

    [Fact]
    public void OversizeHistoryWithoutBackupIsNotDestroyed()
    {
        Directory.CreateDirectory(_directory);
        using (var stream = File.Create(Primary))
            stream.SetLength(VolumeCapacityHistoryService.MaximumFileBytes + 1L);
        Assert.Equal(VolumeCapacityHistoryStatus.RecoveryRequired, Service.Read(Start).Status);
        Assert.Equal(VolumeCapacityHistoryStatus.RecoveryRequired, Service.Record(Snapshot(Start, Entry()), Start).Status);
        Assert.Equal(VolumeCapacityHistoryService.MaximumFileBytes + 1L, new FileInfo(Primary).Length);
        Assert.Equal(VolumeCapacityHistoryStatus.RecoveryRequired, Service.RecoverBackup(Start).Status);
    }

    [Fact]
    public void RollingClockBackCannotDiscardLaterHistoryAndExpiredSamplesArePruned()
    {
        Service.Record(Snapshot(Start, Entry()), Start);
        var later = Start.AddHours(2);
        Service.Record(Snapshot(later, Entry(free: 500)), later);
        var original = File.ReadAllText(Primary);
        Assert.Equal(VolumeCapacityHistoryStatus.Unchanged,
            Service.Record(Snapshot(Start.AddMinutes(30), Entry()), Start.AddMinutes(30)).Status);
        Assert.Equal(original, File.ReadAllText(Primary));
        var expired = later.AddDays(91);
        Assert.Empty(Service.Read(expired).Samples);
        var fresh = Service.Record(Snapshot(expired, Entry(VolumeB)), expired);
        Assert.Equal(expired, Assert.Single(fresh.Samples).ObservedAt);
        Assert.Single(Service.Read(expired).Samples);
    }

    [Fact]
    public void ConcurrentWriterReturnsBusyAndDoesNotOverwriteHistory()
    {
        Service.Record(Snapshot(Start, Entry()), Start);
        var before = File.ReadAllText(Primary);
        using var guard = new FileStream(Primary + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var later = Start.AddHours(1);
        Assert.Equal(VolumeCapacityHistoryStatus.Busy, Service.Record(Snapshot(later, Entry()), later).Status);
        Assert.Equal(before, File.ReadAllText(Primary));
    }

    [Fact]
    public void GlobalAndPerVolumeCapsPreserveNewestActualObservations()
    {
        Directory.CreateDirectory(_directory);
        var now = Start.AddDays(90);
        var samples = new List<VolumeCapacitySample>();
        for (var volume = 0; volume < 8; volume++)
        {
            var id = $@"\\?\Volume{{{new Guid(volume + 1, 0, 0, new byte[8]):D}}}\";
            Assert.True(VolumeCapacityHistoryService.TryGetVolumeKey(Entry(id), out var key));
            var count = volume == 0 ? VolumeCapacityHistoryService.MaximumSamplesPerVolume
                : volume == 7 ? VolumeCapacityHistoryService.MaximumSamples - samples.Count : 2000;
            for (var index = 0; index < count; index++)
                samples.Add(new(key, Start.AddHours(index), 1000, 600, 500));
        }
        Assert.Equal(VolumeCapacityHistoryService.MaximumSamples, samples.Count);
        File.WriteAllText(Primary, System.Text.Json.JsonSerializer.Serialize(new { Version = 1, Samples = samples }));
        var firstId = $@"\\?\Volume{{{new Guid(1, 0, 0, new byte[8]):D}}}\";
        var result = Service.Record(Snapshot(now, Entry(firstId), Entry(VolumeB)), now);
        Assert.Equal(VolumeCapacityHistoryStatus.Saved, result.Status);
        Assert.Equal(VolumeCapacityHistoryService.MaximumSamples, result.Samples.Count);
        Assert.True(VolumeCapacityHistoryService.TryGetVolumeKey(Entry(firstId), out var firstKey));
        Assert.True(result.Samples.Count(sample => sample.VolumeKey == firstKey) <= VolumeCapacityHistoryService.MaximumSamplesPerVolume);
        Assert.Equal(2, result.Samples.Count(sample => sample.ObservedAt == now));
        Assert.True(new FileInfo(Primary).Length <= VolumeCapacityHistoryService.MaximumFileBytes);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
