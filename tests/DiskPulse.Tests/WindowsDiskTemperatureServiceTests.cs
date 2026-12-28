using System.Buffers.Binary;
using Cleaner;
using Xunit;

namespace Cleaner.Tests;

public sealed class WindowsDiskTemperatureServiceTests
{
    private const string VolumeId = @"\\?\Volume{b1234567-1234-1234-1234-123456789abc}\";
    private const uint DiskNumber = 3;
    private static readonly Guid DeviceId = Guid.NewGuid();

    private static byte[] Temperature(params (ushort Index, short Value)[] rows)
    {
        byte[] data = new byte[24 + 16 * rows.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 40);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), (ushort)rows.Length);
        for (int i = 0; i < rows.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(24 + i * 16), rows[i].Index);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(26 + i * 16), rows[i].Value);
        }
        return data;
    }

    private static byte[] Identity(uint flags = 0, uint disk = DiskNumber, Guid? id = null, uint partition = 0)
    {
        byte[] data = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 40);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 40);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), disk);
        (id ?? DeviceId).ToByteArray().CopyTo(data, 20);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(36), partition);
        return data;
    }

    [Fact]
    public void ParseTemperature_PreservesIndicesZeroAndUnknownSentinel()
    {
        var result = WindowsDiskTemperatureService.ParseTemperature(Temperature((2, 0), (0, 42), (1, short.MinValue)));
        Assert.NotNull(result);
        Assert.Equal(new ushort[] { 0, 1, 2 }, result.Select(x => x.Index));
        Assert.Equal((short)42, result[0].Celsius);
        Assert.Null(result[1].Celsius);
        Assert.Equal((short)0, result[2].Celsius);
    }

    [Fact]
    public void ParseTemperature_RejectsMalformedLayoutAndDuplicateIds()
    {
        Assert.Null(WindowsDiskTemperatureService.ParseTemperature(Temperature((1, 40), (1, 41))));
        Assert.Null(WindowsDiskTemperatureService.ParseTemperature(Temperature()));
        byte[] valid = Temperature((0, 42), (1, 43));
        Assert.Null(WindowsDiskTemperatureService.ParseTemperature(valid.AsSpan(0, valid.Length - 1)));
        var invalid = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(invalid, 41);
        Assert.Null(WindowsDiskTemperatureService.ParseTemperature(invalid));
        invalid = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(invalid.AsSpan(12), 65);
        Assert.Null(WindowsDiskTemperatureService.ParseTemperature(invalid));
        invalid = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(invalid.AsSpan(4), 39);
        Assert.Null(WindowsDiskTemperatureService.ParseTemperature(invalid));
    }

    [Fact]
    public void ParseIdentity_RejectsForeignRandomZeroAndPartitions()
    {
        Assert.NotNull(WindowsDiskTemperatureService.ParseIdentity(Identity(flags: 4), DiskNumber));
        foreach (var data in new[] { Identity(flags: 1), Identity(flags: 2), Identity(flags: 8),
            Identity(disk: 9), Identity(id: Guid.Empty), Identity(partition: 1) })
            Assert.Null(WindowsDiskTemperatureService.ParseIdentity(data, DiskNumber));
        var parsed = WindowsDiskTemperatureService.ParseIdentity(Identity(), DiskNumber);
        Assert.Equal("Local device identity (not displayed)", parsed.ToString());
    }

    [Fact]
    public void Read_OnlyMappedSelectedDiskAndAllHandlesDisposed()
    {
        var fake = new Source();
        var result = Read(fake);
        Assert.Equal(WindowsDiskTemperatureStatus.Observed, result.Status);
        Assert.Equal((short)48, Assert.Single(result.Sensors).Celsius);
        Assert.Equal(1, fake.TemperatureReads);
        Assert.Equal(new[] { DiskNumber, DiskNumber }, fake.OpenedDisks);
        Assert.Equal(4, fake.Closed);
    }

    [Fact]
    public void Read_RejectsWrongVolumeOrUnmappedDiskBeforeQuery()
    {
        var fake = new Source();
        Assert.Equal(WindowsDiskTemperatureStatus.InvalidVolume,
            WindowsDiskTemperatureService.ReadFromSource(@"\\server\share", DiskNumber, fake).Status);
        Assert.Empty(fake.OpenedDisks);
        Assert.Equal(WindowsDiskTemperatureStatus.DeviceNotMapped,
            WindowsDiskTemperatureService.ReadFromSource(VolumeId, 17, fake).Status);
        Assert.Empty(fake.OpenedDisks);
        Assert.Equal(0, fake.TemperatureReads);
    }

    [Theory]
    [InlineData(WindowsStorageBus.NvmeOf)]
    [InlineData(WindowsStorageBus.Iscsi)]
    [InlineData(WindowsStorageBus.Virtual)]
    public void Read_UnsupportedBusNeverQueriesTemperature(WindowsStorageBus bus)
    {
        var fake = new Source { Bus = bus };
        Assert.Equal(WindowsDiskTemperatureStatus.IdentityUnavailable, Read(fake).Status);
        Assert.Equal(0, fake.TemperatureReads);
    }

    [Fact]
    public void Read_ExtentOrDeviceIdChangesDiscardAllEvidence()
    {
        var fake = new Source { ChangeExtentsAfterTemperature = true };
        Assert.Equal(WindowsDiskTemperatureStatus.Changed, Read(fake).Status);
        Assert.Equal(1, fake.TemperatureReads);
        fake = new Source { ChangeIdentityOnFreshOpen = true };
        var changed = Read(fake);
        Assert.Equal(WindowsDiskTemperatureStatus.Changed, changed.Status);
        Assert.Empty(changed.Sensors);
        Assert.Equal(1, fake.TemperatureReads);
        Assert.Equal(4, fake.Closed);
    }

    [Fact]
    public void Read_UnknownTemperatureDoesNotBecomeZero()
    {
        var fake = new Source { Sensors = [new(0, null)] };
        var result = Read(fake);
        Assert.Equal(WindowsDiskTemperatureStatus.SensorUnavailable, result.Status);
        Assert.Empty(result.Sensors);
    }

    [Fact]
    public void Read_CancelledDoesNotOpenAnyDevice()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var fake = new Source();
        Assert.Throws<OperationCanceledException>(() =>
            WindowsDiskTemperatureService.ReadFromSource(VolumeId, DiskNumber, fake, cts.Token));
        Assert.Equal(0, fake.Closed);
        Assert.Empty(fake.OpenedDisks);
    }

    [Fact]
    public void Diagnostics_RequiresExplicitRequestAndKeepsIndependentObservation()
    {
        var fake = new Source { Sensors = null, Health = WindowsNvmeHealthQueryTests.ParseFixture() };
        Assert.Null(Read(fake).Health);
        Assert.Equal(0, fake.HealthReads);
        var result = WindowsDiskTemperatureService.ReadFromSource(VolumeId, DiskNumber, fake, includeHealth: true);
        Assert.Equal(WindowsDiskTemperatureStatus.Observed, result.Status);
        Assert.NotNull(result.Health);
        Assert.Empty(result.Sensors);
        Assert.Equal(1, fake.HealthReads);
    }

    [Fact]
    public void Diagnostics_RejectsChangedMappingBeforeHealthAndChangedIdentityAfterHealth()
    {
        var fake = new Source { ChangeExtentsAfterTemperature = true, Health = WindowsNvmeHealthQueryTests.ParseFixture() };
        var changed = WindowsDiskTemperatureService.ReadFromSource(VolumeId, DiskNumber, fake, includeHealth: true);
        Assert.Equal(WindowsDiskTemperatureStatus.Changed, changed.Status);
        Assert.Null(changed.Health);
        Assert.Equal(0, fake.HealthReads);
        fake = new Source { ChangeIdentityOnFreshOpen = true, Health = WindowsNvmeHealthQueryTests.ParseFixture() };
        changed = WindowsDiskTemperatureService.ReadFromSource(VolumeId, DiskNumber, fake, includeHealth: true);
        Assert.Equal(WindowsDiskTemperatureStatus.Changed, changed.Status);
        Assert.Empty(changed.Sensors);
        Assert.Null(changed.Health);
        Assert.Equal(1, fake.HealthReads);
        Assert.Equal(4, fake.Closed);
    }

    [Theory]
    [InlineData(WindowsStorageBus.Sata)]
    [InlineData(WindowsStorageBus.Usb)]
    [InlineData(WindowsStorageBus.NvmeOf)]
    public void Diagnostics_NeverReadsNvmeLogOnOtherBuses(WindowsStorageBus bus)
    {
        var fake = new Source { Bus = bus };
        var result = WindowsDiskTemperatureService.ReadFromSource(VolumeId, DiskNumber, fake, includeHealth: true);
        Assert.Null(result.Health);
        Assert.Equal(0, fake.HealthReads);
    }

    private static WindowsDiskTemperatureObservation Read(Source fake) =>
        WindowsDiskTemperatureService.ReadFromSource(VolumeId, DiskNumber, fake);

    private sealed class Source : IWindowsTemperatureSource
    {
        public WindowsStorageBus Bus { get; set; } = WindowsStorageBus.Nvme;
        public bool ChangeExtentsAfterTemperature { get; set; }
        public bool ChangeIdentityOnFreshOpen { get; set; }
        public IReadOnlyList<WindowsDiskTemperatureSensor>? Sensors { get; set; } = [new(0, 48)];
        public WindowsNvmeHealth? Health { get; set; }
        public int HealthReads { get; private set; }
        public List<uint> OpenedDisks { get; } = [];
        public int Closed { get; private set; }
        public int TemperatureReads { get; private set; }
        public IWindowsTemperatureVolume? OpenVolume(string id) =>
            id == VolumeId ? new Volume(this) : null;
        public IWindowsTemperatureDisk? OpenDisk(uint number)
        {
            OpenedDisks.Add(number);
            return new Disk(this, number, ChangeIdentityOnFreshOpen && OpenedDisks.Count > 1 ? Guid.NewGuid() : DeviceId);
        }

        private sealed class Volume(Source source) : IWindowsTemperatureVolume
        {
            public WindowsTemperatureExtent[]? ReadExtents() =>
                [new(DiskNumber, source.ChangeExtentsAfterTemperature && source.TemperatureReads > 0 ? 8192 : 4096, 4096)];
            public void Dispose() => source.Closed++;
        }

        private sealed class Disk(Source source, uint number, Guid id) : IWindowsTemperatureDisk
        {
            public WindowsTemperatureIdentity? ReadIdentity() => new WindowsTemperatureIdentity(number, id);
            public WindowsStorageBus? ReadBus() => source.Bus;
            public IReadOnlyList<WindowsDiskTemperatureSensor>? ReadTemperature()
            {
                source.TemperatureReads++;
                return source.Sensors;
            }
            public WindowsNvmeHealth? ReadHealth() { source.HealthReads++; return source.Health; }
            public void Dispose() => source.Closed++;
        }
    }
}
