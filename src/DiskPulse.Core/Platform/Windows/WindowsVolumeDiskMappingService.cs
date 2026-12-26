using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Cleaner;

/// <summary>Шина, сообщённая Windows, не тип физического носителя.</summary>
public enum WindowsStorageBus
{
    Scsi = 1, Atapi = 2, Ata = 3, Ieee1394 = 4, Ssa = 5, Fibre = 6, Usb = 7,
    Raid = 8, Iscsi = 9, Sas = 10, Sata = 11, Sd = 12, Mmc = 13, Virtual = 14,
    FileBackedVirtual = 15, Spaces = 16, Nvme = 17, Scm = 18, Ufs = 19, NvmeOf = 20
}

public enum WindowsDiskMappingStatus { Mapped, Partial, Unavailable, Unsupported, InvalidVolumeId }
public enum WindowsDiskMappingIssue { None, VolumeUnavailable, MalformedOrLimitedResponse, MappingChanged, DescriptorUnavailable }

// Намеренно оставляем неизвестным: интерфейс SATA/USB/NVMe не доказывает SSD/HDD.
public enum WindowsStorageMediaKind { Hdd, Ssd }

/// <summary>Windows disk number актуален в момент чтения; не серийный номер и не постоянный ID.</summary>
public sealed record WindowsPhysicalDiskInfo(
    uint DiskNumber,
    string? Vendor,
    string? Model,
    WindowsStorageBus? Bus,
    WindowsStorageMediaKind? MediaKind,
    bool DescriptorAvailable);

/// <summary>Привязка логического тома к одному или нескольким дискам, предоставленная ОС.</summary>
public sealed record WindowsVolumeDiskMapping(
    string? VolumeId,
    WindowsDiskMappingStatus Status,
    WindowsDiskMappingIssue Issue,
    IReadOnlyList<WindowsPhysicalDiskInfo> Disks);

/// <summary>
/// Только чтение метаданных Windows. Не читает секторы, не запускает SMART,
/// не запрашивает повышение прав, не возвращает серийные номера или raw descriptors.
/// </summary>
public sealed class WindowsVolumeDiskMappingService
{
    internal const int MaxExtents = 256;
    internal const int MaxDisks = 64;
    internal const int ExtentArrayOffset = 8; // Windows x64/ARM64: LARGE_INTEGER aligned to 8 bytes.
    internal const int ExtentSize = 24;
    internal const int MinimumDescriptorSize = 36; // Through RawPropertiesLength.
    internal const int MaxDescriptorSize = 64 * 1024;
    private const int MaxTextLength = 256;
    private const string VolumePrefix = @"\\?\Volume{";

    public Task<WindowsVolumeDiskMapping> ReadAsync(string? volumeId, CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(volumeId, cancellationToken), cancellationToken);

