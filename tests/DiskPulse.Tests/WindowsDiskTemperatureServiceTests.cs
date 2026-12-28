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
        Assert.Null(result.StableHistoryKey); // флаг PAGE83 отсутствует, история запрещена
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

    [Fact]
    public void Diagnostics_HistoryKeyRequiresStablePage83Identity()
    {
        var fake = new Source { Page83 = true, Health = WindowsNvmeHealthQueryTests.ParseFixture() };
        var first = WindowsDiskTemperatureService.ReadFromSource(VolumeId, DiskNumber, fake, includeHealth: true);
        Assert.NotNull(first.StableHistoryKey);
        Assert.Equal(64, first.StableHistoryKey.Length);
        Assert.DoesNotContain(DeviceId.ToString("D"), first.StableHistoryKey);
        var movedIdentity = new WindowsTemperatureIdentity(9, DeviceId, true);
        Assert.Equal(first.StableHistoryKey, movedIdentity.HistoryKey); // номер диска не участвует
        Assert.Null(new WindowsTemperatureIdentity(9, DeviceId).HistoryKey);
        Assert.NotEqual(first.StableHistoryKey, new WindowsTemperatureIdentity(9, Guid.NewGuid(), true).HistoryKey);
        fake = new Source { Page83 = true, Health = WindowsNvmeHealthQueryTests.ParseFixture(), ChangeIdentityOnFreshOpen = true };
        Assert.Null(WindowsDiskTemperatureService.ReadFromSource(VolumeId, DiskNumber, fake, includeHealth: true).StableHistoryKey);
    }

    [Theory]
    [InlineData(WindowsStorageBus.Ata)]
    [InlineData(WindowsStorageBus.Sata)]
    public void Diagnostics_AtaUsesOnlyDocumentedFailurePrediction(WindowsStorageBus bus)
    {
        var fake = new Source { Bus = bus, Predict = false };
        Assert.Null(Read(fake).PredictFailure);
        Assert.Equal(0, fake.PredictReads);
        var result = WindowsDiskTemperatureService.ReadFromSource(VolumeId, DiskNumber, fake, includeHealth: true);
        Assert.Equal(WindowsDiskTemperatureStatus.Observed, result.Status);
        Assert.Equal<bool?>(false, result.PredictFailure);
        Assert.Null(result.Health);
        Assert.Null(result.StableHistoryKey);
        Assert.Equal(0, fake.TemperatureReads);
        Assert.Equal(0, fake.HealthReads);
        Assert.Equal(1, fake.PredictReads);
    }

    [Fact]
    public void PredictFailureParser_UsesOnlyDocumentedStatusAndExactBounds()
    {
        var data = new byte[516];
        data.AsSpan(4).Fill(255);
        Assert.Equal<bool?>(false, WindowsDiskTemperatureService.ParsePredictFailure(data));
        BinaryPrimitives.WriteUInt32LittleEndian(data, 7);
        Assert.Equal<bool?>(true, WindowsDiskTemperatureService.ParsePredictFailure(data));
        Assert.Null(WindowsDiskTemperatureService.ParsePredictFailure(data.AsSpan(0,515)));
        Assert.Null(WindowsDiskTemperatureService.ParsePredictFailure(new byte[517]));
        var fake = new Source { Bus = WindowsStorageBus.Sata, Predict = true, ChangeIdentityOnFreshOpen = true };
        Assert.Null(WindowsDiskTemperatureService.ReadFromSource(VolumeId, DiskNumber, fake, includeHealth: true).PredictFailure);
        fake = new Source { Bus = WindowsStorageBus.Usb, Predict = true };
        Assert.Null(WindowsDiskTemperatureService.ReadFromSource(VolumeId, DiskNumber, fake, includeHealth: true).PredictFailure);
        Assert.Equal(0, fake.PredictReads);
    }
    
    [Fact]
    public void VolumeDirtyFlag_UsesOnlyExpectedBitsAndExactSize()
    {
        var data = new byte[4];
        Assert.Equal<bool?>(false, WindowsDiskTemperatureService.ParseDirtyFlag(data));
        data[0] = 1;
        Assert.Equal<bool?>(true, WindowsDiskTemperatureService.ParseDirtyFlag(data));
        data[0] = 2;
        Assert.Null(WindowsDiskTemperatureService.ParseDirtyFlag(data));
        Assert.Null(WindowsDiskTemperatureService.ParseDirtyFlag(data.AsSpan(0, 3)));
        Assert.Null(WindowsDiskTemperatureService.ParseDirtyFlag(new byte[5]));
    }

    [Fact]
    public void VolumeDirtyFlag_RechecksBothMountedVolumeAliasAndSerial()
    {
        var source = new Source { Dirty = true, VolumeSerial = 42 };
        var observed = WindowsDiskTemperatureService.ReadVolumeStateFromSource(VolumeId, source);
        Assert.Equal<bool?>(true, observed.Dirty);
        Assert.Equal(1, source.DirtyReads);
        Assert.Equal(2, source.Closed);
        Assert.Empty(source.OpenedDisks);

        source = new Source { Dirty = false, VolumeSerial = 42 };
        Assert.Equal<bool?>(false, WindowsDiskTemperatureService.ReadVolumeStateFromSource(VolumeId, source).Dirty);
        source = new Source { Dirty = true, VolumeSerial = 42, ChangeVolumeSerialOnFreshOpen = true };
        Assert.Null(WindowsDiskTemperatureService.ReadVolumeStateFromSource(VolumeId, source).Dirty);
        source = new Source { Dirty = true, VolumeSerial = 42, ChangeExtentsAfterDirty = true };
        Assert.Null(WindowsDiskTemperatureService.ReadVolumeStateFromSource(VolumeId, source).Dirty);
        source = new Source { Dirty = true, VolumeSerial = null };
        Assert.Null(WindowsDiskTemperatureService.ReadVolumeStateFromSource(VolumeId, source).Dirty);
        Assert.Equal(0, source.DirtyReads);
        source = new Source { Dirty = true, VolumeSerial = 42 };
        Assert.Null(WindowsDiskTemperatureService.ReadVolumeStateFromSource(@"\\server\share", source).Dirty);
        Assert.Equal(0, source.DirtyReads);
        Assert.Null(WindowsDiskTemperatureService.ReadVolumeStateFromSource(@"C:\", source).Dirty);
        Assert.Equal(0, source.DirtyReads);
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
        public bool Page83 { get; set; }
        public bool? Predict { get; set; }
        public bool? Dirty { get; set; }
        public uint? VolumeSerial { get; set; }
        public int DirtyReads { get; private set; }
        public bool ChangeExtentsAfterDirty { get; set; }
        public bool ChangeVolumeSerialOnFreshOpen { get; set; }
        public int OpenedVolumes { get; private set; }
        public int PredictReads { get; private set; }
        public int HealthReads { get; private set; }
        public List<uint> OpenedDisks { get; } = [];
        public int Closed { get; private set; }
        public int TemperatureReads { get; private set; }
        public IWindowsTemperatureVolume? OpenVolume(string id)
        {
            if (id != VolumeId) return null;
            OpenedVolumes++;
            return new Volume(this, ChangeVolumeSerialOnFreshOpen && OpenedVolumes > 1 ? 99u : VolumeSerial);
        }
        public IWindowsTemperatureDisk? OpenDisk(uint number)
        {
            OpenedDisks.Add(number);
            return new Disk(this, number, ChangeIdentityOnFreshOpen && OpenedDisks.Count > 1 ? Guid.NewGuid() : DeviceId);
        }

        private sealed class Volume(Source source, uint? serial) : IWindowsTemperatureVolume
        {
            public WindowsTemperatureExtent[]? ReadExtents() =>
                [new(DiskNumber, (source.ChangeExtentsAfterTemperature && source.TemperatureReads > 0 || source.ChangeExtentsAfterDirty && source.DirtyReads > 0) ? 8192 : 4096, 4096)];
            public uint? ReadFileSystemSerial() => serial;
            public bool? ReadDirty() { source.DirtyReads++; return source.Dirty; }
            public void Dispose() => source.Closed++;
        }

        private sealed class Disk(Source source, uint number, Guid id) : IWindowsTemperatureDisk
        {
            public WindowsTemperatureIdentity? ReadIdentity() => new WindowsTemperatureIdentity(number, id, source.Page83);
            public WindowsStorageBus? ReadBus() => source.Bus;
            public IReadOnlyList<WindowsDiskTemperatureSensor>? ReadTemperature()
            {
                source.TemperatureReads++;
                return source.Sensors;
            }
            public WindowsNvmeHealth? ReadHealth() { source.HealthReads++; return source.Health; }
            public bool? ReadPredictFailure() { source.PredictReads++; return source.Predict; }
            public void Dispose() => source.Closed++;
        }
    }
}
