using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cleaner;

public enum WindowsDiskTemperatureStatus
{
    Observed, Unsupported, InvalidVolume, MappingUnavailable, DeviceNotMapped,
    IdentityUnavailable, SensorUnavailable, Changed
}

/// <summary>One OS-reported device sensor; index zero is not necessarily a composite sensor.</summary>
public sealed record WindowsDiskTemperatureSensor(ushort Index, short? Celsius);

/// <summary>On-demand observations; optional device-reported SMART, not a universal health verdict or lifetime prediction.</summary>
public sealed record WindowsDiskTemperatureObservation(uint DiskNumber, WindowsDiskTemperatureStatus Status,
    IReadOnlyList<WindowsDiskTemperatureSensor> Sensors, DateTimeOffset ObservedAtUtc)
{
    public WindowsNvmeHealth? Health { get; init; }
    internal string? StableHistoryKey { get; init; }
    public bool? PredictFailure { get; init; }
}

public sealed record WindowsVolumeStateObservation(bool? Dirty, DateTimeOffset ObservedAtUtc);

public sealed class WindowsDiskTemperatureService
{
    internal const int MaximumSensors = 64;
    internal const int TemperaturePrefix = 24;
    internal const int TemperatureRowSize = 16;
    internal const int TemperatureVersion = TemperaturePrefix + TemperatureRowSize;

    public Task<WindowsDiskTemperatureObservation> ReadAsync(string? volumeId, uint selectedDiskNumber,
        CancellationToken cancellationToken = default) =>
        ReadAsyncCore(volumeId, selectedDiskNumber, false, cancellationToken);

    /// <summary>Отдельное явное чтение датчиков и поддерживаемого NVMe SMART.</summary>
    public Task<WindowsDiskTemperatureObservation> ReadDiagnosticsAsync(string? volumeId, uint selectedDiskNumber,
        CancellationToken cancellationToken = default) =>
        ReadAsyncCore(volumeId, selectedDiskNumber, true, cancellationToken);

