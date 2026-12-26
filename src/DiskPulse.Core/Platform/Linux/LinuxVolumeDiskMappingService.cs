using System.Globalization;
using System.Text;

namespace Cleaner;

public enum LinuxDiskMappingStatus { Mapped, Partial, Unavailable, Unsupported, InvalidMount }
public enum LinuxDiskMappingIssue { None, MountUnavailable, AmbiguousMount, NonBlockMount, TopologyIncomplete, TopologyChanged }

/// <summary>Kernel device number is a snapshot identifier, not a serial number.</summary>
public readonly record struct LinuxBlockDeviceNumber(uint Major, uint Minor)
{
    public override string ToString() => FormattableString.Invariant($"{Major}:{Minor}");

    internal static bool TryParse(string? value, out LinuxBlockDeviceNumber number)
    {
        number = default;
        if (value is null) return false;
        int split = value.IndexOf(':');
        if (split <= 0 || !uint.TryParse(value.AsSpan(0, split), NumberStyles.None, CultureInfo.InvariantCulture, out uint major) ||
            !uint.TryParse(value.AsSpan(split + 1), NumberStyles.None, CultureInfo.InvariantCulture, out uint minor))
            return false;
        number = new(major, minor);
        return true;
    }
}

/// <summary>Reported kernel leaf, not guaranteed to be an underlying physical spindle.</summary>
public sealed record LinuxPhysicalDiskInfo(
    LinuxBlockDeviceNumber DeviceNumber, string? KernelName, string? Model,
    string? Transport, string? KernelSubsystem, bool? Rotational);

public sealed record LinuxVolumeDiskMapping(
    string? LogicalId, LinuxBlockDeviceNumber? MountedDevice,
    LinuxDiskMappingStatus Status, LinuxDiskMappingIssue Issue,
    IReadOnlyList<LinuxPhysicalDiskInfo> Disks);

/// <summary>
/// Read-only mapping for an observed mount in the current Linux mount namespace.
/// No filesystem walk, shell, elevation, serial data or device-file access.
/// </summary>
public sealed class LinuxVolumeDiskMappingService
{
    internal const int MaximumNodes = 128;
    internal const int MaximumDepth = 16;
    internal const int MaximumSlaves = 64;
    internal const int MaximumMounts = 16_384;
    internal const int MaximumMountLine = 65_536;
    private const int MaximumMountPath = 4096;

    public Task<LinuxVolumeDiskMapping> ReadAsync(string? logicalId, string? mountPath,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(logicalId, mountPath, cancellationToken), cancellationToken);

