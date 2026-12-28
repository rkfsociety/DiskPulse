using System.Globalization;
using System.Text;

namespace Cleaner;

public enum LinuxDiskTemperatureStatus
{
    Observed, Unsupported, MappingUnavailable, DeviceNotMapped,
    IdentityUnavailable, SensorUnavailable, Changed
}

/// <summary>Temperature of a verified local NVMe controller, not an SSD-health score.</summary>
public sealed record LinuxDiskTemperatureObservation(
    LinuxBlockDeviceNumber DeviceNumber, LinuxDiskTemperatureStatus Status,
    decimal? ControllerTemperatureCelsius, DateTimeOffset ObservedAtUtc)
{
    public LinuxKernelIoCounters? IoCounters { get; init; }
}

/// <summary>Счётчики текущего kernel block device, не SMART и не накопленные за жизнь SSD.</summary>
public sealed record LinuxKernelIoCounters(ulong CompletedReads, ulong CompletedWrites,
    System.Numerics.BigInteger ReadBytes, System.Numerics.BigInteger WrittenBytes);

/// <summary>
/// Explicit, on-demand sysfs observation for one backing device of an existing
/// mount. No raw device, SMART/NVMe command, process, elevation or write access.
/// Reading a kernel sensor may wake a controller; never poll this automatically.
/// </summary>
public sealed class LinuxDiskTemperatureService
{
    public Task<LinuxDiskTemperatureObservation> ReadAsync(string? logicalId, string? mountPath,
        LinuxBlockDeviceNumber selectedDisk, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return !OperatingSystem.IsLinux()
                ? Unknown(selectedDisk, LinuxDiskTemperatureStatus.Unsupported)
                : ReadFromSource(logicalId, mountPath, selectedDisk, new LinuxNvmeTemperatureSource(), cancellationToken);
        }, cancellationToken);

    public Task<LinuxDiskTemperatureObservation> ReadIoAsync(string? logicalId, string? mountPath,
        LinuxBlockDeviceNumber selectedDisk, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return !OperatingSystem.IsLinux()
                ? Unknown(selectedDisk, LinuxDiskTemperatureStatus.Unsupported)
                : ReadFromSource(logicalId, mountPath, selectedDisk, new LinuxNvmeTemperatureSource(), cancellationToken, readIo: true);
        }, cancellationToken);

    internal static LinuxDiskTemperatureObservation ReadFromSource(string? logicalId, string? mountPath,
        LinuxBlockDeviceNumber selectedDisk, ILinuxDiskTemperatureSource source,
        CancellationToken cancellationToken = default, bool readIo = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Reuse the repository's existing mount and topology validator; capture
        // the exact private node observations, not just public major:minor IDs.
        var firstSource = new CapturingSource(source, logicalId, mountPath);
        var first = LinuxVolumeDiskMappingService.ReadFromSource(logicalId, mountPath, firstSource, cancellationToken);
        if (first.Status != LinuxDiskMappingStatus.Mapped)
            return Unknown(selectedDisk, LinuxDiskTemperatureStatus.MappingUnavailable);
        if (!first.Disks.Any(x => x.DeviceNumber == selectedDisk))
            return Unknown(selectedDisk, LinuxDiskTemperatureStatus.DeviceNotMapped);
        if (!firstSource.Nodes.TryGetValue(selectedDisk, out var node) || node is null ||
            !(readIo ? EligibleIoNode(node) : EligibleNode(node)))
            return Unknown(selectedDisk, LinuxDiskTemperatureStatus.IdentityUnavailable);

        cancellationToken.ThrowIfCancellationRequested();
        if (!SameNode(node, source.ReadNode(selectedDisk, cancellationToken)))
            return Unknown(selectedDisk, LinuxDiskTemperatureStatus.Changed);
        string? sample = readIo ? source.ReadBlockStatistics(node, cancellationToken) :
            source.ReadCompositeTemperature(node, cancellationToken);
        var observed = DateTimeOffset.UtcNow;
        cancellationToken.ThrowIfCancellationRequested();

        // Never attach a result after a remount, reused device number or changed
        // topology. Disk sequence is mandatory for the selected device.
        var lastSource = new CapturingSource(source, logicalId, mountPath);
        var last = LinuxVolumeDiskMappingService.ReadFromSource(logicalId, mountPath, lastSource, cancellationToken);
        if (last.Status != LinuxDiskMappingStatus.Mapped || last.MountedDevice != first.MountedDevice ||
            !first.Disks.SequenceEqual(last.Disks) ||
            firstSource.Nodes.Count != lastSource.Nodes.Count ||
            firstSource.Nodes.Any(x => !lastSource.Nodes.TryGetValue(x.Key, out var current) ||
                !SameNode(x.Value, current)) ||
            firstSource.Mount is null || lastSource.Mount != firstSource.Mount)
            return Unknown(selectedDisk, LinuxDiskTemperatureStatus.Changed);

        if (readIo)
        {
            var counters = ParseBlockStatistics(sample);
            return counters is null ? Unknown(selectedDisk, LinuxDiskTemperatureStatus.SensorUnavailable)
                : new(selectedDisk, LinuxDiskTemperatureStatus.Observed, null, observed) { IoCounters = counters };
        }
        return TryParseTemperature(sample, out decimal temperature)
            ? new(selectedDisk, LinuxDiskTemperatureStatus.Observed, temperature, observed)
            : Unknown(selectedDisk, LinuxDiskTemperatureStatus.SensorUnavailable);
    }

    private static LinuxDiskTemperatureObservation Unknown(LinuxBlockDeviceNumber number,
        LinuxDiskTemperatureStatus status) => new(number, status, null, DateTimeOffset.UtcNow);

    internal static bool EligibleNode(LinuxBlockNode node) =>
        node.DeviceBacked && node.TopologyKnown && node.Parent is null && node.Slaves.Count == 0 &&
        node.DiskSequence is > 0 && node.KernelSubsystem == "nvme" && node.Transport == "pcie";

    internal static bool EligibleIoNode(LinuxBlockNode node) =>
        node.DeviceBacked && node.TopologyKnown && node.Parent is null && node.Slaves.Count == 0 && node.DiskSequence is > 0 &&
        (node.KernelSubsystem == "nvme" && node.Transport == "pcie" ||
            node.KernelSubsystem == "scsi" && (node.Transport is null or "ata" or "sata" or "sas" or "usb"));

    internal static LinuxKernelIoCounters? ParseBlockStatistics(string? value)
    {
        if (value is null || value.Length is 0 or > 1024) return null;
        var fields = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // 11 основных полей, затем 4 discard и 2 flush при поддержке ядром.
        if (fields.Length is not (11 or 15 or 17)) return null;
        var numbers = new ulong[fields.Length];
        for (int i = 0; i < fields.Length; i++)
            if (!ulong.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return null;
        // Ядро экспортирует именно стандартные 512-байтовые сектора.
        return new(numbers[0], numbers[4], new System.Numerics.BigInteger(numbers[2]) * 512,
            new System.Numerics.BigInteger(numbers[6]) * 512);
    }

    private static bool SameNode(LinuxBlockNode? a, LinuxBlockNode? b) =>
        a is null ? b is null : b is not null &&
        a.Number == b.Number && a.Identity == b.Identity && a.DiskSequence == b.DiskSequence &&
        a.TopologyKnown == b.TopologyKnown && a.Parent == b.Parent &&
        a.DeviceBacked == b.DeviceBacked && a.KernelName == b.KernelName &&
        a.Model == b.Model && a.Transport == b.Transport && a.KernelSubsystem == b.KernelSubsystem &&
        a.Rotational == b.Rotational && a.Slaves.ToHashSet().SetEquals(b.Slaves);

    internal static bool TryParseTemperature(string? value, out decimal temperature)
    {
        temperature = default;
        // m°C to °C. Refuse absolute-zero (zero Kelvin sentinel) and
        // implausible/malformed inputs; this is a sanity bound, not an alarm.
        if (value is null || value.Length > 32 ||
            !int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int milli) ||
            milli <= -273_150 || milli > 300_000)
            return false;
        temperature = milli / 1000m;
        return true;
    }

    private sealed class CapturingSource(ILinuxBlockMappingSource inner, string? logicalId, string? mountPath) : ILinuxBlockMappingSource
    {
        internal readonly Dictionary<LinuxBlockDeviceNumber, LinuxBlockNode?> Nodes = [];
        internal LinuxVolumeDiskMappingService.ObservedMount? Mount { get; private set; }

        public IReadOnlyList<string>? ReadMountInfo(CancellationToken cancellationToken)
        {
            var value = inner.ReadMountInfo(cancellationToken);
            // Keep only the selected mount evidence, not unrelated namespace data.
            if (Mount is null && logicalId is not null && mountPath is not null)
                Mount = LinuxVolumeDiskMappingService.FindMount(value, logicalId, mountPath, out _);
            return value;
        }

        public LinuxBlockNode? ReadNode(LinuxBlockDeviceNumber number, CancellationToken cancellationToken)
        {
            var value = inner.ReadNode(number, cancellationToken);
            Nodes.TryAdd(number, value);
            return value;
        }
    }
}