    private static Task<WindowsDiskTemperatureObservation> ReadAsyncCore(string? volumeId, uint selectedDiskNumber,
        bool includeHealth, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindowsVersionAtLeast(10))
                return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.Unsupported);
            if (!WindowsNativeTemperatureSource.SetThreadErrorMode(1, out uint oldMode))
                return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.MappingUnavailable);
            try { return ReadFromSource(volumeId, selectedDiskNumber, new WindowsNativeTemperatureSource(), cancellationToken, includeHealth); }
            finally { WindowsNativeTemperatureSource.SetThreadErrorMode(oldMode, out _); }
        }, cancellationToken);

    /// <summary>Отдельно проверяет флаг dirty логического тома, не запускает проверку/ремонт ФС.</summary>
    public Task<WindowsVolumeStateObservation> ReadVolumeStateAsync(string? volumeId, CancellationToken token = default) =>
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindowsVersionAtLeast(10) ||
                !WindowsNativeTemperatureSource.SetThreadErrorMode(1, out uint oldMode))
                return new WindowsVolumeStateObservation(null, DateTimeOffset.UtcNow);
            try { return ReadVolumeStateFromSource(volumeId, new WindowsNativeTemperatureSource(), token); }
            finally { WindowsNativeTemperatureSource.SetThreadErrorMode(oldMode, out _); }
        }, token);

    internal static WindowsVolumeStateObservation ReadVolumeStateFromSource(string? volumeId,
        IWindowsTemperatureSource source, CancellationToken token = default)
    {
        WindowsVolumeStateObservation UnknownState() => new(null, DateTimeOffset.UtcNow);
        token.ThrowIfCancellationRequested();
        if (!WindowsVolumeDiskMappingService.TryNormalizeVolumeId(volumeId, out var canonical)) return UnknownState();
        using var volume = source.OpenVolume(canonical);
        token.ThrowIfCancellationRequested();
        var extents = volume?.ReadExtents();
        var serial = volume?.ReadFileSystemSerial();
        if (extents is null || extents.Length == 0 || serial is null || serial == 0) return UnknownState();
        token.ThrowIfCancellationRequested();
        var dirty = volume!.ReadDirty();
        var measured = DateTimeOffset.UtcNow;
        token.ThrowIfCancellationRequested();
        if (!dirty.HasValue || volume.ReadFileSystemSerial() != serial || !SameExtents(extents, volume.ReadExtents()))
            return UnknownState();
        using var fresh = source.OpenVolume(canonical);
        if (fresh is null || fresh.ReadFileSystemSerial() != serial || !SameExtents(extents, fresh.ReadExtents()) ||
            volume.ReadFileSystemSerial() != serial || !SameExtents(extents, volume.ReadExtents()))
            return UnknownState();
        token.ThrowIfCancellationRequested();
        return new(dirty, measured);
    }

    internal static bool? ParseDirtyFlag(ReadOnlySpan<byte> data)
    {
        if (data.Length != 4) return null;
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data);
        return (flags & 1u) != 0 ? true : flags == 0 ? false : null;
    }

    internal static WindowsDiskTemperatureObservation ReadFromSource(string? volumeId, uint selectedDiskNumber,
        IWindowsTemperatureSource source, CancellationToken token = default, bool includeHealth = false)
    {
        token.ThrowIfCancellationRequested();
        if (!WindowsVolumeDiskMappingService.TryNormalizeVolumeId(volumeId, out var canonical))
            return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.InvalidVolume);
        // Keep the original volume and selected disk handles alive throughout.
        using var volume = source.OpenVolume(canonical);
        token.ThrowIfCancellationRequested();
        var originalExtents = volume?.ReadExtents();
        if (originalExtents is null || originalExtents.Length == 0)
            return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.MappingUnavailable);
        if (!originalExtents.Any(x => x.DiskNumber == selectedDiskNumber))
            return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.DeviceNotMapped);

        token.ThrowIfCancellationRequested();
        using var disk = source.OpenDisk(selectedDiskNumber);
        if (disk is null) return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.IdentityUnavailable);
        // Только локальные NVMe либо ATA/SATA при явной диагностике.
        // USB-мост может скрыть сменный диск, а виртуальные шины — контроллер.
        var before = disk.ReadIdentity();
        var bus = disk.ReadBus();
        bool nvme = bus == WindowsStorageBus.Nvme;
        bool ata = includeHealth && (bus is WindowsStorageBus.Ata or WindowsStorageBus.Sata);
        if (before is null || before.Value.DiskNumber != selectedDiskNumber || (!nvme && !ata))
            return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.IdentityUnavailable);
        token.ThrowIfCancellationRequested();
        if (!SameExtents(originalExtents, volume!.ReadExtents()))
            return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.Changed);

        token.ThrowIfCancellationRequested();
        var sensors = nvme ? disk.ReadTemperature() : null;
        token.ThrowIfCancellationRequested();
        if (includeHealth && (disk.ReadIdentity() != before || disk.ReadBus() != bus || !SameExtents(originalExtents, volume.ReadExtents())))
            return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.Changed);
        var health = includeHealth && nvme ? disk.ReadHealth() : null;
        var predictFailure = ata ? disk.ReadPredictFailure() : null;
        var observed = DateTimeOffset.UtcNow;
        token.ThrowIfCancellationRequested();
        if (disk.ReadIdentity() != before || disk.ReadBus() != bus || !SameExtents(originalExtents, volume.ReadExtents()))
            return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.Changed);

        // A retained handle alone does not establish that the current name
        // still identifies the same device. Check both aliases afresh.
        token.ThrowIfCancellationRequested();
        using var freshVolume = source.OpenVolume(canonical);
        if (!SameExtents(originalExtents, freshVolume?.ReadExtents()))
            return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.Changed);
        token.ThrowIfCancellationRequested();
        using var freshDisk = source.OpenDisk(selectedDiskNumber);
        if (freshDisk is null || freshDisk.ReadIdentity() != before ||
            freshDisk.ReadBus() != bus ||
            disk.ReadIdentity() != before || !SameExtents(originalExtents, freshVolume!.ReadExtents()))
            return Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.Changed);
        token.ThrowIfCancellationRequested();
        return (sensors is not null && sensors.Any(s => s.Celsius.HasValue)) || health is not null || predictFailure.HasValue
            ? new(selectedDiskNumber, WindowsDiskTemperatureStatus.Observed, sensors ?? [], observed)
            {
                Health = health, StableHistoryKey = health is null ? null : before.Value.HistoryKey,
                PredictFailure = predictFailure
            }
            : Unknown(selectedDiskNumber, WindowsDiskTemperatureStatus.SensorUnavailable);
    }

    private static bool SameExtents(WindowsTemperatureExtent[] a, WindowsTemperatureExtent[]? b) =>
        b is not null && a.SequenceEqual(b);

    private static WindowsDiskTemperatureObservation Unknown(uint number, WindowsDiskTemperatureStatus status) =>
        new(number, status, [], DateTimeOffset.UtcNow);

    internal static WindowsTemperatureExtent[]? ParseExtents(ReadOnlySpan<byte> data)
    {
        if (!WindowsVolumeDiskMappingService.TryReadDiskNumbers(data, out _)) return null;
        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(data);
        var extents = new WindowsTemperatureExtent[count];
        for (int i = 0; i < count; i++)
        {
            var entry = data.Slice(WindowsVolumeDiskMappingService.ExtentArrayOffset +
                i * WindowsVolumeDiskMappingService.ExtentSize, WindowsVolumeDiskMappingService.ExtentSize);
            extents[i] = new(BinaryPrimitives.ReadUInt32LittleEndian(entry),
                BinaryPrimitives.ReadInt64LittleEndian(entry[8..]), BinaryPrimitives.ReadInt64LittleEndian(entry[16..]));
        }
        // Keep full extent geometry, rather than only disk-number equality.
        return extents.OrderBy(x => x.DiskNumber).ThenBy(x => x.Offset).ThenBy(x => x.Length).ToArray();
    }

    internal static IReadOnlyList<WindowsDiskTemperatureSensor>? ParseTemperature(ReadOnlySpan<byte> data)
    {
        if (data.Length < TemperaturePrefix || data.Length > TemperaturePrefix + MaximumSensors * TemperatureRowSize)
            return null;
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(data);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data[12..]);
        // Known SDK structure version only. Future layout changes must be
        // validated before reading offsets. Refuse truncated/duplicate rows.
        if (version != TemperatureVersion || size > (uint)data.Length ||
            count is 0 or > MaximumSensors ||
            size < TemperaturePrefix + count * TemperatureRowSize)
            return null;
        var seen = new HashSet<ushort>();
        var sensors = new List<WindowsDiskTemperatureSensor>(count);
        for (int i = 0; i < count; i++)
        {
            var row = data.Slice(TemperaturePrefix + i * TemperatureRowSize, TemperatureRowSize);
            ushort index = BinaryPrimitives.ReadUInt16LittleEndian(row);
            if (!seen.Add(index)) return null;
            short value = BinaryPrimitives.ReadInt16LittleEndian(row[2..]);
            // SDK sentinel 0x8000 means not reported. Keep zero valid.
            short? celsius = value is > -274 and <= 300 ? value : null;
            sensors.Add(new(index, celsius));
        }
        return sensors.OrderBy(x => x.Index).ToArray();
    }

    // STORAGE_PREDICT_FAILURE: non-zero означает прогноз отказа устройством.
    // 512 vendor-specific bytes намеренно не интерпретируются и не сохраняются.
    internal static bool? ParsePredictFailure(ReadOnlySpan<byte> data) => data.Length == 516
        ? BinaryPrimitives.ReadUInt32LittleEndian(data) != 0 : null;

    internal static WindowsTemperatureIdentity? ParseIdentity(ReadOnlySpan<byte> data, uint expectedNumber)
    {
        const int size = 40; // STORAGE_DEVICE_NUMBER_EX
        if (data.Length != size ||
            BinaryPrimitives.ReadUInt32LittleEndian(data) != size ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != size)
            return null;
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        uint deviceType = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        uint number = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
        uint partition = BinaryPrimitives.ReadUInt32LittleEndian(data[36..]);
        // Refuse conflict/no-hardware-ID or unknown flags; allow PAGE_83 only.
        if ((flags & ~4u) != 0 || deviceType != 7 || number == uint.MaxValue ||
            number != expectedNumber || partition != 0)
            return null;
        Guid identity = new(data.Slice(20, 16));
        return identity == Guid.Empty ? null : new WindowsTemperatureIdentity(number, identity, flags == 4);
    }

    internal static WindowsStorageBus? ParseBus(ReadOnlySpan<byte> data)
    {
        if (data.Length < WindowsVolumeDiskMappingService.MinimumDescriptorSize) return null;
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(data), size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (version < WindowsVolumeDiskMappingService.MinimumDescriptorSize || version > size ||
            size > (uint)data.Length || size > WindowsVolumeDiskMappingService.MaxDescriptorSize)
            return null;
        uint bus = BinaryPrimitives.ReadUInt32LittleEndian(data[28..]);
        return bus is >= 1 and <= 20 ? (WindowsStorageBus)bus : null;
    }
}

