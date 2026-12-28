using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Cleaner;

/// <summary>Logical volume classification, not a physical media or SMART diagnosis.</summary>
public enum VolumeInventoryKind { Unknown, Fixed, Removable, Network, Optical, RamDisk }

public enum VolumeInventoryAvailability { Unknown, Available, Partial, Unavailable }

/// <summary>One observed logical volume or mount. Null means no reliable observation.</summary>
public sealed record VolumeInventoryEntry(
    string LogicalId,
    IReadOnlyList<string> MountPaths,
    string? Label,
    string? FileSystem,
    VolumeInventoryKind Kind,
    VolumeInventoryAvailability Availability,
    long? TotalBytes,
    long? FreeBytes,
    long? AvailableBytes,
    string? Source)
{
    public bool? FileSystemReadOnly { get; init; }
    public long? UsedBytes => TotalBytes is long total && FreeBytes is long free
        && total >= 0 && free >= 0 && free <= total ? total - free : null;
}

public sealed record VolumeInventorySnapshot(
    DateTimeOffset ObservedAt, IReadOnlyList<VolumeInventoryEntry> Volumes, bool Complete);

/// <summary>
/// Read-only inventory, intentionally separate from IStorageVolumeService. A discovered
/// removable/mounted volume never becomes a cleanup target through this service.
/// </summary>
public sealed class VolumeInventoryService
{
    internal const int MaximumVolumes = 2048;

    public VolumeInventorySnapshot Read(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
            return ReadWindows(cancellationToken);
        if (OperatingSystem.IsLinux())
            return ReadLinux(cancellationToken);
        return new(DateTimeOffset.Now, [], false);
    }

    [SupportedOSPlatform("windows")]
    private static VolumeInventorySnapshot ReadWindows(CancellationToken cancellationToken)
    {
        var entries = new List<VolumeInventoryEntry>();
        var mappedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new StringBuilder(1024);
        var handle = WindowsVolumeApi.FindFirstVolume(buffer, (uint)buffer.Capacity);
        var complete = handle != new IntPtr(-1);
        if (complete)
        {
            try
            {
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var logicalId = buffer.ToString();
                    if (entries.Count >= MaximumVolumes) { complete = false; break; }
                    var mounts = ReadWindowsMounts(logicalId, out var mountListKnown);
                    if (!mountListKnown) complete = false;
                    foreach (var mount in mounts) mappedRoots.Add(mount);
                    var root = mounts.FirstOrDefault() ?? logicalId;
                    var kind = MapDriveType(WindowsVolumeApi.GetDriveType(root));
                    // Query the stable volume GUID, not the folder mount. If a folder
                    // is unmounted during refresh, never report its parent disk instead.
                    entries.Add(ReadWindowsVolume(logicalId, mounts, logicalId, kind));
                    buffer.Clear();
                    if (!WindowsVolumeApi.FindNextVolume(handle, buffer, (uint)buffer.Capacity))
                    {
                        if (Marshal.GetLastWin32Error() != 18) complete = false; // ERROR_NO_MORE_FILES
                        break;
                    }
                } while (true);
            }
            finally
            {
                WindowsVolumeApi.FindVolumeClose(handle);
            }
        }

        // GetLogicalDrives also reports drive letters with no current media and mapped network
        // drives. Do not query network space or labels: they can block on remote transport.
        var mask = WindowsVolumeApi.GetLogicalDrives();
        if (mask == 0) complete = false;
        for (var index = 0; index < 26; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((mask & (1u << index)) == 0) continue;
            var root = $"{(char)('A' + index)}:\\";
            if (mappedRoots.Contains(root)) continue;
            if (entries.Count >= MaximumVolumes) { complete = false; break; }
            var kind = MapDriveType(WindowsVolumeApi.GetDriveType(root));
            entries.Add(ReadWindowsVolume(root, [root], root, kind));
        }