    public WindowsVolumeDiskMapping Read(string? volumeId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryNormalizeVolumeId(volumeId, out var canonical))
            return Failure(null, WindowsDiskMappingStatus.InvalidVolumeId);
        if (!OperatingSystem.IsWindows())
            return Failure(canonical, WindowsDiskMappingStatus.Unsupported);
        // Local metadata errors must never open a critical-error dialog (e.g. empty media).
        if (!SetThreadErrorMode(1u /* SEM_FAILCRITICALERRORS */, out var oldMode))
            return Failure(canonical, WindowsDiskMappingStatus.Unavailable, WindowsDiskMappingIssue.VolumeUnavailable);
        try { return ReadFromSource(canonical, new WindowsDiskMetadataSource(), cancellationToken); }
        finally { SetThreadErrorMode(oldMode, out _); }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint mode, out uint oldMode);

    // Не пропускаем произвольные device paths, сетевые/файловые пути или буквы дисков
    // в CreateFileW. GUID передаётся существующим слоем инвентаризации томов.
    internal static bool TryNormalizeVolumeId(string? value, out string canonical)
    {
        canonical = string.Empty;
        if (value is null || !value.StartsWith(VolumePrefix, StringComparison.OrdinalIgnoreCase))
            return false;
        int expected = VolumePrefix.Length + 36 + 1;
        if (value.Length != expected && (value.Length != expected + 1 || value[^1] != '\\'))
            return false;
        if (value[expected - 1] != '}' ||
            !Guid.TryParseExact(value.AsSpan(VolumePrefix.Length, 36), "D", out var guid) ||
            guid == Guid.Empty)
            return false;
        canonical = VolumePrefix + guid.ToString("D") + @"}\";
        return true;
    }

    internal static WindowsVolumeDiskMapping ReadFromSource(string? volumeId, IWindowsDiskMetadataSource source,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryNormalizeVolumeId(volumeId, out string canonical))
            return Failure(null, WindowsDiskMappingStatus.InvalidVolumeId);

        // CreateFileW открывает сам том без завершающего разделителя.
        string devicePath = canonical[..^1];
        var extents = source.ReadExtents(devicePath);
        if (extents is null)
            return Failure(canonical, WindowsDiskMappingStatus.Unavailable, WindowsDiskMappingIssue.VolumeUnavailable);
        if (!TryReadDiskNumbers(extents.Value.AsSpan(), out var diskNumbers))
            return Failure(canonical, WindowsDiskMappingStatus.Unavailable, WindowsDiskMappingIssue.MalformedOrLimitedResponse);

        var disks = new List<WindowsPhysicalDiskInfo>(diskNumbers.Length);
        foreach (uint number in diskNumbers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var buffer = source.ReadDescriptor(number);
            WindowsPhysicalDiskInfo? info = null;
            if (buffer is { } descriptor)
            {
                try { info = ParseDescriptor(number, descriptor.AsSpan()); }
                finally
                {
                    // Дескриптор драйвера может содержать дополнительные строки;
                    // очищаем временный буфер после извлечения разрешённых полей.
                    if (descriptor.Data is not null) Array.Clear(descriptor.Data);
                }
            }

            disks.Add(info ?? new WindowsPhysicalDiskInfo(number, null, null, null, null, false));
        }

        // Том или номер диска может измениться при отключении устройства.
        // Не публикуем сведения для уже изменившегося набора носителей.
        cancellationToken.ThrowIfCancellationRequested();
        var after = source.ReadExtents(devicePath);
        cancellationToken.ThrowIfCancellationRequested();
        if (after is null || !TryReadDiskNumbers(after.Value.AsSpan(), out var afterNumbers) ||
            !diskNumbers.SequenceEqual(afterNumbers))
            return Failure(canonical, WindowsDiskMappingStatus.Unavailable, WindowsDiskMappingIssue.MappingChanged);

        bool partial = disks.Any(d => !d.DescriptorAvailable || d.Model is null || d.Bus is null);
        return new WindowsVolumeDiskMapping(canonical,
            partial ? WindowsDiskMappingStatus.Partial : WindowsDiskMappingStatus.Mapped,
            partial ? WindowsDiskMappingIssue.DescriptorUnavailable : WindowsDiskMappingIssue.None,
            disks.ToArray());
    }

    internal static bool TryReadDiskNumbers(ReadOnlySpan<byte> data, out uint[] numbers)
    {
        numbers = [];
        if (data.Length < ExtentArrayOffset) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (count is 0 or > MaxExtents ||
            data.Length < ExtentArrayOffset + checked((int)count * ExtentSize))
            return false;

        var distinct = new HashSet<uint>();
        for (int i = 0; i < (int)count; i++)
        {
            var entry = data.Slice(ExtentArrayOffset + i * ExtentSize, ExtentSize);
            uint disk = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            long start = BinaryPrimitives.ReadInt64LittleEndian(entry[8..]);
            long length = BinaryPrimitives.ReadInt64LittleEndian(entry[16..]);
            if (disk == uint.MaxValue || start < 0 || length <= 0 ||
                length > long.MaxValue - start)
                return false;
            distinct.Add(disk);
            if (distinct.Count > MaxDisks) return false;
        }

        // Несколько extents могут принадлежать одному накопителю; не дублируем его.
        numbers = distinct.OrderBy(number => number).ToArray();
        return true;
    }

    internal static WindowsPhysicalDiskInfo? ParseDescriptor(uint number, ReadOnlySpan<byte> data)
    {
        if (data.Length < MinimumDescriptorSize) return null;
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(data);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (version < MinimumDescriptorSize || version > size ||
            size > MaxDescriptorSize || size > (uint)data.Length)
            return null;

        var actual = data[..(int)size];
        uint vendorOffset = BinaryPrimitives.ReadUInt32LittleEndian(actual[12..]);
        uint modelOffset = BinaryPrimitives.ReadUInt32LittleEndian(actual[16..]);
        uint serialOffset = BinaryPrimitives.ReadUInt32LittleEndian(actual[24..]);
        uint busValue = BinaryPrimitives.ReadUInt32LittleEndian(actual[28..]);

        // Не читаем саму строку серийного номера. Если контроллер разместил
        // vendor/model после неё, консервативно считаем эти поля недоступными.
        uint textEnd = serialOffset == 0 ? size : serialOffset;
        if (textEnd < MinimumDescriptorSize || textEnd > size) textEnd = MinimumDescriptorSize;

        string? vendor = ReadAsciiField(actual, vendorOffset, MinimumDescriptorSize, textEnd);
        string? model = ReadAsciiField(actual, modelOffset, MinimumDescriptorSize, textEnd);
        WindowsStorageBus? bus = busValue is >= 1 and <= 20 ? (WindowsStorageBus)busValue : null;
        return new WindowsPhysicalDiskInfo(number, vendor, model, bus, null, true);
    }

    private static string? ReadAsciiField(ReadOnlySpan<byte> data, uint offset, uint minimum, uint end)
    {
        if (offset < minimum || offset >= end || end > (uint)data.Length) return null;
        var field = data.Slice((int)offset, Math.Min((int)(end - offset), MaxTextLength + 1));
        int terminator = field.IndexOf((byte)0);
        if (terminator <= 0 || terminator > MaxTextLength) return null;
        var textBytes = field[..terminator];
        foreach (byte value in textBytes)
            if (value is < 32 or > 126) return null;
        string text = Encoding.ASCII.GetString(textBytes).Trim();
        return text.Length == 0 ? null : text;
    }

    private static WindowsVolumeDiskMapping Failure(string? volumeId, WindowsDiskMappingStatus status,
        WindowsDiskMappingIssue issue = WindowsDiskMappingIssue.None) => new(volumeId, status, issue, []);
}

