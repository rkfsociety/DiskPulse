using Xunit;

namespace Cleaner.Tests;

public sealed class VolumeInventoryServiceTests
{
    [Fact]
    public void WindowsMountPaths_KeepFolderMountAndOneLetterPerLogicalVolume()
    {
        var roots = VolumeInventoryService.ParseWindowsMountPaths("C:\\\0c:\\\0C:\\Data\\Mounted\\\0\0");
        Assert.Equal(new[] { "C:\\", "C:\\Data\\Mounted\\" }, roots);
        Assert.Empty(VolumeInventoryService.ParseWindowsMountPaths("\0\0"));
    }

    [Theory]
    [InlineData(0, VolumeInventoryKind.Unknown)]
    [InlineData(1, VolumeInventoryKind.Unknown)]
    [InlineData(2, VolumeInventoryKind.Removable)]
    [InlineData(3, VolumeInventoryKind.Fixed)]
    [InlineData(4, VolumeInventoryKind.Network)]
    [InlineData(5, VolumeInventoryKind.Optical)]
    [InlineData(6, VolumeInventoryKind.RamDisk)]
    public void WindowsDriveType_IsLogicalClassification(int value, VolumeInventoryKind expected)
    {
        Assert.Equal(expected, VolumeInventoryService.MapDriveType((uint)value));
    }

    [Fact]
    public void Capacity_DoesNotInventValuesOrClampInvalidMeasurements()
    {
        var measured = VolumeInventoryService.NormalizeCapacity(100, 25, 20);
        Assert.Equal((100L, 25L, 20L), (measured.Total!.Value, measured.Free!.Value, measured.Available!.Value));
        var entry = new VolumeInventoryEntry("a", [], null, null, VolumeInventoryKind.Unknown,
            VolumeInventoryAvailability.Available, measured.Total, measured.Free, measured.Available, null);
        Assert.Equal<long?>(75L, entry.UsedBytes);
        Assert.Null((entry with { FreeBytes = 101 }).UsedBytes);
        Assert.Null(VolumeInventoryService.NormalizeCapacity(null, 10, 10).Total);
        Assert.Null(VolumeInventoryService.NormalizeCapacity(100, 110, 10).Free);
        Assert.Null(VolumeInventoryService.NormalizeCapacity(100, 20, -1).Available);
        Assert.Null(VolumeInventoryService.NormalizeCapacity(100, 20, 21).Available);
        Assert.Equal<long?>(0L, VolumeInventoryService.NormalizeCapacity(0, 0, 0).Free);
    }

    [Fact]
    public void LinuxMountInventory_IncludesBootAndRemovableButNotPseudoFileSystems()
    {
        string[] lines =
        [
            "21 1 8:2 / / rw - ext4 /dev/sda2 rw",
            "22 21 8:1 / /boot/efi rw - vfat /dev/sda1 rw",
            "23 21 8:3 / /run/media/user/My\\040Disk rw - exfat /dev/sdb1 rw",
            "24 21 0:1 / /proc rw - proc proc rw",
            "25 21 0:2 / /run rw - tmpfs tmpfs rw",
            "26 21 0:3 / /snap/pkg ro - squashfs /dev/loop0 ro",
            "27 21 0:4 / /mnt/share rw - cifs //server/share rw",
            "28 21 8:2 /folder /mnt/bind rw - ext4 /dev/sda2 rw",
            "29 21 8:2 /folder /mnt/bind rw - ext4 /dev/sda2 rw",
            "malformed"
        ];
        var mounts = VolumeInventoryService.ParseLinuxMountInfo(lines);
        Assert.Equal(5, mounts.Count);
        Assert.Contains(mounts, volume => volume.MountPath == "/boot/efi" && volume.FileSystem == "vfat");
        Assert.Contains(mounts, volume => volume.MountPath == "/run/media/user/My Disk");
        Assert.Contains(mounts, volume => volume.MountPath == "/mnt/share" &&
            VolumeInventoryService.IsNetworkFileSystem(volume.FileSystem));
        Assert.Single(mounts.Where(volume => volume.MountPath == "/mnt/bind"));
        Assert.DoesNotContain(mounts, volume => volume.MountPath == "/proc");
    }

    [Fact]
    public void LinuxStackedMounts_DoNotGuessTheBackingSource()
    {
        var mount = Assert.Single(VolumeInventoryService.ParseLinuxMountInfo(
            ["21 1 8:2 / /mnt/data rw - ext4 /dev/sda2 rw",
             "22 1 8:3 / /mnt/data rw - xfs /dev/sda3 rw"]));
        Assert.True(mount.Ambiguous);
        Assert.Equal("", mount.FileSystem);
        Assert.Equal("", mount.Source);
    }

    [Fact]
    public void CapacityProbe_IsLimitedToExplicitLocalBackend()
    {
        Assert.False(VolumeInventoryService.CanProbeWindowsKind(VolumeInventoryKind.Network));
        Assert.False(VolumeInventoryService.CanProbeWindowsKind(VolumeInventoryKind.Unknown));
        Assert.True(VolumeInventoryService.CanProbeWindowsKind(VolumeInventoryKind.Fixed));
        Assert.True(VolumeInventoryService.CanProbeLinuxMount(new("1", "/mnt/data", "ext4", "/dev/sda1")));
        Assert.False(VolumeInventoryService.CanProbeLinuxMount(new("2", "/mnt/net", "cifs", "//host/share")));
        Assert.False(VolumeInventoryService.CanProbeLinuxMount(new("3", "/mnt/fuse", "fuse.sshfs", "/dev/fuse")));
        Assert.False(VolumeInventoryService.CanProbeLinuxMount(new("4", "/mnt/unknown", "unknown", "server:share")));
        Assert.False(VolumeInventoryService.CanProbeLinuxMount(new("5", "/mnt/stack", "ext4", "/dev/sda1", true)));
    }

    [Theory]
    [InlineData(true, 0x80000, true)]
    [InlineData(true, 0, false)]
    [InlineData(false, 0x80000, null)]
    public void WindowsReadOnlyUsesOnlySuccessfulFlag(bool observed, int flags, bool? expected) =>
        Assert.Equal(expected, VolumeInventoryService.WindowsReadOnlyFlag(observed, (uint)flags));

    [Theory]
    [InlineData("ro,nosuid", "rw", true)]
    [InlineData("rw", "ro,errors=remount-ro", true)]
    [InlineData("rw", "rw", false)]
    [InlineData("ro,rw", "rw", null)]
    [InlineData("noexec", "rw", null)]
    [InlineData("rw", "unknown", null)]
    public void LinuxReadOnlyUsesBothExplicitMountAndSuperblockFlags(string mount, string super, bool? expected) =>
        Assert.Equal(expected, VolumeInventoryService.ParseLinuxReadOnly(mount, super));

    [Fact]
    public void LinuxStackedConflictingModeDoesNotGuessWritable()
    {
        var mount = Assert.Single(VolumeInventoryService.ParseLinuxMountInfo(
            ["21 1 8:2 / /mnt/data ro - ext4 /dev/sda2 rw",
             "22 1 8:2 / /mnt/data rw - ext4 /dev/sda2 rw"]));
        Assert.True(mount.Ambiguous);
        Assert.Null(mount.ReadOnly);
        Assert.False(VolumeInventoryService.CanProbeLinuxMount(mount));
    }

    [Fact]
    public void ACancelledInventoryNeverStarts()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => new VolumeInventoryService().Read(cts.Token));
    }
}
