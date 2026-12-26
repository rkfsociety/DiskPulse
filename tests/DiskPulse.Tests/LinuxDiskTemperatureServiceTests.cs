using Cleaner;
using Xunit;

namespace Cleaner.Tests;

public sealed class LinuxDiskTemperatureServiceTests
{
    private static readonly LinuxBlockDeviceNumber Disk = new(259, 0);
    private static readonly LinuxBlockDeviceNumber Partition = new(259, 1);
    private const string MountId = "42";
    private const string MountPath = "/mnt/data";
    private static LinuxBlockNode Leaf(string transport = "pcie", string subsystem = "nvme", ulong? sequence = 7) =>
        new(Disk, "/sys/devices/fixture/controller/namespace", sequence, true, null, [], true,
            "fixture", "model", transport, subsystem, false);

    [Fact]
    public void Read_OnlyVerifiedBackingDeviceReportsCompositeTemperature()
    {
        var source = new FakeSource();
        var result = Read(source);
        Assert.Equal(LinuxDiskTemperatureStatus.Observed, result.Status);
        Assert.Equal(Disk, result.DeviceNumber);
        Assert.Equal(42.125m, result.ControllerTemperatureCelsius);
        Assert.Equal(1, source.SensorCalls);
    }

    [Fact]
    public void Read_UnmappedDeviceNeverQueriesSensor()
    {
        var source = new FakeSource();
        var result = LinuxDiskTemperatureService.ReadFromSource(MountId, MountPath, new(8, 0), source);
        Assert.Equal(LinuxDiskTemperatureStatus.DeviceNotMapped, result.Status);
        Assert.Null(result.ControllerTemperatureCelsius);
        Assert.Equal(0, source.SensorCalls);
    }

    [Theory]
    [InlineData("tcp", "nvme")]
    [InlineData("rdma", "nvme")]
    [InlineData("fc", "nvme")]
    [InlineData("pcie", "scsi")]
    [InlineData("", "nvme")]
    public void Read_UnsupportedOrRemoteTransportNeverQueriesSensor(string transport, string subsystem)
    {
        var source = new FakeSource { Node = Leaf(transport, subsystem) };
        Assert.Equal(LinuxDiskTemperatureStatus.IdentityUnavailable, Read(source).Status);
        Assert.Equal(0, source.SensorCalls);
    }

    [Fact]
    public void Read_MissingSequenceOrIncompleteMountNeverQueriesSensor()
    {
        var source = new FakeSource { Node = Leaf(sequence: null) };
        Assert.Equal(LinuxDiskTemperatureStatus.IdentityUnavailable, Read(source).Status);
        Assert.Equal(0, source.SensorCalls);
        source = new FakeSource { Mounted = false };
        Assert.Equal(LinuxDiskTemperatureStatus.MappingUnavailable, Read(source).Status);
        Assert.Equal(0, source.SensorCalls);
    }

    [Fact]
    public void Read_ChangesAfterSensorDiscardObservation()
    {
        var source = new FakeSource { ChangeAfterRead = true };
        Assert.Equal(LinuxDiskTemperatureStatus.Changed, Read(source).Status);
        Assert.Equal(1, source.SensorCalls);
        source = new FakeSource { UnmountAfterRead = true };
        Assert.Equal(LinuxDiskTemperatureStatus.Changed, Read(source).Status);
        Assert.Equal(1, source.SensorCalls);
    }

    [Fact]
    public void Read_MissingOrBadSensorNeverReturnsZeroByDefault()
    {
        foreach (string? sample in new string?[] { null, "", "error", "12.5", "-273150", "301000", "999999999999" })
        {
            var result = Read(new FakeSource { Sample = sample });
            Assert.Equal(LinuxDiskTemperatureStatus.SensorUnavailable, result.Status);
            Assert.Null(result.ControllerTemperatureCelsius);
        }
        Assert.Equal(0m, Read(new FakeSource { Sample = "0" }).ControllerTemperatureCelsius);
        Assert.Equal(-10.125m, Read(new FakeSource { Sample = "-10125" }).ControllerTemperatureCelsius);
    }

    [Fact]
    public void Read_CancelledBeforeMappingDoesNotAccessSource()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var source = new FakeSource();
        Assert.Throws<OperationCanceledException>(() =>
            LinuxDiskTemperatureService.ReadFromSource(MountId, MountPath, Disk, source, cts.Token));
        Assert.Equal(0, source.SensorCalls);
        Assert.Equal(0, source.MountReads);
    }

    [Theory]
    [InlineData("hwmon0", true)]
    [InlineData("hwmon123", true)]
    [InlineData("hwmon", false)]
    [InlineData("hwmon1/../", false)]
    [InlineData("hwmon1x", false)]
    [InlineData("/sys/class/hwmon0", false)]
    public void SensorDirectoryNameRequiresExactKernelToken(string name, bool expected) =>
        Assert.Equal(expected, LinuxNvmeTemperatureSource.ValidHwmonName(name));

    private static LinuxDiskTemperatureObservation Read(FakeSource source) =>
        LinuxDiskTemperatureService.ReadFromSource(MountId, MountPath, Disk, source);

    private sealed class FakeSource : ILinuxDiskTemperatureSource
    {
        public LinuxBlockNode Node { get; set; } = Leaf();
        public bool Mounted { get; set; } = true;
        public string? Sample { get; set; } = "42125";
        public bool ChangeAfterRead { get; set; }
        public bool UnmountAfterRead { get; set; }
        public int SensorCalls { get; private set; }
        public int MountReads { get; private set; }

        public IReadOnlyList<string>? ReadMountInfo(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            MountReads++;
            return Mounted ? [$"{MountId} 1 {Partition} / {MountPath} rw - ext4 /dev/fixture rw"] : [];
        }

        public LinuxBlockNode? ReadNode(LinuxBlockDeviceNumber number, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return number == Partition
                ? new(Partition, "/sys/devices/fixture/partition", null, true, Disk, [], false, null, null, null, null, null)
                : number == Disk ? Node : null;
        }

        public string? ReadCompositeTemperature(LinuxBlockNode verifiedNode, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(Disk, verifiedNode.Number);
            SensorCalls++;
            if (ChangeAfterRead) Node = Leaf(sequence: 8);
            if (UnmountAfterRead) Mounted = false;
            return Sample;
        }
    }
}
