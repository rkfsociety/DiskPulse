using Cleaner;
using Xunit;

namespace Cleaner.Tests;

public sealed class LinuxVolumeDiskMappingTests
{
    private static LinuxBlockDeviceNumber Dev(uint major, uint minor) => new(major, minor);
    private const string MountId = "42";
    private const string MountPath = "/mnt/data";

    private static string Mount(LinuxBlockDeviceNumber device, string path = MountPath,
        string id = MountId, string fileSystem = "ext4", string source = "/dev/mapper/data") =>
        $"{id} 1 {device} / {path} rw,relatime - {fileSystem} {source} rw";

    private static LinuxBlockNode Leaf(LinuxBlockDeviceNumber device, string name, bool? rotational = null,
        string? model = null, string? transport = null, string? subsystem = null, ulong? sequence = null) =>
        new(device, "/sys/devices/fixture/" + name, sequence, true, null, [], true, name, model,
            transport, subsystem, rotational);

    private static LinuxBlockNode Partition(LinuxBlockDeviceNumber device, LinuxBlockDeviceNumber parent) =>
        new(device, "/sys/devices/fixture/" + device, null, true, parent, [], false, null, null, null, null, null);

    private static LinuxBlockNode Mapper(LinuxBlockDeviceNumber device, params LinuxBlockDeviceNumber[] slaves) =>
        new(device, "/sys/devices/virtual/block/" + device, null, true, null, slaves, false, null, null, null, null, null);

    [Fact]
    public void Partition_UsesVerifiedParentInsteadOfDeviceNameGuess()
    {
        var partition = Dev(8, 17);
        var parent = Dev(8, 16);
        var source = new FakeSource(Mount(partition));
        source.Nodes[partition] = Partition(partition, parent);
        source.Nodes[parent] = Leaf(parent, "fixtureDisk", rotational: true, model: "Kernel model A",
            transport: null, subsystem: "scsi", sequence: 7);

        var result = LinuxVolumeDiskMappingService.ReadFromSource(MountId, MountPath, source);
        Assert.Equal(LinuxDiskMappingStatus.Mapped, result.Status);
        Assert.Equal(partition, result.MountedDevice);
        var disk = Assert.Single(result.Disks);
        Assert.Equal(parent, disk.DeviceNumber);
        Assert.Equal("fixtureDisk", disk.KernelName);
        Assert.Equal("Kernel model A", disk.Model);
        Assert.Equal("scsi", disk.KernelSubsystem);
        Assert.Null(disk.Transport); // SCSI does not imply SATA or USB.
        Assert.True(disk.Rotational);
    }

    [Fact]
    public void Mapper_TraversesAllSlavesDeduplicatesAndKeepsKernelMetadataNullable()
    {
        var dm = Dev(253, 0);
        var nested = Dev(253, 1);
        var firstPartition = Dev(8, 1);
        var first = Dev(8, 0);
        var second = Dev(259, 0);
        var source = new FakeSource(Mount(dm));
        source.Nodes[dm] = Mapper(dm, firstPartition, nested, firstPartition);
        source.Nodes[nested] = Mapper(nested, second, first);
        source.Nodes[firstPartition] = Partition(firstPartition, first);
        source.Nodes[first] = Leaf(first, "one");
        source.Nodes[second] = Leaf(second, "two", false, "Reported model", "pcie", "nvme");

        var result = LinuxVolumeDiskMappingService.ReadFromSource(MountId, MountPath, source);
        Assert.Equal(LinuxDiskMappingStatus.Mapped, result.Status);
        Assert.Equal(new[] { first, second }, result.Disks.Select(d => d.DeviceNumber));
        Assert.Null(result.Disks[0].Rotational);
        Assert.Null(result.Disks[0].Model);
        Assert.Null(result.Disks[0].Transport);
        Assert.False(result.Disks[1].Rotational);
        Assert.Equal("pcie", result.Disks[1].Transport);
        Assert.Equal("nvme", result.Disks[1].KernelSubsystem);
        // Each identity is read exactly twice including revalidation.
        Assert.All(source.NodeCalls.GroupBy(number => number), group => Assert.Equal(2, group.Count()));
    }

    [Fact]
    public void CycleOrUnavailableSlave_KeepsOnlyVerifiedLeavesWithPartialStatus()
    {
        var root = Dev(253, 0);
        var nested = Dev(253, 1);
        var physical = Dev(8, 0);
        var missing = Dev(8, 16);
        var source = new FakeSource(Mount(root));
        source.Nodes[root] = Mapper(root, physical, nested, missing);
        source.Nodes[nested] = Mapper(nested, root);
        source.Nodes[physical] = Leaf(physical, "verified");
        var result = LinuxVolumeDiskMappingService.ReadFromSource(MountId, MountPath, source);
        Assert.Equal(LinuxDiskMappingStatus.Partial, result.Status);
        Assert.Equal(LinuxDiskMappingIssue.TopologyIncomplete, result.Issue);
        Assert.Equal(physical, Assert.Single(result.Disks).DeviceNumber);
        Assert.True(source.NodeCalls.Count <= 2 * LinuxVolumeDiskMappingService.MaximumNodes);
    }

