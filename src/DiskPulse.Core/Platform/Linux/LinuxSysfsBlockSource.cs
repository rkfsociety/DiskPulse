using System.Globalization;
using System.Text;

namespace Cleaner;

/// <summary>Fixed, bounded proc/sysfs reader. No caller path is opened by this class.</summary>
internal sealed class LinuxSysfsBlockSource : ILinuxBlockMappingSource
{
    private const string DevicesRoot = "/sys/devices/";
    private const string VirtualDevicesRoot = "/sys/devices/virtual/";
    private const int MaximumMountInfoChars = 4 * 1024 * 1024;
    private const int MaximumAttributeChars = 256;

    public IReadOnlyList<string>? ReadMountInfo(CancellationToken cancellationToken)
    {
        try
        {
            using var stream = OpenRead("/proc/self/mountinfo");
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
            var lines = new List<string>();
            var line = new StringBuilder();
            var buffer = new char[4096];
            int total = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = reader.Read(buffer, 0, buffer.Length);
                if (count == 0) break;
                total += count;
                if (total > MaximumMountInfoChars) return null;

                for (int i = 0; i < count; i++)
                {
                    if (buffer[i] == '\n')
                    {
                        if (lines.Count >= LinuxVolumeDiskMappingService.MaximumMounts) return null;
                        lines.Add(line.ToString());
                        line.Clear();
                    }
                    else
                    {
                        if (line.Length >= LinuxVolumeDiskMappingService.MaximumMountLine) return null;
                        line.Append(buffer[i]);
                    }
                }
            }

            // Kernel records are newline terminated. A partial record is not a
            // complete observation and must not be used to infer a mount.
            return line.Length == 0 ? lines : null;
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    public LinuxBlockNode? ReadNode(LinuxBlockDeviceNumber number, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            string? node = ResolveNumber(number);
            if (node is null) return null;
            var (partitionState, partition) = ReadAttribute(node, "partition");
            var sequence = ReadText(node, "diskseq");
            ulong? diskSequence = ulong.TryParse(sequence, NumberStyles.None, CultureInfo.InvariantCulture, out ulong seq)
                ? seq : null;
            string? kernelName = SafeToken(Path.GetFileName(node));
            if (partitionState == AttributeState.Available)
            {
                if (!uint.TryParse(partition, NumberStyles.None, CultureInfo.InvariantCulture, out uint index) || index == 0)
                    return null;
                string? parentPath = Path.GetDirectoryName(node);
                if (parentPath is null || !UnderDevices(parentPath) || !TryReadNumber(parentPath, out var parent) ||
                    parent == number || !string.Equals(ResolveNumber(parent), parentPath, StringComparison.Ordinal))
                    return null;
                return new(number, node, diskSequence, true, parent, [], false, kernelName,
                    null, null, null, null);
            }
            if (partitionState == AttributeState.Unavailable) return null;

            string? slavesDirectory = ResolveDirectory(Path.Combine(node, "slaves"));
            if (slavesDirectory is null) return null;
            var slaves = new HashSet<LinuxBlockDeviceNumber>();
            int entries = 0;
            foreach (string entry in Directory.EnumerateFileSystemEntries(slavesDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++entries > LinuxVolumeDiskMappingService.MaximumSlaves) return null;
                string? childPath = ResolveDirectory(entry);
                if (childPath is null || !TryReadNumber(childPath, out var child) ||
                    !string.Equals(ResolveNumber(child), childPath, StringComparison.Ordinal))
                    return null;
                slaves.Add(child);
            }

            if (slaves.Count > 0)
                return new(number, node, diskSequence, true, null,
                    slaves.OrderBy(x => x.Major).ThenBy(x => x.Minor).ToArray(),
                    false, kernelName, null, null, null, null);

            // Never infer a physical drive from a virtual leaf or its name.
            string? device = ResolveDirectory(Path.Combine(node, "device"));
            if (device is null || node.StartsWith(VirtualDevicesRoot, StringComparison.Ordinal) ||
                device.StartsWith(VirtualDevicesRoot, StringComparison.Ordinal))
                return new(number, node, diskSequence, true, null, [], false, kernelName,
                    null, null, null, null);

            string? queue = ResolveDirectory(Path.Combine(node, "queue"));
            bool? rotational = queue is null ? null : ReadText(queue, "rotational") switch
            {
                "0" => false, "1" => true, _ => null
            };
            return new(number, node, diskSequence, true, null, [], true, kernelName,
                SafeText(ReadText(device, "model")), SafeText(ReadText(device, "transport")),
                ReadSubsystem(device), rotational);
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    private static string? ResolveNumber(LinuxBlockDeviceNumber number)
    {
        if (number.Major == 0) return null;
        string? path = ResolveDirectory("/sys/dev/block/" + number.ToString());
        return path is not null && TryReadNumber(path, out var actual) && actual == number ? path : null;
    }

    private static bool TryReadNumber(string path, out LinuxBlockDeviceNumber number) =>
        LinuxBlockDeviceNumber.TryParse(ReadText(path, "dev"), out number);

    private static bool UnderDevices(string path) => path.StartsWith(DevicesRoot, StringComparison.Ordinal);

    private static string? ResolveDirectory(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            string full = Path.GetFullPath(target?.FullName ?? info.FullName);
            return UnderDevices(full) && Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    private static string? ReadSubsystem(string device)
    {
        try
        {
            var target = new DirectoryInfo(Path.Combine(device, "subsystem")).ResolveLinkTarget(true);
            if (target is null) return null;
            string path = Path.GetFullPath(target.FullName);
            string? parent = Path.GetDirectoryName(path);
            return parent is "/sys/bus" or "/sys/class" ? SafeToken(Path.GetFileName(path)) : null;
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    private enum AttributeState { Missing, Available, Unavailable }

    private static string? ReadText(string directory, string attribute)
    {
        var (state, text) = ReadAttribute(directory, attribute);
        return state == AttributeState.Available ? text : null;
    }

    private static (AttributeState State, string? Text) ReadAttribute(string directory, string attribute)
    {
        // Only callers' fixed metadata names are used. Refuse an escaped symlink.
        if (!UnderDevices(directory)) return (AttributeState.Unavailable, null);
        try
        {
            var info = new FileInfo(Path.Combine(directory, attribute));
            // Metadata attributes must be real files, never aliases to another
            // attribute (especially serial/WWID). Directory links were verified above.
            if (info.LinkTarget is not null) return (AttributeState.Unavailable, null);
            string file = Path.GetFullPath(info.FullName);
            if (!UnderDevices(file)) return (AttributeState.Unavailable, null);

            using var stream = OpenRead(file);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
            var buffer = new char[MaximumAttributeChars + 1];
            int count = reader.ReadBlock(buffer, 0, buffer.Length);
            if (count > MaximumAttributeChars) return (AttributeState.Unavailable, null);
            return (AttributeState.Available, new string(buffer, 0, count).Trim());
        }
        catch (FileNotFoundException) { return (AttributeState.Missing, null); }
        catch (DirectoryNotFoundException) { return (AttributeState.Missing, null); }
        catch (Exception ex) when (IsReadFailure(ex)) { return (AttributeState.Unavailable, null); }
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static bool IsReadFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static string? SafeText(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Any(c => char.IsControl(c) || c == '\uFFFD') ? null : value;

    private static string? SafeToken(string? value) =>
        string.IsNullOrEmpty(value) || value.Length > 128 ||
        value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')) ? null : value;
}
