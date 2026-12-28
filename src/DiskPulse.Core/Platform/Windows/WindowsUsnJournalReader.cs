using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Cleaner;

/// <summary>
/// Единственный native backend для чтения метаданных журнала. Handle тома
/// открывается БЕЗ GENERIC_READ, GENERIC_WRITE и без расширения прав.
/// Никаких ReadFile/WriteFile, raw sectors, Create/Delete/Modify journal,
/// обхода ACL, UAC, ручного включения привилегий или других FSCTL.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsUsnJournalReader : IUsnJournalSource
{
    // Windows SDK winioctl.h: FILE_DEVICE_FILE_SYSTEM=9, FILE_ANY_ACCESS=0.
    // 25/61 METHOD_BUFFERED; 46 METHOD_NEITHER. Вызовы ниже приватные,
    // входные коды снаружи не принимаются.
    private const uint GetNtfsVolumeData = 0x90064;
    private const uint QueryUsnJournal = 0x900F4;
    private const uint ReadUsnJournal = 0x900BB;
    private const uint FixedDrive = 3, FileTypeDisk = 1, OpenExisting = 3, FailCriticalErrors = 1;

    private readonly SafeFileHandle _volume;
    private readonly string _drive, _guid;
    private readonly uint _mountSerial;
    private readonly uint _previousThreadErrorMode;

    private WindowsUsnJournalReader(SafeFileHandle volume, string drive, string guid,
        uint mountSerial, ulong serial, uint previousThreadErrorMode)
    {
        _volume = volume;
        _drive = drive;
        _guid = guid;
        _mountSerial = mountSerial;
        Serial = serial;
        _previousThreadErrorMode = previousThreadErrorMode;
    }

    public ulong Serial { get; }

    internal static UsnJournalOpenResult Open(string drive, string guid)
    {
        // Повторная закрытая проверка namespace: никогда не принимаем
        // произвольный device/path, UNC, substitute root или GUID без '/'.
        if (!VolumeFileIndexService.TryNormalizeExactDriveRoot(drive, out var exact) ||
            !exact.Equals(drive, StringComparison.OrdinalIgnoreCase) ||
            !WindowsNtfsDirectoryMetadataReader.IsGuidRoot(guid))
            return new(VolumeUsnObservationStatus.Unsupported);
        if (!SetThreadErrorMode(FailCriticalErrors, out uint previous))
            return new(VolumeUsnObservationStatus.Unavailable);
        SafeFileHandle? handle = null;
        bool transferred = false;
        try
        {
            if (!MatchMountedVolume(drive, guid, out uint mountSerial))
                return new(VolumeUsnObservationStatus.Unavailable);
            // GUID тома без завершающего слеша — documented volume handle.
            // Нулевые права, только информационные FSCTL, FILE_SHARE_WRITE
            // обязателен для тома. При отказе нет попытки открыть с большими правами.
            handle = CreateFileW(guid.TrimEnd('\\'), 0,
                FileShare.Read | FileShare.Write | FileShare.Delete, IntPtr.Zero,
                OpenExisting, 0, IntPtr.Zero);
            int error = Marshal.GetLastWin32Error();
            if (handle.IsInvalid)
                return new(error is 5 or 1314 ? VolumeUsnObservationStatus.AccessDenied : VolumeUsnObservationStatus.Unavailable);
            if (GetFileType(handle) != FileTypeDisk)
                return new(VolumeUsnObservationStatus.Unavailable);
            var identityStatus = ReadVolumeSerial(handle, out ulong serial);
            if (identityStatus != UsnIoStatus.Ok)
                return new(identityStatus == UsnIoStatus.AccessDenied
                    ? VolumeUsnObservationStatus.AccessDenied : VolumeUsnObservationStatus.Unavailable);
            if (!MatchMountedVolume(drive, guid, out uint second) || second != mountSerial)
                return new(VolumeUsnObservationStatus.Unavailable);
            var source = new WindowsUsnJournalReader(handle, drive, guid, mountSerial, serial, previous);
            transferred = true;
            return new(VolumeUsnObservationStatus.Captured, source);
        }
        finally
        {
            // Open, consumption and Dispose run synchronously on the same worker.
            // On failure or final disposal restore the prior thread error mode.
            if (!transferred)
            {
                handle?.Dispose();
                _ = SetThreadErrorMode(previous, out _);
            }
        }
    }

    public bool SameVolume() =>
        !_volume.IsClosed && !_volume.IsInvalid &&
        GetFileType(_volume) == FileTypeDisk &&
        MatchMountedVolume(_drive, _guid, out uint current) && current == _mountSerial &&
        ReadVolumeSerial(_volume, out ulong serial) == UsnIoStatus.Ok && serial == Serial;

    public UsnIoStatus Query(out UsnJournalState state)
    {
        state = default;
        var buffer = new byte[80]; // USN_JOURNAL_DATA_V0/V1/V2 prefix
        try
        {
            var status = Call(_volume, QueryUsnJournal, null, buffer, out int used);
            if (status != UsnIoStatus.Ok) return status;
            return UsnJournalBuffer.TryParseState(buffer.AsSpan(0, used), out state)
                ? UsnIoStatus.Ok : UsnIoStatus.Unavailable;
        }
        finally { Array.Clear(buffer); }
    }

    public UsnIoStatus Read(long cursor, UsnJournalState state, byte[] clearedBuffer, out int used)
    {
        used = 0;
        if (clearedBuffer.Length != UsnObservationEngine.BufferBytes ||
            !UsnJournalBuffer.TryBuildReadRequest(cursor, state, out var request) || request is null)
            return UsnIoStatus.Unavailable;
        try { return Call(_volume, ReadUsnJournal, request, clearedBuffer, out used); }
        finally { Array.Clear(request); }
    }

    private static UsnIoStatus ReadVolumeSerial(SafeFileHandle volume, out ulong serial)
    {
        serial = 0;
        var data = new byte[96]; // NTFS_VOLUME_DATA_BUFFER basic; only serial consumed
        try
        {
            var status = Call(volume, GetNtfsVolumeData, null, data, out int used);
            if (status != UsnIoStatus.Ok) return status;
            if (used != data.Length) return UsnIoStatus.Unavailable;
            serial = BinaryPrimitives.ReadUInt64LittleEndian(data);
            return serial != 0 ? UsnIoStatus.Ok : UsnIoStatus.Unavailable;
        }
        finally { Array.Clear(data); }
    }

    private static bool MatchMountedVolume(string drive, string guid, out uint serial)
    {
        serial = 0;
        if (GetDriveTypeW(drive) != FixedDrive || GetDriveTypeW(guid) != FixedDrive) return false;
        var actual = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPointW(drive, actual, (uint)actual.Capacity) ||
            !actual.ToString().Equals(guid, StringComparison.OrdinalIgnoreCase)) return false;
        var fs = new StringBuilder(32);
        return GetVolumeInformationW(guid, IntPtr.Zero, 0, out serial, out _, out _, fs, (uint)fs.Capacity) &&
            fs.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase);
    }

    private static UsnIoStatus Call(SafeFileHandle volume, uint code, byte[]? input, byte[] output, out int used)
    {
        used = 0;
        if (code is not (GetNtfsVolumeData or QueryUsnJournal or ReadUsnJournal)) return UsnIoStatus.Unavailable;
        // METHOD_NEITHER: fixed aligned buffers pinned for whole synchronous call.
        GCHandle inputPin = default, outputPin = default;
        try
        {
            var request = IntPtr.Zero;
            if (input != null)
            {
                inputPin = GCHandle.Alloc(input, GCHandleType.Pinned);
                request = inputPin.AddrOfPinnedObject();
                if ((request.ToInt64() & 7) != 0) return UsnIoStatus.Unavailable;
            }
            outputPin = GCHandle.Alloc(output, GCHandleType.Pinned);
            IntPtr reply = outputPin.AddrOfPinnedObject();
            if ((reply.ToInt64() & 7) != 0) return UsnIoStatus.Unavailable;
            bool ok = DeviceIoControl(volume, code, request, (uint)(input?.Length ?? 0),
                reply, (uint)output.Length, out uint actual, IntPtr.Zero);
            int error = Marshal.GetLastWin32Error();
            if (!ok) return error switch
            {
                5 or 1314 => UsnIoStatus.AccessDenied,
                1178 or 1179 => UsnIoStatus.JournalUnavailable, // deletion in progress / inactive
                1181 => UsnIoStatus.CheckpointInvalid, // journal entry deleted (wrapped)
                _ => UsnIoStatus.Unavailable
            };
            if (actual > output.Length) return UsnIoStatus.Unavailable;
            used = (int)actual;
            return UsnIoStatus.Ok;
        }
        finally
        {
            if (outputPin.IsAllocated) outputPin.Free();
            if (inputPin.IsAllocated) inputPin.Free();
        }
    }

    public void Dispose()
    {
        try { _volume.Dispose(); }
        finally { _ = SetThreadErrorMode(_previousThreadErrorMode, out _); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string path);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder guid, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string root, IntPtr volumeName, uint volumeNameSize,
        out uint serial, out uint maximumComponentLength, out uint flags, StringBuilder fileSystem, uint fileSystemSize);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle volume, uint code, IntPtr input, uint inputBytes,
        IntPtr output, uint outputBytes, out uint bytesReturned, IntPtr overlapped);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint mode, out uint oldMode);
}
