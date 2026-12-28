using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Cleaner;

/// <summary>
/// Отдельная явно разрешённая операция с двумя именами из системного выбора.
/// Сначала проверяются наблюдаемые ограничения, затем открываются только эти
/// файлы на чтение; перед байтами и после них сверяются удерживаемые handles.
/// Это не sandbox для не доверенных строк и не атомарная гарантия отсутствия
/// гидратации: состояние фильтра/папок может измениться между проверками.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsManualContentComparison
{
    private static readonly ManualContentComparisonResult Unavailable = new(ManualContentComparisonStatus.Unavailable);
    private static readonly ManualContentComparisonResult Unsafe = new(ManualContentComparisonStatus.UnsafePathOrMetadata);
    private const uint InvalidAttributes = uint.MaxValue, FileTypeDisk = 1, FixedDrive = 3, RemovableDrive = 2,
        GenericRead = 0x80000000, OpenExisting = 3,
        OpenReparsePoint = 0x00200000, OpenNoRecall = 0x00100000, Overlapped = 0x40000000,
        VolumeNameGuid = 1, FailCriticalErrors = 1;
    private const int FileBasicInfo = 0, FileAttributeTagInfo = 9;
    private const FileAttributes OrdinaryFile = FileAttributes.Normal | FileAttributes.Archive |
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.NotContentIndexed;
    private const FileAttributes OrdinaryDirectory = FileAttributes.Directory | FileAttributes.Archive |
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed;
    private static readonly long MaxFileTime = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToFileTimeUtc();

    private sealed record RootIdentity(string GuidRoot, string Device, uint Serial);
    private sealed record FileState(RootIdentity Root, ulong FileId, uint Links, long Length,
        FileAttributes Attributes, long Creation, long LastWrite, long Change);

    internal static ManualContentComparisonResult Compare(ManualWindowsPath first,
        ManualWindowsPath second, CancellationToken token)
    {
        if (!SetThreadErrorMode(FailCriticalErrors, out uint previousMode)) return Unavailable;
        try
        {
            // Переиспользуем проверенные scope; удерживаем thread mode на
            // worker до завершения всех native metadata запросов.
            return WindowsMetadataAclScope.Run(() => WindowsPlaceholderExposure.Run(
                () => CompareHeld(first, second, token), Unavailable), Unavailable);
        }
        finally { _ = SetThreadErrorMode(previousMode, out _); }
    }

    private static ManualContentComparisonResult CompareHeld(ManualWindowsPath first,
        ManualWindowsPath second, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Не открываем содержимое ни одного файла, пока оба выбранных имени
        // не проходят проверку наблюдаемого локального тома и атрибутов.
        if (!TryPreflight(first, token, out var firstRoot) ||
            !TryPreflight(second, token, out var secondRoot)) return Unsafe;

        token.ThrowIfCancellationRequested();
        using var a = Open(first, firstRoot);
        if (a.IsInvalid || !TryObserve(a, first, firstRoot, token, out var beforeA)) return Unsafe;
        token.ThrowIfCancellationRequested();
        using var b = Open(second, secondRoot);
        if (b.IsInvalid || !TryObserve(b, second, secondRoot, token, out var beforeB)) return Unsafe;

        // Повторная сверка обоих объектов после получения второго handle.
        if (!StillObserved(a, b, first, second, firstRoot, secondRoot, beforeA, beforeB, token))
            return new(ManualContentComparisonStatus.LengthMismatchOrChanged);

        bool sameId = beforeA.Root.Serial == beforeB.Root.Serial &&
            string.Equals(beforeA.Root.Device, beforeB.Root.Device, StringComparison.OrdinalIgnoreCase) &&
            beforeA.FileId == beforeB.FileId;
        if (sameId)
            return new(ManualContentComparisonStatus.SameFileIdentity, beforeA.Length, beforeB.Length,
                false, beforeA.Links > 1 || beforeB.Links > 1);
        // Разные стабильные наблюдаемые ID не доказывают различные
        // физические блоки. У файлов могут быть другие жёсткие ссылки.
        bool multipleLinks = beforeA.Links > 1 || beforeB.Links > 1;
        if (beforeA.Length != beforeB.Length)
            return new(ManualContentComparisonStatus.DifferentLength, beforeA.Length, beforeB.Length, true, multipleLinks);
        if (beforeA.Length > BoundedContentStreamComparer.MaxLogicalBytes)
            return new(ManualContentComparisonStatus.LimitReached, beforeA.Length, beforeB.Length);

        token.ThrowIfCancellationRequested();
        using var left = new FileStream(a, FileAccess.Read, bufferSize: 1, isAsync: true);
        using var right = new FileStream(b, FileAccess.Read, bufferSize: 1, isAsync: true);
        ContentStreamComparisonStatus comparison;
        if (beforeA.Length == 0)
        {
            // Обе длины нулевые по handles; проверяем EOF обоих, как для
            // ненулевых потоков. Не объявляем равными при ошибке чтения.
            byte[] one = new byte[1];
            try
            {
                int n1 = left.ReadAsync(one.AsMemory(), token).AsTask().GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                int n2 = right.ReadAsync(one.AsMemory(), token).AsTask().GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                comparison = n1 == 0 && n2 == 0 ? ContentStreamComparisonStatus.EqualBytes :
                    ContentStreamComparisonStatus.LengthMismatch;
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(one); }
        }
        else
            comparison = BoundedContentStreamComparer.CompareAsync(left, right, beforeA.Length,
                explicitConsent: true, cancellationToken: token).GetAwaiter().GetResult().Status;
        token.ThrowIfCancellationRequested();

        if (comparison == ContentStreamComparisonStatus.TimeLimit)
            return new(ManualContentComparisonStatus.TimeLimit);
        if (comparison == ContentStreamComparisonStatus.Cancelled)
            return new(ManualContentComparisonStatus.Cancelled);
        if (comparison == ContentStreamComparisonStatus.LengthMismatch)
            return new(ManualContentComparisonStatus.LengthMismatchOrChanged);
        if (comparison is not (ContentStreamComparisonStatus.EqualBytes or ContentStreamComparisonStatus.DifferentBytes))
            return Unavailable;
        if (!StillObserved(a, b, first, second, firstRoot, secondRoot, beforeA, beforeB, token))
            return new(ManualContentComparisonStatus.LengthMismatchOrChanged);

        return new(comparison == ContentStreamComparisonStatus.EqualBytes
            ? ManualContentComparisonStatus.EqualDefaultStream : ManualContentComparisonStatus.DifferentDefaultStream,
            beforeA.Length, beforeB.Length, true, multipleLinks);
    }

    private static bool StillObserved(SafeFileHandle a, SafeFileHandle b, ManualWindowsPath first,
        ManualWindowsPath second, RootIdentity firstRoot, RootIdentity secondRoot,
        FileState beforeA, FileState beforeB, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return TryPreflight(first, token, out var rootA) && rootA == firstRoot &&
            TryPreflight(second, token, out var rootB) && rootB == secondRoot &&
            TryObserve(a, first, firstRoot, token, out var afterA) && beforeA == afterA &&
            TryObserve(b, second, secondRoot, token, out var afterB) && beforeB == afterB;
    }

    private static SafeFileHandle Open(ManualWindowsPath path, RootIdentity root) =>
        CreateFileW(root.GuidRoot + path.Relative, GenericRead, FileShare.Read,
            IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall | Overlapped, IntPtr.Zero);

    private static bool TryPreflight(ManualWindowsPath path, CancellationToken token, out RootIdentity root)
    {
        root = null!;
        token.ThrowIfCancellationRequested();
        // UNC/диски сети/виртуальные URI отклонены до открытия; используем
        // именно GUID локального тома, а не изменяемую букву при открытии.
        if (GetDriveTypeW(path.Root) is not (FixedDrive or RemovableDrive) ||
            !TryNativeVolumeDevice(path.Root[..2], out var driveDevice)) return false;
        var guid = new StringBuilder(128);
        var fs = new StringBuilder(32);
        if (!GetVolumeNameForVolumeMountPointW(path.Root, guid, (uint)guid.Capacity) ||
            !TryGuidRoot(guid.ToString(), out var canonical) ||
            !TryNativeVolumeDevice(canonical[4..^1], out var guidDevice) ||
            !string.Equals(driveDevice, guidDevice, StringComparison.OrdinalIgnoreCase) ||
            !IsRegisteredMount(canonical, path.Root) ||
            !GetVolumeInformationW(canonical, IntPtr.Zero, 0, out uint serial, out _, out _, fs, (uint)fs.Capacity) ||
            serial == 0 || !fs.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase) ||
            GetDriveTypeW(canonical) is not (FixedDrive or RemovableDrive))
            return false;

        root = new(canonical, driveDevice, serial);
        // Проверяем компоненты с начала; при известном reparse/placeholder
        // не продолжаем путь. Это проверки наблюдений, не атомарный
        // запрет гонки подмены. Не используем их как разрешение на удаление.
        string current = canonical;
        if (!Ordinary(GetFileAttributesW(current), directory: true)) return false;
        for (int i = 0; i < path.Components.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            current += (i == 0 ? "" : "\\") + path.Components[i];
            if (!Ordinary(GetFileAttributesW(current), directory: i != path.Components.Length - 1)) return false;
        }
        return true;
    }

    internal static bool Ordinary(uint raw, bool directory)
    {
        if (raw is InvalidAttributes or 0) return false;
        var value = (FileAttributes)raw;
        if (directory)
            return value.HasFlag(FileAttributes.Directory) && (value & ~OrdinaryDirectory) == 0;
        return (value & ~OrdinaryFile) == 0 &&
            (value == FileAttributes.Normal || (value & FileAttributes.Normal) == 0);
    }

    // QueryDosDevice возвращает текущую связь первой строкой MULTI_SZ.
    // Допускаем только одинаковое обычное native-устройство для буквы и GUID;
    // SUBST, сетевое отображение и неизвестные устройства не используются.
    private static bool TryNativeVolumeDevice(string dosName, out string device)
    {
        device = "";
        char[] buffer = new char[1024];
        uint count = QueryDosDeviceW(dosName, buffer, (uint)buffer.Length);
        if (count == 0 || count > buffer.Length) return false;
        int end = Array.IndexOf(buffer, '\0', 0, (int)count);
        if (end <= 0) return false;
        const string prefix = @"\Device\HarddiskVolume";
        device = new string(buffer, 0, end);
        return device.Length > prefix.Length &&
            device.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            device[prefix.Length..].All(char.IsAsciiDigit);
    }

    private static bool IsRegisteredMount(string guidRoot, string driveRoot)
    {
        char[] mounts = new char[4096];
        if (!GetVolumePathNamesForVolumeNameW(guidRoot, mounts, (uint)mounts.Length, out uint used) ||
            used == 0 || used > mounts.Length) return false;
        int offset = 0;
        while (offset < used && mounts[offset] != '\0')
        {
            int end = Array.IndexOf(mounts, '\0', offset, (int)used - offset);
            if (end < 0) return false;
            if (mounts.AsSpan(offset, end - offset).Equals(driveRoot.AsSpan(), StringComparison.OrdinalIgnoreCase))
                return true;
            offset = end + 1;
        }
        return false;
    }

    private static bool TryGuidRoot(string text, out string canonical)
    {
        const string prefix = @"\\?\Volume{";
        canonical = "";
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            text.Length != prefix.Length + 36 + 2 || !text.EndsWith(@"}\", StringComparison.Ordinal) ||
            !Guid.TryParseExact(text.AsSpan(prefix.Length, 36), "D", out var guid) || guid == Guid.Empty)
            return false;
        canonical = prefix + guid.ToString("D") + @"}\";
        return true;
    }

    private static bool TryObserve(SafeFileHandle handle, ManualWindowsPath path, RootIdentity root,
        CancellationToken token, out FileState state)
    {
        state = null!;
        token.ThrowIfCancellationRequested();
        var fs = new StringBuilder(32);
        if (GetFileType(handle) != FileTypeDisk ||
            !GetFileInformationByHandle(handle, out var info) || !Ordinary(info.Attributes, directory: false) ||
            !GetBasicInformation(handle, FileBasicInfo, out var basic, (uint)Marshal.SizeOf<BasicInformation>()) ||
            !Ordinary(basic.Attributes, directory: false) || basic.Attributes != info.Attributes ||
            !GetTagInformation(handle, FileAttributeTagInfo, out var tag, (uint)Marshal.SizeOf<AttributeTagInformation>()) ||
            tag.ReparseTag != 0 || tag.Attributes != info.Attributes ||
            !GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, out uint serial, out _, out _, fs, (uint)fs.Capacity) ||
            serial != root.Serial || info.VolumeSerial != root.Serial ||
            !fs.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase) ||
            info.NumberOfLinks == 0 || !ValidTime(basic.CreationTime) ||
            !ValidTime(basic.LastWriteTime) || !ValidTime(basic.ChangeTime))
            return false;

        // Нормализованное имя handle, а не имя, которым его открывали:
        // подтверждаем конкретный объём и весь выбранный путь перед чтением.
        var name = new StringBuilder(8192);
        uint count = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, VolumeNameGuid);
        if (count == 0 || count >= name.Capacity) return false;
        string actual = name.ToString();
        if (!actual.StartsWith(root.GuidRoot, StringComparison.OrdinalIgnoreCase) ||
            !actual.AsSpan(root.GuidRoot.Length).SequenceEqual(path.Relative.AsSpan())) return false;

        ulong fileId = ((ulong)info.IndexHigh << 32) | info.IndexLow;
        ulong length = ((ulong)info.SizeHigh << 32) | info.SizeLow;
        if (fileId == 0 || length > long.MaxValue) return false;
        state = new(root, fileId, info.NumberOfLinks, (long)length, (FileAttributes)info.Attributes,
            basic.CreationTime, basic.LastWriteTime, basic.ChangeTime);
        return true;
    }

    private static bool ValidTime(long value) => value > 0 && value <= MaxFileTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleInformation
    {
        public uint Attributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerial;
        public uint SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInformation
    {
        public uint Attributes, ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFileAttributesW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string deviceName, [Out] char[] targetPath, uint maximumLength);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder guid, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeNameW(string volumeName, [Out] char[] paths, uint size, out uint returnLength);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string root, IntPtr volumeName, uint volumeNameSize,
        out uint serial, out uint maximumComponentLength, out uint flags, StringBuilder fileSystem, uint fileSystemSize);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleInformation information);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasicInformation(SafeFileHandle handle, int informationClass, out BasicInformation buffer, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTagInformation(SafeFileHandle handle, int informationClass, out AttributeTagInformation buffer, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, IntPtr volumeName, uint volumeNameSize,
        out uint serial, out uint maximumComponentLength, out uint flags, StringBuilder fileSystemName, uint fileSystemNameSize);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint pathLength, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint mode, out uint oldMode);
}