internal readonly record struct WindowsTemperatureExtent(uint DiskNumber, long Offset, long Length);

internal readonly struct WindowsTemperatureIdentity(uint diskNumber, Guid opaqueId, bool page83 = false) : IEquatable<WindowsTemperatureIdentity>
{
    private readonly Guid _opaqueId = opaqueId;
    private readonly bool _page83 = page83;
    internal uint DiskNumber { get; } = diskNumber;
    // Не сохраняем номер диска, исходный GUID или serial. Разные пространства
    // имён не объединяем, даже если на контроллере общий журнал здоровья.
    internal string? HistoryKey => _page83 && _opaqueId != Guid.Empty
        ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("diskpulse:windows-nvme:page83:" + _opaqueId.ToString("D")))).ToLowerInvariant()
        : null;
    public bool Equals(WindowsTemperatureIdentity other) => DiskNumber == other.DiskNumber && _opaqueId == other._opaqueId && _page83 == other._page83;
    public override bool Equals(object? obj) => obj is WindowsTemperatureIdentity other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(DiskNumber, _opaqueId, _page83);
    public static bool operator ==(WindowsTemperatureIdentity a, WindowsTemperatureIdentity b) => a.Equals(b);
    public static bool operator !=(WindowsTemperatureIdentity a, WindowsTemperatureIdentity b) => !a.Equals(b);
    public override string ToString() => "Local device identity (not displayed)";
}