    public LinuxVolumeDiskMapping Read(string? logicalId, string? mountPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidRequest(logicalId, mountPath))
            return Failure(null, null, LinuxDiskMappingStatus.InvalidMount);
        if (!OperatingSystem.IsLinux())
            return Failure(logicalId, null, LinuxDiskMappingStatus.Unsupported);
        return ReadFromSource(logicalId, mountPath, new LinuxSysfsBlockSource(), cancellationToken);
    }

    private static bool ValidRequest(string? logicalId, string? mountPath) =>
        uint.TryParse(logicalId, NumberStyles.None, CultureInfo.InvariantCulture, out uint id) && id != 0 &&
        mountPath is { Length: > 0 and <= MaximumMountPath } && mountPath[0] == '/' && !mountPath.Contains('\0');

    internal static LinuxVolumeDiskMapping ReadFromSource(string? logicalId, string? mountPath,
        ILinuxBlockMappingSource source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidRequest(logicalId, mountPath))
            return Failure(null, null, LinuxDiskMappingStatus.InvalidMount);

        var mount = FindMount(source.ReadMountInfo(cancellationToken), logicalId!, mountPath!, out var issue);
        if (mount is null)
            return Failure(logicalId, null, LinuxDiskMappingStatus.Unavailable, issue);

        // A major 0 pseudo-filesystem or userspace/network source cannot establish
        // physical identity from mountinfo. Never follow the mount source path.
        if (mount.Device.Major == 0 || !mount.Source.StartsWith("/dev/", StringComparison.Ordinal) ||
            VolumeInventoryService.IsNetworkFileSystem(mount.FileSystem) ||
            mount.FileSystem.Equals("fuse", StringComparison.OrdinalIgnoreCase) ||
            mount.FileSystem.StartsWith("fuse.", StringComparison.OrdinalIgnoreCase) ||
            mount.FileSystem.Equals("btrfs", StringComparison.OrdinalIgnoreCase))
            return Failure(logicalId, mount.Device, LinuxDiskMappingStatus.Unavailable, LinuxDiskMappingIssue.NonBlockMount);

        var nodes = new Dictionary<LinuxBlockDeviceNumber, LinuxBlockNode?>();
        var visiting = new HashSet<LinuxBlockDeviceNumber>();
        var leaves = new Dictionary<LinuxBlockDeviceNumber, LinuxPhysicalDiskInfo>();
        bool complete = true;

        void Visit(LinuxBlockDeviceNumber number, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (visiting.Contains(number) || depth > MaximumDepth)
            {
                complete = false;
                return;
            }
            if (nodes.ContainsKey(number)) return;
            if (nodes.Count >= MaximumNodes || number.Major == 0)
            {
                complete = false;
                return;
            }

            var node = source.ReadNode(number, cancellationToken);
            nodes.Add(number, node);
            if (node is null || node.Number != number || !node.TopologyKnown)
            {
                complete = false;
                return;
            }

            visiting.Add(number);
            try
            {
                if (node.Parent is { } parent)
                {
                    if (node.Slaves.Count != 0) complete = false;
                    Visit(parent, depth + 1);
                }
                else if (node.Slaves.Count > 0)
                {
                    if (node.Slaves.Count > MaximumSlaves)
                    {
                        complete = false;
                        return;
                    }
                    foreach (var child in node.Slaves.Distinct())
                        Visit(child, depth + 1);
                }
                else if (node.DeviceBacked)
                {
                    leaves[number] = new LinuxPhysicalDiskInfo(number, node.KernelName, node.Model,
                        node.Transport, node.KernelSubsystem, node.Rotational);
                }
                else
                {
                    // A virtual leaf (loop, zram, unbacked mapper, etc.) is not
                    // evidence of physical storage.
                    complete = false;
                }
            }
            finally { visiting.Remove(number); }
        }

        Visit(mount.Device, 0);
        cancellationToken.ThrowIfCancellationRequested();
        var after = FindMount(source.ReadMountInfo(cancellationToken), logicalId!, mountPath!, out _);
        if (after != mount)
            return Failure(logicalId, mount.Device, LinuxDiskMappingStatus.Unavailable, LinuxDiskMappingIssue.TopologyChanged);

        // Recheck identity/topology, including kernel diskseq when available.
        foreach (var (number, original) in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SameNode(original, source.ReadNode(number, cancellationToken)))
                return Failure(logicalId, mount.Device, LinuxDiskMappingStatus.Unavailable, LinuxDiskMappingIssue.TopologyChanged);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (leaves.Count == 0)
            return Failure(logicalId, mount.Device, LinuxDiskMappingStatus.Unavailable, LinuxDiskMappingIssue.TopologyIncomplete);

        var disks = leaves.Values.OrderBy(d => d.DeviceNumber.Major).ThenBy(d => d.DeviceNumber.Minor).ToArray();
        return new(logicalId, mount.Device,
            complete ? LinuxDiskMappingStatus.Mapped : LinuxDiskMappingStatus.Partial,
            complete ? LinuxDiskMappingIssue.None : LinuxDiskMappingIssue.TopologyIncomplete, disks);
    }

    private static bool SameNode(LinuxBlockNode? left, LinuxBlockNode? right) =>
        left is null ? right is null :
        right is not null && left.Number == right.Number &&
        left.Identity == right.Identity && left.DiskSequence == right.DiskSequence &&
        left.TopologyKnown == right.TopologyKnown && left.Parent == right.Parent &&
        left.DeviceBacked == right.DeviceBacked && left.KernelName == right.KernelName &&
        left.Model == right.Model && left.Transport == right.Transport &&
        left.KernelSubsystem == right.KernelSubsystem && left.Rotational == right.Rotational &&
        left.Slaves.ToHashSet().SetEquals(right.Slaves);

    internal sealed record ObservedMount(string Id, string MountPath, LinuxBlockDeviceNumber Device,
        string FileSystem, string Source, string Root);

    internal static ObservedMount? FindMount(IReadOnlyList<string>? lines, string logicalId,
        string mountPath, out LinuxDiskMappingIssue issue)
    {
        issue = LinuxDiskMappingIssue.MountUnavailable;
        if (lines is null || lines.Count > MaximumMounts) return null;
        ObservedMount? found = null;
        foreach (string line in lines)
        {
            if (line.Length > MaximumMountLine) return null;
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int separator = Array.IndexOf(fields, "-");
            if (separator < 6 || separator + 3 >= fields.Length) return null;
            string? decoded = DecodeMountField(fields[4]);
            if (decoded is null) return null;
            if (!string.Equals(decoded, mountPath, StringComparison.Ordinal)) continue;

            if (found is not null)
            {
                issue = LinuxDiskMappingIssue.AmbiguousMount;
                return null;
            }
            if (!LinuxBlockDeviceNumber.TryParse(fields[2], out var number)) return null;
            var source = DecodeMountField(fields[separator + 2]);
            var root = DecodeMountField(fields[3]);
            if (source is null || root is null) return null;
            found = new(fields[0], decoded, number, fields[separator + 1], source, root);
        }
        if (found?.Id != logicalId) return null;
        issue = LinuxDiskMappingIssue.None;
        return found;
    }

    // Decode the four escape sequences defined by proc mountinfo once, not as
    // repeated Replace calls that can reinterpret an escaped backslash.
    internal static string? DecodeMountField(string value)
    {
        var result = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\') { result.Append(value[i]); continue; }
            if (i + 3 >= value.Length) return null;
            char decoded = value.Substring(i + 1, 3) switch
            {
                "040" => ' ', "011" => '\t', "012" => '\n', "134" => '\\', _ => '\0'
            };
            if (decoded == '\0') return null;
            result.Append(decoded);
            i += 3;
        }
        return result.ToString();
    }

    private static LinuxVolumeDiskMapping Failure(string? id, LinuxBlockDeviceNumber? number,
        LinuxDiskMappingStatus status, LinuxDiskMappingIssue issue = LinuxDiskMappingIssue.None) =>
        new(id, number, status, issue, []);
}

internal sealed record LinuxBlockNode(
    LinuxBlockDeviceNumber Number, string Identity, ulong? DiskSequence,
    bool TopologyKnown, LinuxBlockDeviceNumber? Parent,
    IReadOnlyList<LinuxBlockDeviceNumber> Slaves, bool DeviceBacked,
    string? KernelName, string? Model, string? Transport, string? KernelSubsystem, bool? Rotational);

internal interface ILinuxBlockMappingSource
{
    IReadOnlyList<string>? ReadMountInfo(CancellationToken cancellationToken);
    LinuxBlockNode? ReadNode(LinuxBlockDeviceNumber number, CancellationToken cancellationToken);
}