        return new(DateTimeOffset.Now, entries, complete);
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> ReadWindowsMounts(string volume, out bool known)
    {
        // MULTI_SZ contains all paths for one volume; never aggregate the same volume twice.
        var buffer = new char[1024];
        known = WindowsVolumeApi.GetVolumePathNames(volume, buffer, (uint)buffer.Length, out var required);
        if (!known && required > buffer.Length && required <= 65_536)
        {
            buffer = new char[(int)required];
            known = WindowsVolumeApi.GetVolumePathNames(volume, buffer, (uint)buffer.Length, out _);
        }
        return known ? ParseWindowsMountPaths(new string(buffer)) : [];
    }

    internal static IReadOnlyList<string> ParseWindowsMountPaths(string multiString) =>
        multiString.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    [SupportedOSPlatform("windows")]
    private static VolumeInventoryEntry ReadWindowsVolume(string id, IReadOnlyList<string> mounts,
        string root, VolumeInventoryKind kind)
    {
        if (!CanProbeWindowsKind(kind))
            return new(id, mounts, null, null, kind, VolumeInventoryAvailability.Unknown, null, null, null, null);

        // Empty removable/optical media must not display a Windows critical-error dialog.
        if (!WindowsVolumeApi.SetThreadErrorMode(1u /* SEM_FAILCRITICALERRORS */, out var oldMode))
            return new(id, mounts, null, null, kind, VolumeInventoryAvailability.Unknown, null, null, null, null);
        try
        {
            var label = new StringBuilder(1024);
            var format = new StringBuilder(256);
            var metadata = WindowsVolumeApi.GetVolumeInformation(root, label, (uint)label.Capacity,
                out _, out _, out var flags, format, (uint)format.Capacity);
            var space = WindowsVolumeApi.GetDiskFreeSpace(root, out var available, out var total, out var free);
            // The Windows API may report quota-aware total/available bytes. An inconsistent
            // total/free combination remains unknown rather than being clamped.
            var capacity = NormalizeCapacity(space ? Signed(total) : null, space ? Signed(free) : null,
                space ? Signed(available) : null);
            return new(id, mounts,
                metadata ? NonEmpty(label.ToString()) : null,
                metadata ? NonEmpty(format.ToString()) : null,
                kind, Availability(metadata, capacity.Total.HasValue && capacity.Free.HasValue),
                capacity.Total, capacity.Free, capacity.Available, null)
            { FileSystemReadOnly = WindowsReadOnlyFlag(metadata, flags) };
        }
        finally
        {
            WindowsVolumeApi.SetThreadErrorMode(oldMode, out _);
        }
    }

    internal static bool? WindowsReadOnlyFlag(bool metadata, uint flags) => metadata ? (flags & 0x00080000u) != 0 : null;

    private static long? Signed(ulong value) => value <= long.MaxValue ? (long)value : null;

    internal static bool CanProbeWindowsKind(VolumeInventoryKind kind) =>
        kind is VolumeInventoryKind.Fixed or VolumeInventoryKind.Removable or
            VolumeInventoryKind.Optical or VolumeInventoryKind.RamDisk;

    internal static VolumeInventoryKind MapDriveType(uint value) => value switch
    {
        2 => VolumeInventoryKind.Removable,
        3 => VolumeInventoryKind.Fixed,
        4 => VolumeInventoryKind.Network,
        5 => VolumeInventoryKind.Optical,
        6 => VolumeInventoryKind.RamDisk,
        _ => VolumeInventoryKind.Unknown
    };

    internal static VolumeInventoryAvailability Availability(bool metadata, bool capacity) =>
        metadata && capacity ? VolumeInventoryAvailability.Available :
        metadata || capacity ? VolumeInventoryAvailability.Partial : VolumeInventoryAvailability.Unavailable;

    internal static (long? Total, long? Free, long? Available) NormalizeCapacity(
        long? total, long? free, long? available)
    {
        if (total is not long validTotal || validTotal < 0) return (null, null, null);
        if (free is not long validFree || validFree < 0 || validFree > validTotal)
            return (validTotal, null, null);
        return (validTotal, validFree,
            available is long validAvailable && validAvailable >= 0 && validAvailable <= validFree
                ? validAvailable : null);
    }