internal interface IWindowsTemperatureSource
{
    IWindowsTemperatureVolume? OpenVolume(string canonicalVolumeId);
    IWindowsTemperatureDisk? OpenDisk(uint selectedDiskNumber);
}
internal interface IWindowsTemperatureVolume : IDisposable
{
    WindowsTemperatureExtent[]? ReadExtents();
    uint? ReadFileSystemSerial() => null;
    bool? ReadDirty() => null;
}
internal interface IWindowsTemperatureDisk : IDisposable
{
    WindowsTemperatureIdentity? ReadIdentity();
    WindowsStorageBus? ReadBus();
    IReadOnlyList<WindowsDiskTemperatureSensor>? ReadTemperature();
    WindowsNvmeHealth? ReadHealth() => null;
    bool? ReadPredictFailure() => null;
}

/// <summary>Native adapter with fixed FILE_ANY_ACCESS metadata query shapes.</summary>
internal sealed class WindowsNativeTemperatureSource : IWindowsTemperatureSource
{
    private const uint IoctlExtents = 0x00560000;
    private const uint FsctlIsVolumeDirty = 0x00090078; // function 30, FILE_ANY_ACCESS
    private const uint IoctlQueryProperty = 0x002D1400;
    private const uint IoctlDeviceNumberEx = 0x002D1084;
    private const uint IoctlPredictFailure = 0x002D1100; // 0x0440, METHOD_BUFFERED, FILE_ANY_ACCESS

    public IWindowsTemperatureVolume? OpenVolume(string canonicalVolumeId)
    {
        if (!WindowsVolumeDiskMappingService.TryNormalizeVolumeId(canonicalVolumeId, out var canonical) ||
            canonical != canonicalVolumeId || GetDriveTypeW(canonical) != 3 /* DRIVE_FIXED */)
            return null;
        var handle = Open(canonical[..^1]); // volume handle, metadata-only
        if (!handle.IsInvalid) return new Volume(handle);
        handle.Dispose();
        return null;
    }

    public IWindowsTemperatureDisk? OpenDisk(uint selectedDiskNumber)
    {
        if (selectedDiskNumber == uint.MaxValue) return null;
        var handle = Open(@"\\.\PhysicalDrive" + selectedDiskNumber.ToString(CultureInfo.InvariantCulture));
        if (!handle.IsInvalid) return new Disk(handle, selectedDiskNumber);
        handle.Dispose();
        return null;
    }

    private static SafeFileHandle Open(string path) => CreateFileW(path, 0, 3 /* READ | WRITE sharing */,
        IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);

