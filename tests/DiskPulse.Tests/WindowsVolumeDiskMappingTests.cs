using System.Buffers.Binary;
using System.Text;
using Cleaner;
using Xunit;

namespace Cleaner.Tests;

public sealed class WindowsVolumeDiskMappingTests
{
    private const string VolumeId = @"\\?\Volume{ad7c1565-5772-4c93-b4dd-400eba7a885b}\";

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"\\.\PhysicalDrive2")]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\")]
    [InlineData(@"\\?\Volume{ad7c1565-5772-4c93-b4dd-400eba7a885b}\..\file")]
    [InlineData(@"\\?\Volume{ad7c1565-5772-4c93-b4dd-400eba7a885b}\\")]
    public void InvalidPaths_AreRejectedWithoutOpeningDevice(string path)
    {
        var fake = new FakeSource(Extents(0));
        var result = WindowsVolumeDiskMappingService.ReadFromSource(path, fake);
        Assert.Equal(WindowsDiskMappingStatus.InvalidVolumeId, result.Status);
        Assert.Null(result.VolumeId);
        Assert.Empty(result.Disks);
        Assert.Empty(fake.VolumePaths);
        Assert.Empty(fake.RequestedDisks);
    }

    [Fact]
    public void SpannedVolume_DeduplicatesExtentsAndRetainsEachReportedDevice()
    {
        var fake = new FakeSource(Extents(7, 2, 7, 4));
        fake.Descriptors[2] = Descriptor(17, "Vendor A", "Model A");
        fake.Descriptors[4] = Descriptor(11, "Vendor B", "Model B");
        fake.Descriptors[7] = Descriptor(7, "Vendor C", "Model C");
        var result = WindowsVolumeDiskMappingService.ReadFromSource(VolumeId[..^1], fake);
        Assert.Equal(WindowsDiskMappingStatus.Mapped, result.Status);
        Assert.Equal(WindowsDiskMappingIssue.None, result.Issue);
        Assert.Equal(VolumeId, result.VolumeId);
        Assert.Equal(new uint[] { 2, 4, 7 }, result.Disks.Select(d => d.DiskNumber));
        Assert.Equal(new uint[] { 2, 4, 7 }, fake.RequestedDisks);
        Assert.Equal(new[] { VolumeId[..^1], VolumeId[..^1] }, fake.VolumePaths);
        Assert.Equal("Model A", result.Disks[0].Model);
        Assert.Equal(WindowsStorageBus.Nvme, result.Disks[0].Bus);
        Assert.Equal(WindowsStorageBus.Sata, result.Disks[1].Bus);
        Assert.Equal(WindowsStorageBus.Usb, result.Disks[2].Bus);
        Assert.All(result.Disks, disk => Assert.Null(disk.MediaKind));
        // Не храним буферы с необработанными полями устройства.
        Assert.All(fake.Descriptors.Values, buffer => Assert.All(buffer, value => Assert.Equal((byte)0, value)));
    }

    [Fact]
    public void MissingDescriptor_DoesNotDropMappedDiskOrGuess()
    {
        var fake = new FakeSource(Extents(0, 9));
        fake.Descriptors[0] = Descriptor(11, "", "Model");
        var result = WindowsVolumeDiskMappingService.ReadFromSource(VolumeId, fake);
        Assert.Equal(WindowsDiskMappingStatus.Partial, result.Status);
        Assert.Equal(WindowsDiskMappingIssue.DescriptorUnavailable, result.Issue);
        Assert.Equal(2, result.Disks.Count);
        Assert.Null(result.Disks[0].MediaKind);
        Assert.True(result.Disks[0].DescriptorAvailable);
        var unavailable = result.Disks[1];
        Assert.Equal(9U, unavailable.DiskNumber);
        Assert.False(unavailable.DescriptorAvailable);
        Assert.Null(unavailable.Vendor);
        Assert.Null(unavailable.Model);
        Assert.Null(unavailable.Bus);
        Assert.Null(unavailable.MediaKind);
    }

    [Fact]
    public void RemovedOrChangedVolume_DoesNotReturnStalePhysicalMetadata()
    {
        var fake = new FakeSource(Extents(1));
        fake.Descriptors[1] = Descriptor(17, "Vendor", "Model");
        fake.AfterExtents = Extents(2);
        var result = WindowsVolumeDiskMappingService.ReadFromSource(VolumeId, fake);
        Assert.Equal(WindowsDiskMappingStatus.Unavailable, result.Status);
        Assert.Equal(WindowsDiskMappingIssue.MappingChanged, result.Issue);
        Assert.Empty(result.Disks);
    }

    [Fact]
    public void ExtentParser_RejectsTruncationUnboundedCountAndInvalidRanges()
    {
        byte[] valid = Extents(0, 3);
        Assert.True(WindowsVolumeDiskMappingService.TryReadDiskNumbers(valid, out uint[] numbers));
        Assert.Equal(new uint[] { 0, 3 }, numbers);
        Assert.False(WindowsVolumeDiskMappingService.TryReadDiskNumbers(valid.AsSpan(0, valid.Length - 1), out _));
        var excessive = Extents(0);
        BinaryPrimitives.WriteUInt32LittleEndian(excessive, uint.MaxValue);
        Assert.False(WindowsVolumeDiskMappingService.TryReadDiskNumbers(excessive, out _));

        var invalidRange = Extents(0);
        BinaryPrimitives.WriteInt64LittleEndian(invalidRange.AsSpan(16), long.MaxValue);
        Assert.False(WindowsVolumeDiskMappingService.TryReadDiskNumbers(invalidRange, out _));

        uint[] many = Enumerable.Range(0, WindowsVolumeDiskMappingService.MaxDisks + 1).Select(i => (uint)i).ToArray();
        Assert.False(WindowsVolumeDiskMappingService.TryReadDiskNumbers(Extents(many), out _));
        Assert.False(WindowsVolumeDiskMappingService.TryReadDiskNumbers(Extents(uint.MaxValue), out _));
    }

    [Fact]
    public void DescriptorParser_RejectsOversizeAndDoesNotInterpretSerialAsModel()
    {
        var alias = Descriptor(99, "Vendor", "Product");
        uint serialOffset = BinaryPrimitives.ReadUInt32LittleEndian(alias.AsSpan(24));
        BinaryPrimitives.WriteUInt32LittleEndian(alias.AsSpan(16), serialOffset);
        var parsed = WindowsVolumeDiskMappingService.ParseDescriptor(1, alias);
        Assert.NotNull(parsed);
        Assert.Equal("Vendor", parsed!.Vendor);
        Assert.Null(parsed.Model);
        Assert.Null(parsed.Bus);
        Assert.Null(parsed.MediaKind);

        var truncated = Descriptor(11, "Vendor", "Product");
        Assert.Null(WindowsVolumeDiskMappingService.ParseDescriptor(1, truncated.AsSpan(0, truncated.Length - 1)));
        BinaryPrimitives.WriteUInt32LittleEndian(truncated.AsSpan(4), uint.MaxValue);
        Assert.Null(WindowsVolumeDiskMappingService.ParseDescriptor(1, truncated));

        var malformedText = Descriptor(17, "Vendor", "Product");
        uint modelOffset = BinaryPrimitives.ReadUInt32LittleEndian(malformedText.AsSpan(16));
        malformedText[(int)modelOffset] = 0xff;
        Assert.Null(WindowsVolumeDiskMappingService.ParseDescriptor(1, malformedText)!.Model);
    }

    [Fact]
    public void Cancellation_IsObservedBeforeAnySourceCall()
    {
        var fake = new FakeSource(Extents(1));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            WindowsVolumeDiskMappingService.ReadFromSource(VolumeId, fake, cts.Token));
        Assert.Empty(fake.VolumePaths);
        Assert.Empty(fake.RequestedDisks);
    }

    private static byte[] Extents(params uint[] numbers)
    {
        var data = new byte[8 + 24 * numbers.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)numbers.Length);
        for (int i = 0; i < numbers.Length; i++)
        {
            var span = data.AsSpan(8 + i * 24, 24);
            BinaryPrimitives.WriteUInt32LittleEndian(span, numbers[i]);
            BinaryPrimitives.WriteInt64LittleEndian(span[8..], i * 4096L);
            BinaryPrimitives.WriteInt64LittleEndian(span[16..], 4096);
        }
        return data;
    }

    private static byte[] Descriptor(uint bus, string vendor, string product)
    {
        var vendorBytes = Encoding.ASCII.GetBytes(vendor + "\0");
        var productBytes = Encoding.ASCII.GetBytes(product + "\0");
        var syntheticPrivateField = Encoding.ASCII.GetBytes("never expose this fixture\0");
        uint vendorOffset = 40;
        uint productOffset = vendorOffset + (uint)vendorBytes.Length;
        uint serialOffset = productOffset + (uint)productBytes.Length;
        var data = new byte[(int)serialOffset + syntheticPrivateField.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 40);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), vendorOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), productOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24), serialOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(28), bus);
        vendorBytes.CopyTo(data, (int)vendorOffset);
        productBytes.CopyTo(data, (int)productOffset);
        syntheticPrivateField.CopyTo(data, (int)serialOffset);
        return data;
    }

    // Ни в одном тесте не вызывается native source или реальный накопитель.
    private sealed class FakeSource(byte[] extents) : IWindowsDiskMetadataSource
    {
        public List<string> VolumePaths { get; } = [];
        public List<uint> RequestedDisks { get; } = [];
        public Dictionary<uint, byte[]> Descriptors { get; } = [];
        public byte[]? AfterExtents { get; set; }
        public WindowsMetadataBuffer? ReadExtents(string volumeDevicePath)
        {
            VolumePaths.Add(volumeDevicePath);
            byte[] data = VolumePaths.Count > 1 && AfterExtents is not null ? AfterExtents : extents;
            return new WindowsMetadataBuffer(data, data.Length);
        }

        public WindowsMetadataBuffer? ReadDescriptor(uint diskNumber)
        {
            RequestedDisks.Add(diskNumber);
            return Descriptors.TryGetValue(diskNumber, out var data)
                ? new WindowsMetadataBuffer(data, data.Length) : null;
        }
    }
}