    [Fact]
    public void VirtualLeafAndDepthLimit_CannotBecomeFakePhysicalDisk()
    {
        var root = Dev(7, 0);
        var source = new FakeSource(Mount(root, source: "/dev/loop0"));
        source.Nodes[root] = Mapper(root);
        var result = LinuxVolumeDiskMappingService.ReadFromSource(MountId, MountPath, source);
        Assert.Equal(LinuxDiskMappingStatus.Unavailable, result.Status);
        Assert.Empty(result.Disks);

        var deep = Dev(253, 0);
        var chain = new FakeSource(Mount(deep));
        for (uint i = 0; i < 50; i++)
            chain.Nodes[Dev(253, i)] = Mapper(Dev(253, i), Dev(253, i + 1));
        chain.Nodes[Dev(253, 50)] = Leaf(Dev(253, 50), "unreachable");
        result = LinuxVolumeDiskMappingService.ReadFromSource(MountId, MountPath, chain);
        Assert.Equal(LinuxDiskMappingStatus.Unavailable, result.Status);
        Assert.Empty(result.Disks);
        Assert.True(chain.NodeCalls.Count <= 2 * (LinuxVolumeDiskMappingService.MaximumDepth + 1));
    }

    [Theory]
    [InlineData("nfs4", "/dev/not-local")]
    [InlineData("fuse.somefs", "/dev/not-local")]
    [InlineData("btrfs", "/dev/not-necessarily-single")]
    [InlineData("ext4", "none")]
    public void FilesystemOrSourceWithoutVerifiedBlockSemantics_IsUnavailable(string fileSystem, string sourceName)
    {
        var fake = new FakeSource(Mount(Dev(8, 0), fileSystem: fileSystem, source: sourceName));
        var result = LinuxVolumeDiskMappingService.ReadFromSource(MountId, MountPath, fake);
        Assert.Equal(LinuxDiskMappingStatus.Unavailable, result.Status);
        Assert.Equal(LinuxDiskMappingIssue.NonBlockMount, result.Issue);
        Assert.Empty(fake.NodeCalls);
    }

    [Fact]
    public void MountNamespaceIdentityAndAmbiguity_RejectWrongOrShadowedMount()
    {
        var fake = new FakeSource(Mount(Dev(8, 0), id: "99"));
        var result = LinuxVolumeDiskMappingService.ReadFromSource(MountId, MountPath, fake);
        Assert.Equal(LinuxDiskMappingIssue.MountUnavailable, result.Issue);
        Assert.Empty(fake.NodeCalls);

        fake = new FakeSource(Mount(Dev(8, 0)), Mount(Dev(8, 16), id: "99"));
        result = LinuxVolumeDiskMappingService.ReadFromSource(MountId, MountPath, fake);
        Assert.Equal(LinuxDiskMappingIssue.AmbiguousMount, result.Issue);
        Assert.Empty(fake.NodeCalls);
    }

    [Fact]
    public void MountEscapesAreDecodedExactlyOnce()
    {
        Assert.Equal("/mnt/a b", LinuxVolumeDiskMappingService.DecodeMountField(@"/mnt/a\040b"));
        Assert.Equal(@"/mnt/a\040b", LinuxVolumeDiskMappingService.DecodeMountField(@"/mnt/a\134040b"));
        Assert.Null(LinuxVolumeDiskMappingService.DecodeMountField(@"/mnt/a\999b"));
        var fake = new FakeSource(Mount(Dev(8, 0), path: @"/mnt/a\040b"));
        fake.Nodes[Dev(8, 0)] = Leaf(Dev(8, 0), "fixture");
        var result = LinuxVolumeDiskMappingService.ReadFromSource(MountId, "/mnt/a b", fake);
        Assert.Equal(LinuxDiskMappingStatus.Mapped, result.Status);
    }

    [Fact]
    public void ChangedMountOrReusedDiskSequence_DropsStaleMapping()
    {
        var number = Dev(8, 0);
        var fake = new FakeSource(Mount(number));
        fake.Nodes[number] = Leaf(number, "fixture", sequence: 7);
        fake.AfterMounts = [Mount(Dev(8, 16))];
        var result = LinuxVolumeDiskMappingService.ReadFromSource(MountId, MountPath, fake);
        Assert.Equal(LinuxDiskMappingIssue.TopologyChanged, result.Issue);
        Assert.Empty(result.Disks);

        fake = new FakeSource(Mount(number));
        fake.Nodes[number] = Leaf(number, "fixture", sequence: 7);
        fake.AfterNodes[number] = Leaf(number, "fixture", sequence: 8);
        result = LinuxVolumeDiskMappingService.ReadFromSource(MountId, MountPath, fake);
        Assert.Equal(LinuxDiskMappingIssue.TopologyChanged, result.Issue);
        Assert.Empty(result.Disks);
    }

    [Fact]
    public void CancellationAndInvalidRequestDoNotAccessSource()
    {
        var fake = new FakeSource(Mount(Dev(8, 0)));
        var result = LinuxVolumeDiskMappingService.ReadFromSource("invalid", MountPath, fake);
        Assert.Equal(LinuxDiskMappingStatus.InvalidMount, result.Status);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            LinuxVolumeDiskMappingService.ReadFromSource(MountId, MountPath, fake, cts.Token));
        Assert.Equal(0, fake.MountReads);
        Assert.Empty(fake.NodeCalls);
    }

    private sealed class FakeSource(params string[] mounts) : ILinuxBlockMappingSource
    {
        public Dictionary<LinuxBlockDeviceNumber, LinuxBlockNode> Nodes { get; } = [];
        public Dictionary<LinuxBlockDeviceNumber, LinuxBlockNode?> AfterNodes { get; } = [];
        public List<LinuxBlockDeviceNumber> NodeCalls { get; } = [];
        public string[]? AfterMounts { get; set; }
        public int MountReads { get; private set; }

        public IReadOnlyList<string>? ReadMountInfo(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MountReads++;
            return MountReads > 1 && AfterMounts is not null ? AfterMounts : mounts;
        }

        public LinuxBlockNode? ReadNode(LinuxBlockDeviceNumber number, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            NodeCalls.Add(number);
            return MountReads > 1 && AfterNodes.TryGetValue(number, out var updated) ? updated :
                Nodes.GetValueOrDefault(number);
        }
    }
}