    private sealed class Volume(SafeFileHandle handle) : IWindowsTemperatureVolume
    {
        public WindowsTemperatureExtent[]? ReadExtents()
        {
            byte[] data = new byte[WindowsVolumeDiskMappingService.ExtentArrayOffset +
                WindowsVolumeDiskMappingService.MaxExtents * WindowsVolumeDiskMappingService.ExtentSize];
            int length = Query(handle, IoctlExtents, null, data);
            return length < 0 ? null : WindowsDiskTemperatureService.ParseExtents(data.AsSpan(0, length));
        }
        // Номер тома используется только для проверки принадлежности измерения, не выводится.
        public uint? ReadFileSystemSerial() => GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0,
            out uint serial, out _, out _, IntPtr.Zero, 0) ? serial : null;
        public bool? ReadDirty()
        {
            var data = new byte[4];
            int length = Query(handle, FsctlIsVolumeDirty, null, data);
            return length < 0 ? null : WindowsDiskTemperatureService.ParseDirtyFlag(data.AsSpan(0, length));
        }
        public void Dispose() => handle.Dispose();
    }

    private sealed class Disk(SafeFileHandle handle, uint number) : IWindowsTemperatureDisk
    {
        public WindowsTemperatureIdentity? ReadIdentity()
        {
            var data = new byte[40];
            try
            {
                int length = Query(handle, IoctlDeviceNumberEx, null, data);
                return length < 0 ? null : WindowsDiskTemperatureService.ParseIdentity(data.AsSpan(0, length), number);
            }
            finally { Array.Clear(data); }
        }

        public WindowsStorageBus? ReadBus()
        {
            var data = new byte[WindowsVolumeDiskMappingService.MaxDescriptorSize];
            try
            {
                int length = Query(handle, IoctlQueryProperty, PropertyQuery(0), data);
                return length < 0 ? null : WindowsDiskTemperatureService.ParseBus(data.AsSpan(0, length));
            }
            finally { Array.Clear(data); } // driver descriptor can contain private text
        }

        public IReadOnlyList<WindowsDiskTemperatureSensor>? ReadTemperature()
        {
            var data = new byte[WindowsDiskTemperatureService.TemperaturePrefix +
                WindowsDiskTemperatureService.MaximumSensors * WindowsDiskTemperatureService.TemperatureRowSize];
            int length = Query(handle, IoctlQueryProperty, PropertyQuery(52), data);
            return length < 0 ? null : WindowsDiskTemperatureService.ParseTemperature(data.AsSpan(0, length));
        }

        public bool? ReadPredictFailure()
        {
            var data = new byte[516];
            try
            {
                int length = Query(handle, IoctlPredictFailure, null, data);
                return length < 0 ? null : WindowsDiskTemperatureService.ParsePredictFailure(data.AsSpan(0, length));
            }
            finally { Array.Clear(data); }
        }

        public WindowsNvmeHealth? ReadHealth()
        {
            // RetainAsynEvent documented on modern Windows; no fallback to a query clearing events.
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return null;
            var request = WindowsNvmeHealthQuery.CreateRequest();
            var data = new byte[WindowsNvmeHealthQuery.BufferSize];
            try
            {
                int length = Query(handle, IoctlQueryProperty, request, data);
                return length < 0 ? null : WindowsNvmeHealthQuery.Parse(data.AsSpan(0, length));
            }
            finally { Array.Clear(data); Array.Clear(request); }
        }
        public void Dispose() => handle.Dispose();
    }

    // Only callers' fixed StorageDeviceProperty=0 or
    // StorageDeviceTemperatureProperty=52, PropertyStandardQuery=0.
    private static byte[] PropertyQuery(uint property)
    {
        var query = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(query, property);
        return query;
    }

    private static int Query(SafeFileHandle handle, uint ioctl, byte[]? input, byte[] data) =>
        DeviceIoControl(handle, ioctl, input, (uint)(input?.Length ?? 0), data, (uint)data.Length,
            out uint returned, IntPtr.Zero) && returned <= (uint)data.Length ? (int)returned : -1;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetThreadErrorMode(uint mode, out uint oldMode);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string path);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, IntPtr volumeName,
        uint volumeNameSize, out uint serial, out uint maxComponentLength, out uint flags,
        IntPtr fileSystemName, uint fileSystemNameSize);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint ioctl,
        [In] byte[]? input, uint inputSize, [Out] byte[] output, uint outputSize,
        out uint returned, IntPtr overlapped);
}