internal interface ILinuxDiskTemperatureSource : ILinuxBlockMappingSource
{
    string? ReadCompositeTemperature(LinuxBlockNode verifiedNode, CancellationToken cancellationToken);
    string? ReadBlockStatistics(LinuxBlockNode verifiedNode, CancellationToken cancellationToken) => null;
}

/// <summary>Reads fixed kernel attributes only. A trusted local sysfs namespace is assumed.</summary>
internal sealed class LinuxNvmeTemperatureSource : ILinuxDiskTemperatureSource
{
    private readonly LinuxSysfsBlockSource _mapping = new();
    private const int MaximumSensorDirectories = 16;
    private const string DevicesRoot = "/sys/devices/";

    public IReadOnlyList<string>? ReadMountInfo(CancellationToken token) => _mapping.ReadMountInfo(token);
    public LinuxBlockNode? ReadNode(LinuxBlockDeviceNumber number, CancellationToken token) =>
        _mapping.ReadNode(number, token);

    public string? ReadBlockStatistics(LinuxBlockNode verifiedNode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux() || !LinuxDiskTemperatureService.EligibleIoNode(verifiedNode)) return null;
        // Fixed trusted sysfs attribute for the verified kernel device; no /dev reads.
        var result = ReadText(verifiedNode.Identity, "stat");
        token.ThrowIfCancellationRequested();
        return result;
    }

    public string? ReadCompositeTemperature(LinuxBlockNode verifiedNode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux() || !LinuxDiskTemperatureService.EligibleNode(verifiedNode))
            return null;
        try
        {
            string? controller = ResolveController(verifiedNode);
            if (controller is null) return null;
            string directory = Path.Combine(controller, "hwmon");
            if (!RealDirectory(directory)) return null;
            string? sensor = null;
            int count = 0;
            foreach (string child in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (++count > MaximumSensorDirectories) return null;
                if (!ValidHwmonName(Path.GetFileName(child)) || !RealDirectory(child)) continue;
                if (!SensorMatches(child, controller)) continue;
                if (sensor is not null) return null; // ambiguous
                sensor = child;
            }
            if (sensor is null) return null;
            token.ThrowIfCancellationRequested();
            // The one actual sensor read; do not make a second SMART log request
            // via alarm/secondary sensor/threshold attributes.
            string? result = ReadText(sensor, "temp1_input");
            token.ThrowIfCancellationRequested();
            if (ResolveController(verifiedNode) != controller || !RealDirectory(directory) ||
                !RealDirectory(sensor) || !SensorMatches(sensor, controller))
                return null;
            return result;
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    private static string? ResolveController(LinuxBlockNode node)
    {
        if (!UnderPhysicalDevices(node.Identity)) return null;
        string? actual = ResolveLink(Path.Combine(node.Identity, "device"));
        // Accept only the standard direct namespace -> controller relation,
        // never guess from nvme0/nvme0n1 names or traverse a multipath topology.
        return actual is not null && actual == Path.GetDirectoryName(node.Identity) ? actual : null;
    }

    private static bool SensorMatches(string sensor, string controller) =>
        ResolveLink(Path.Combine(sensor, "device")) == controller &&
        ReadText(sensor, "name") == "nvme" && ReadText(sensor, "temp1_label") == "Composite";

    internal static bool ValidHwmonName(string? name) =>
        name is { Length: > 5 and <= 16 } && name.StartsWith("hwmon", StringComparison.Ordinal) &&
        name.AsSpan(5).ToString().All(char.IsAsciiDigit);

    private static bool UnderPhysicalDevices(string path) =>
        path.StartsWith(DevicesRoot, StringComparison.Ordinal) &&
        !path.StartsWith("/sys/devices/virtual/", StringComparison.Ordinal) &&
        Path.GetFullPath(path) == path;

    private static string? ResolveLink(string path)
    {
        var info = new DirectoryInfo(path);
        string? target = info.ResolveLinkTarget(true)?.FullName;
        if (target is null) return null;
        target = Path.GetFullPath(target);
        return UnderPhysicalDevices(target) && RealDirectory(target) ? target : null;
    }

    private static bool RealDirectory(string path)
    {
        if (!UnderPhysicalDevices(path)) return false;
        var info = new DirectoryInfo(path);
        return info.Exists && info.LinkTarget is null;
    }

    private static string? ReadText(string directory, string attribute)
    {
        if (!RealDirectory(directory) || attribute is not ("name" or "temp1_label" or "temp1_input" or "stat"))
            return null;
        try
        {
            var info = new FileInfo(Path.Combine(directory, attribute));
            if (info.LinkTarget is not null) return null;
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
            int limit = attribute == "stat" ? 1024 : 64;
            var buffer = new char[limit + 1];
            int count = reader.ReadBlock(buffer, 0, buffer.Length);
            return count > limit ? null : new string(buffer, 0, count).Trim();
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    private static bool IsReadFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