internal readonly record struct WindowsMetadataBuffer(byte[] Data, int Length)
{
    internal ReadOnlySpan<byte> AsSpan() =>
        Data is not null && Length >= 0 && Length <= Data.Length ? Data.AsSpan(0, Length) : [];
}

internal interface IWindowsDiskMetadataSource
{
    WindowsMetadataBuffer? ReadExtents(string volumeDevicePath);
    WindowsMetadataBuffer? ReadDescriptor(uint diskNumber);
}

// Только два разрешённых FILE_ANY_ACCESS metadata IOCTL; ни одного пути для
// передачи произвольной команды драйверу. Каждый дескриптор закрывается using.
internal sealed class WindowsDiskMetadataSource : IWindowsDiskMetadataSource
{
    private const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000; // ntddvol.h
    private const uint IoctlStorageQueryProperty = 0x002D1400; // ntddstor.h
    private const uint ShareReadWrite = 0x1 | 0x2;
    private const uint OpenExisting = 3;

    public WindowsMetadataBuffer? ReadExtents(string volumeDevicePath)
    {
        using var handle = OpenMetadataHandle(volumeDevicePath);
        if (handle.IsInvalid) return null;
        // Выделяем сразу ограниченный буфер: при ERROR_MORE_DATA за пределами
        // лимита возвращается недоступность, частичные extents не используются.
        var data = new byte[WindowsVolumeDiskMappingService.ExtentArrayOffset +
                            WindowsVolumeDiskMappingService.MaxExtents * WindowsVolumeDiskMappingService.ExtentSize];
        return Query(handle, IoctlVolumeGetVolumeDiskExtents, null, data);
    }

    public WindowsMetadataBuffer? ReadDescriptor(uint diskNumber)
    {
        using var handle = OpenMetadataHandle(@"\\.\PhysicalDrive" + diskNumber.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (handle.IsInvalid) return null;

        // STORAGE_PROPERTY_QUERY: StorageDeviceProperty=0, PropertyStandardQuery=0.
        // Нулевые дополнительные параметры; структура DWORD + DWORD + BYTE с padding.
        var query = new byte[12];
        var header = new byte[8];
        var headerResult = Query(handle, IoctlStorageQueryProperty, query, header);
        if (headerResult is not { Length: >= 8 }) return null;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        if (size < WindowsVolumeDiskMappingService.MinimumDescriptorSize ||
            size > WindowsVolumeDiskMappingService.MaxDescriptorSize)
            return null;

        var data = new byte[(int)size];
        var result = Query(handle, IoctlStorageQueryProperty, query, data);
        if (result is null) Array.Clear(data);
        return result;
    }

    private static SafeFileHandle OpenMetadataHandle(string path) =>
        CreateFileW(path, 0, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

    private static WindowsMetadataBuffer? Query(SafeFileHandle handle, uint controlCode, byte[]? input, byte[] output)
    {
        bool ok = DeviceIoControl(handle, controlCode, input, (uint)(input?.Length ?? 0),
            output, (uint)output.Length, out uint returned, IntPtr.Zero);
        return ok && returned <= (uint)output.Length
            ? new WindowsMetadataBuffer(output, (int)returned) : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode,
        [In] byte[]? inBuffer, uint inBufferSize,
        [Out] byte[] outBuffer, uint outBufferSize,
        out uint bytesReturned, IntPtr overlapped);
}
