using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Cleaner;

/// <summary>
/// Только запрос метаданных по уже удерживаемому доверенному handle локального NTFS.
/// Не открывает путь или содержимое. Отдельный OpenObservedDirectory открывает
/// только ранее наблюдавшийся дочерний каталог по ID в ограниченном scope.
/// Вызывающая сторона обязана обеспечить доверенный корень и эксклюзивное
/// использование курсора перечисления; совпадение GUID/ID не заменяет этот контракт.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsNtfsDirectoryMetadataReader
{
    private const int FileBasicInfo = 0;
    private const int FileIdBothDirectoryInfo = 10;
    private const int FileIdBothDirectoryRestartInfo = 11;
    private const int ErrorNoMoreFiles = 18;
    private const uint FileTypeDisk = 1;
    private const uint VolumeNameGuid = 1, FileNameOpened = 8;
    private const int NameCapacity = 8192;

    internal static WindowsDirectoryLookupResult FindExactChild(
        SafeFileHandle retainedDirectory, string confirmedVolumeGuidRoot,
        WindowsNtfsDirectoryState expectedParent, string name, bool directory, long? expectedLength,
        bool explicitConsent, CancellationToken token = default)
    {
        if (!explicitConsent) return new(WindowsDirectoryLookupStatus.ConsentRequired);
        if (!IsGuidRoot(confirmedVolumeGuidRoot) || retainedDirectory.IsInvalid || retainedDirectory.IsClosed)
            return new(WindowsDirectoryLookupStatus.ParentUnavailable);
        if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
        bool held = false;
        try
        {
            retainedDirectory.DangerousAddRef(ref held);
            using var source = new NativeBatchSource(retainedDirectory.DangerousGetHandle(), confirmedVolumeGuidRoot);
            return WindowsDirectoryIdentityLookup.FindExactChild(source, expectedParent, name, directory, expectedLength, token);
        }
        catch (ObjectDisposedException) { return new(WindowsDirectoryLookupStatus.ParentUnavailable); }
        finally { if (held) retainedDirectory.DangerousRelease(); }
    }

    /// <summary>
    /// Наблюдение AllocationSize непосредственных дочерних файлов без их открытия.
    /// Требования к уже удерживаемому родителю и курсору те же, что для FindExactChild.
    /// Результат не является физическим размером или основанием для очистки.
    /// </summary>
    internal static WindowsDirectoryAllocationResult ObserveFileAllocation(
        SafeFileHandle retainedDirectory, string confirmedVolumeGuidRoot,
        WindowsNtfsDirectoryState expectedParent, bool explicitConsent, CancellationToken token = default)
    {
        if (!explicitConsent) return new(WindowsDirectoryLookupStatus.ConsentRequired);
        if (!IsGuidRoot(confirmedVolumeGuidRoot) || retainedDirectory.IsInvalid || retainedDirectory.IsClosed)
            return new(WindowsDirectoryLookupStatus.ParentUnavailable);
        if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
        bool held = false;
        try
        {
            retainedDirectory.DangerousAddRef(ref held);
            using var source = new NativeBatchSource(retainedDirectory.DangerousGetHandle(), confirmedVolumeGuidRoot);
            return WindowsDirectoryAllocationObservation.Read(source, expectedParent, token);
        }
        catch (ObjectDisposedException) { return new(WindowsDirectoryLookupStatus.ParentUnavailable); }
        finally { if (held) retainedDirectory.DangerousRelease(); }
    }

    internal static WindowsAllocationDirectoryRead ReadTreeChildren(
        SafeFileHandle retainedDirectory, string confirmedVolumeGuidRoot,
        WindowsNtfsDirectoryState expectedParent, int remainingRecords, TimeSpan remainingDuration, CancellationToken token)
    {
        if (!IsGuidRoot(confirmedVolumeGuidRoot) || retainedDirectory.IsInvalid || retainedDirectory.IsClosed)
            return new(WindowsDirectoryLookupStatus.ParentUnavailable);
        if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
        bool held = false;
        try
        {
            retainedDirectory.DangerousAddRef(ref held);
            using var source = new NativeBatchSource(retainedDirectory.DangerousGetHandle(), confirmedVolumeGuidRoot, useNormalizedName: true);
            return WindowsAllocationDirectoryEnumeration.Read(source, expectedParent, remainingRecords, remainingDuration, token);
        }
        catch (ObjectDisposedException) { return new(WindowsDirectoryLookupStatus.ParentUnavailable); }
        finally { if (held) retainedDirectory.DangerousRelease(); }
    }

    /// <summary>
    /// Caller должен передать точный объект из последнего полного наблюдения
    /// этого удерживаемого родителя (проверяется NativeAllocationTreeDirectory).
    /// Имя используется только для сравнения увиденной ОС связи с родителем,
    /// не подставляется в открываемый путь. Не выдаёт file content handle.
    /// </summary>
    internal static SafeFileHandle? OpenObservedDirectory(
        SafeFileHandle parent, string guid, WindowsNtfsDirectoryState expectedParent,
        WindowsDirectoryMetadataObservation observed, CancellationToken token,
        out WindowsNtfsDirectoryState childState)
    {
        childState = default;
        if (token.IsCancellationRequested || !IsGuidRoot(guid) ||
            !WindowsAllocationTreeObservation.IsSafeOrdinaryDirectory(observed) ||
            observed.FileId == expectedParent.FileId ||
            !WindowsMetadataAclScope.CurrentTokenExcludesBackupRestore() ||
            WindowsPlaceholderExposure.ReadModeForDiagnostics() != 2 ||
            !TryReadVerifiedTreeState(parent, guid, out var before) || before != expectedParent ||
            !TryReadNormalizedPath(parent, out var parentName))
            return null;

        var descriptor = new FileIdDescriptor { Size = 24, Type = 0, Id = observed.FileId };
        // OpenFileById принимает handle любого объекта того же тома как hint.
        // Только READ_ATTRIBUTES: FILE_LIST_DIRECTORY (0x1) совпадает с
        // FILE_READ_DATA для файла при переиспользованном ID. Даже ошибочный
        // ID не получает права читать содержимое. FILE_ID_BOTH_DIR_INFO
        // документирует отсутствие специальных access rights для запроса.
        // Если фактическая ФС требует больше прав, ветка недоступна.
        // No-follow, no-recall; не обещаем поведение всех фильтров.
        var child = OpenFileById(parent, ref descriptor, 0x80u,
            FileShare.Read | FileShare.Write | FileShare.Delete, IntPtr.Zero,
            0x02000000u | 0x00200000u | 0x00100000u);
        bool verified = false;
        try
        {
            if (child.IsInvalid || token.IsCancellationRequested ||
                !TryReadVerifiedTreeState(child, guid, out var actual) ||
                !WindowsAllocationTreeObservation.MatchesDirectory(actual, expectedParent, observed) ||
                !TryReadNormalizedPath(child, out var childName) ||
                !TryReadNormalizedPath(parent, out var parentAfter) ||
                !parentName.Equals(parentAfter, StringComparison.OrdinalIgnoreCase) ||
                !IsObservedDirectChildName(parentAfter, childName, observed.Name) ||
                !TryReadVerifiedTreeState(parent, guid, out var after) || after != expectedParent ||
                token.IsCancellationRequested)
                return null;
            // Состояние/принадлежность проверены повторно перед передачей handle.
            // Это best effort, не гарантия атомарности против любых изменений ФС.
            childState = actual;
            verified = true;
            return child;
        }
        finally { if (!verified) child.Dispose(); }
    }

    internal static bool IsObservedDirectChildName(string parentName, string childName, string observedName)
    {
        if (!WindowsDirectoryMetadataParser.IsSingleSafeComponent(observedName)) return false;
        string prefix = parentName.TrimEnd('\\') + "\\";
        return childName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            childName.AsSpan(prefix.Length).SequenceEqual(observedName.AsSpan());
    }

    private static bool TryReadNormalizedPath(SafeFileHandle handle, out string name)
    {
        name = "";
        bool held = false;
        try
        {
            handle.DangerousAddRef(ref held);
            var buffer = new StringBuilder(NameCapacity);
            uint count = GetFinalPathNameByHandleW(handle.DangerousGetHandle(), buffer,
                (uint)buffer.Capacity, VolumeNameGuid);
            if (count == 0 || count >= buffer.Capacity) return false;
            name = buffer.ToString();
            return true;
        }
        catch (ObjectDisposedException) { return false; }
        finally { if (held) handle.DangerousRelease(); }
    }

    /// <summary>Состояние уже проверенного родителя; не доказывает безопасное приобретение handle.</summary>
    internal static bool TryReadVerifiedState(SafeFileHandle retainedDirectory, string confirmedVolumeGuidRoot,
        out WindowsNtfsDirectoryState state)
    {
        state = default;
        if (!IsGuidRoot(confirmedVolumeGuidRoot) || retainedDirectory.IsInvalid || retainedDirectory.IsClosed)
            return false;
        bool held = false;
        try
        {
            retainedDirectory.DangerousAddRef(ref held);
            return TryReadState(retainedDirectory.DangerousGetHandle(), confirmedVolumeGuidRoot, out state);
        }
        catch (ObjectDisposedException) { return false; }
        finally { if (held) retainedDirectory.DangerousRelease(); }
    }

    // Handle по FileID может не иметь обычного открытого имени. Запрашиваем
    // нормализованное GUID-имя у уже удерживаемого объекта, не открывая путь.
    // Если ОС не может его предоставить — ветка не считается подтверждённой.
    internal static bool TryReadVerifiedTreeState(SafeFileHandle retainedDirectory, string confirmedVolumeGuidRoot,
        out WindowsNtfsDirectoryState state)
    {
        state = default;
        if (!IsGuidRoot(confirmedVolumeGuidRoot) || retainedDirectory.IsInvalid || retainedDirectory.IsClosed)
            return false;
        bool held = false;
        try
        {
            retainedDirectory.DangerousAddRef(ref held);
            return TryReadState(retainedDirectory.DangerousGetHandle(), confirmedVolumeGuidRoot,
                out state, useNormalizedName: true);
        }
        catch (ObjectDisposedException) { return false; }
        finally { if (held) retainedDirectory.DangerousRelease(); }
    }

    internal static bool IsGuidRoot(string? root)
    {
        const string prefix = @"\\?\Volume{";
        return root is { Length: 49 } && root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            root.EndsWith(@"}\", StringComparison.Ordinal) &&
            Guid.TryParseExact(root.AsSpan(prefix.Length, 36), "D", out _);
    }

    private static bool TryReadState(IntPtr handle, string expectedGuidRoot, out WindowsNtfsDirectoryState state,
        bool useNormalizedName = false)
    {
        state = default;
        if (GetFileType(handle) != FileTypeDisk ||
            !GetFileInformationByHandle(handle, out var information) ||
            !GetBasicInformation(handle, FileBasicInfo, out var basic, (uint)Marshal.SizeOf<BasicInformation>()))
            return false;

        // Два запроса должны описывать согласованные метаданные одного объекта.
        // LastAccessTime намеренно не входит в состояние: само чтение метаданных
        // может изменить время доступа на файловой системе.
        if (basic.Attributes != information.Attributes ||
            basic.CreationTime != FileTime(information.CreationTimeHigh, information.CreationTimeLow) ||
            basic.LastWriteTime != FileTime(information.LastWriteTimeHigh, information.LastWriteTimeLow))
            return false;
        var captured = new WindowsNtfsDirectoryState(information.VolumeSerial,
            ((ulong)information.IndexHigh << 32) | information.IndexLow,
            basic.Attributes, basic.CreationTime, basic.LastWriteTime, basic.ChangeTime);
        if (!captured.IsSafe) return false;

        var fs = new StringBuilder(32);
        if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0,
            out uint serial, out _, out _, fs, (uint)fs.Capacity) ||
            serial != captured.VolumeSerial || !fs.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            return false;

        // GUID-имя от ОС, не резолвинг пользовательского пути.
        // SMB не имеет Volume GUID path; не применяем DOS/NT fallback.
        // Данные полного имени не покидают этот метод/не журналируются.
        var finalName = new StringBuilder(NameCapacity);
        uint count = GetFinalPathNameByHandleW(handle, finalName, (uint)finalName.Capacity, VolumeNameGuid | (useNormalizedName ? 0u : FileNameOpened));
        if (count == 0 || count >= finalName.Capacity ||
            !finalName.ToString().StartsWith(expectedGuidRoot, StringComparison.OrdinalIgnoreCase))
            return false;

        state = captured;
        return true;
    }

    private static long FileTime(uint high, uint low) => unchecked((long)(((ulong)high << 32) | low));

    private sealed class NativeBatchSource : IWindowsDirectoryBatchSource, IDisposable
    {
        private readonly IntPtr _handle;
        private readonly string _expectedGuidRoot;
        private readonly bool _useNormalizedName;
        private readonly IntPtr _memory = Marshal.AllocHGlobal(WindowsDirectoryMetadataParser.MaximumBufferBytes);

        internal NativeBatchSource(IntPtr handle, string expectedGuidRoot, bool useNormalizedName = false)
        {
            _handle = handle;
            _expectedGuidRoot = expectedGuidRoot;
            _useNormalizedName = useNormalizedName;
        }

        public bool TryReadState(out WindowsNtfsDirectoryState state) => WindowsNtfsDirectoryMetadataReader.TryReadState(_handle, _expectedGuidRoot, out state, _useNormalizedName);

        public WindowsDirectoryBatchReadStatus ReadBatch(bool restart, byte[] zeroedBuffer)
        {
            if (zeroedBuffer.Length != WindowsDirectoryMetadataParser.MaximumBufferBytes ||
                (_memory.ToInt64() & 7) != 0) return WindowsDirectoryBatchReadStatus.Unavailable;
            // Парсинг только после успеха native call. Буфер каждый раз очищен
            // вызывающей стороной и имеет фиксированный размер, без автодоращивания.
            Marshal.Copy(zeroedBuffer, 0, _memory, zeroedBuffer.Length);
            if (!GetDirectoryInformation(_handle, restart ? FileIdBothDirectoryRestartInfo : FileIdBothDirectoryInfo,
                _memory, (uint)zeroedBuffer.Length))
                return Marshal.GetLastWin32Error() == ErrorNoMoreFiles
                    ? WindowsDirectoryBatchReadStatus.End : WindowsDirectoryBatchReadStatus.Unavailable;
            Marshal.Copy(_memory, zeroedBuffer, 0, zeroedBuffer.Length);
            return WindowsDirectoryBatchReadStatus.Data;
        }

        public void Dispose()
        {
            try { Marshal.Copy(new byte[WindowsDirectoryMetadataParser.MaximumBufferBytes], 0, _memory, WindowsDirectoryMetadataParser.MaximumBufferBytes); }
            finally { Marshal.FreeHGlobal(_memory); }
        }
    }

    // FILE_ID_DESCRIPTOR: DWORD size, enum FILE_ID_TYPE, 16-byte union.
    // FileIdType=0, 64-bit NTFS ID at union byte 8. Остаток union нулевой.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct FileIdDescriptor
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(4)] public int Type;
        [FieldOffset(8)] public ulong Id;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(SafeFileHandle volumeHint, ref FileIdDescriptor descriptor,
        uint access, FileShare share, IntPtr security, uint flags);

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

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(IntPtr handle, out ByHandleInformation information);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasicInformation(IntPtr handle, int informationClass, out BasicInformation buffer, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDirectoryInformation(IntPtr handle, int informationClass, IntPtr buffer, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(IntPtr handle, IntPtr volumeName, uint volumeNameSize,
        out uint serial, out uint maximumComponentLength, out uint flags, StringBuilder fileSystemName, uint fileSystemNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr handle, StringBuilder path, uint pathLength, uint flags);
}