    private static string? NonEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static readonly HashSet<string> VirtualFileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "proc", "sysfs", "tmpfs", "devtmpfs", "devpts", "cgroup", "cgroup2", "pstore",
        "securityfs", "debugfs", "tracefs", "fusectl", "configfs", "hugetlbfs", "mqueue",
        "bpf", "squashfs", "overlay", "autofs", "ramfs", "rpc_pipefs", "nfsd", "binfmt_misc",
        "efivarfs", "nsfs", "fuse.portal", "fuse.gvfsd-fuse", "fuse.lxcfs"
    };

    internal sealed record LinuxMount(string Id, string MountPath, string FileSystem, string Source, bool Ambiguous = false,
        bool? ReadOnly = null);

    /// <summary>Parse the current mount namespace without walking any directory or file.</summary>
    internal static IReadOnlyList<LinuxMount> ParseLinuxMountInfo(IEnumerable<string> lines)
    {
        var mounts = new Dictionary<string, LinuxMount>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var separator = Array.IndexOf(fields, "-");
            if (separator < 6 || separator + 3 >= fields.Length) continue;
            var root = UnescapeMountField(fields[4]);
            var format = fields[separator + 1];
            var source = UnescapeMountField(fields[separator + 2]);
            // /proc/self/mountinfo содержит отдельно опции mount и superblock.
            var readOnly = ParseLinuxReadOnly(fields[5], fields[separator + 3]);
            if (!root.StartsWith('/') || (root != "/" && (VirtualFileSystems.Contains(format) ||
                source.StartsWith("/dev/loop", StringComparison.Ordinal)))) continue;
            // Keep each mount point separate (bind mounts/subvolumes may overlap).
            // No totals are combined across these rows.
            if (mounts.TryGetValue(root, out var previous) &&
                (previous.Ambiguous || previous.FileSystem != format || previous.Source != source || previous.ReadOnly != readOnly))
            {
                // A stacked mount may shadow another. Do not guess its backing source.
                mounts[root] = new LinuxMount(fields[0], root, "", "", true);
            }
            else
            {
                mounts[root] = new LinuxMount(fields[0], root, format, source, ReadOnly: readOnly);
            }
            if (mounts.Count > MaximumVolumes) break;
        }
        return mounts.Values.ToArray();
    }

    internal static bool? ParseLinuxReadOnly(string mountOptions, string superOptions)
    {
        static bool? Mode(string options)
        {
            var values = options.Split(',');
            bool ro = values.Contains("ro", StringComparer.Ordinal), rw = values.Contains("rw", StringComparer.Ordinal);
            return ro == rw ? null : ro;
        }
        var mount = Mode(mountOptions);
        var super = Mode(superOptions);
        return mount.HasValue && super.HasValue ? mount.Value || super.Value : null;
    }

    private static string UnescapeMountField(string value) => value
        .Replace("\\040", " ", StringComparison.Ordinal)
        .Replace("\\011", "\t", StringComparison.Ordinal)
        .Replace("\\012", "\n", StringComparison.Ordinal)
        .Replace("\\134", "\\", StringComparison.Ordinal);

    internal static bool IsNetworkFileSystem(string format) =>
        format.Equals("nfs", StringComparison.OrdinalIgnoreCase) ||
        format.Equals("nfs4", StringComparison.OrdinalIgnoreCase) ||
        format.Equals("cifs", StringComparison.OrdinalIgnoreCase) ||
        format.Equals("smb3", StringComparison.OrdinalIgnoreCase) ||
        format.Equals("9p", StringComparison.OrdinalIgnoreCase) ||
        format.Equals("ceph", StringComparison.OrdinalIgnoreCase) ||
        format.Equals("glusterfs", StringComparison.OrdinalIgnoreCase) ||
        format.Equals("fuse.sshfs", StringComparison.OrdinalIgnoreCase) ||
        format.Equals("davfs", StringComparison.OrdinalIgnoreCase);

    internal static bool CanProbeLinuxMount(LinuxMount mount) =>
        !mount.Ambiguous && mount.Source.StartsWith("/dev/", StringComparison.Ordinal)
        && !IsNetworkFileSystem(mount.FileSystem)
        && !mount.FileSystem.Equals("fuse", StringComparison.OrdinalIgnoreCase)
        && !mount.FileSystem.StartsWith("fuse.", StringComparison.OrdinalIgnoreCase);

    private static VolumeInventorySnapshot ReadLinux(CancellationToken cancellationToken)
    {
        IReadOnlyList<LinuxMount> mounts;
        try
        {
            mounts = ParseLinuxMountInfo(File.ReadLines("/proc/self/mountinfo"));
        }
        catch (IOException) { return new(DateTimeOffset.Now, [], false); }
        catch (UnauthorizedAccessException) { return new(DateTimeOffset.Now, [], false); }

        var volumes = new List<VolumeInventoryEntry>();
        foreach (var mount in mounts.Take(MaximumVolumes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mount.Ambiguous)
            {
                volumes.Add(new(mount.Id, [mount.MountPath], null, null, VolumeInventoryKind.Unknown,
                    VolumeInventoryAvailability.Unknown, null, null, null, null));
                continue;
            }

            var remote = IsNetworkFileSystem(mount.FileSystem);
            var kind = remote ? VolumeInventoryKind.Network : VolumeInventoryKind.Unknown;
            // Only probe explicit local block-device mounts. Unknown/network/user-space
            // backends may block on transport; keep their observed mount metadata.
            if (!CanProbeLinuxMount(mount))
            {
                // Unknown FUSE and remote mounts can involve network/user-space calls.
                volumes.Add(new(mount.Id, [mount.MountPath], null, mount.FileSystem, kind,
                    VolumeInventoryAvailability.Unknown, null, null, null, mount.Source));
                continue;
            }

            try
            {
                var drive = new DriveInfo(mount.MountPath);
                if (!drive.IsReady)
                {
                    volumes.Add(new(mount.Id, [mount.MountPath], null, mount.FileSystem, kind,
                        VolumeInventoryAvailability.Partial, null, null, null, mount.Source)
                    { FileSystemReadOnly = mount.ReadOnly });
                    continue;
                }

                var capacity = NormalizeCapacity(drive.TotalSize, drive.TotalFreeSpace, drive.AvailableFreeSpace);
                volumes.Add(new(mount.Id, [mount.MountPath], null, mount.FileSystem, kind,
                    Availability(true, capacity.Total.HasValue && capacity.Free.HasValue),
                    capacity.Total, capacity.Free, capacity.Available, mount.Source)
                { FileSystemReadOnly = mount.ReadOnly });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                volumes.Add(new(mount.Id, [mount.MountPath], null, mount.FileSystem, kind,
                    VolumeInventoryAvailability.Partial, null, null, null, mount.Source)
                    { FileSystemReadOnly = mount.ReadOnly });
            }
        }
        return new(DateTimeOffset.Now, volumes, mounts.Count <= MaximumVolumes);
    }

    [SupportedOSPlatform("windows")]
    private static class WindowsVolumeApi
    {
        [DllImport("kernel32.dll", EntryPoint = "FindFirstVolumeW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        internal static extern IntPtr FindFirstVolume(StringBuilder volume, uint capacity);

        [DllImport("kernel32.dll", EntryPoint = "FindNextVolumeW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool FindNextVolume(IntPtr handle, StringBuilder volume, uint capacity);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool FindVolumeClose(IntPtr handle);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNamesForVolumeNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetVolumePathNames(string volume, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 2)] char[] paths, uint capacity, out uint required);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        internal static extern uint GetLogicalDrives();

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetThreadErrorMode(uint mode, out uint oldMode);

        [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern uint GetDriveType(string root);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetVolumeInformation(string root, StringBuilder label, uint labelCapacity,
            out uint serial, out uint maximumComponentLength, out uint flags,
            StringBuilder fileSystem, uint fileSystemCapacity);

        [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetDiskFreeSpace(string root, out ulong callerAvailable, out ulong total, out ulong free);
    }
}
