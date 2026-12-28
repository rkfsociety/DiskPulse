using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Cleaner;

/// <summary>Статус явного отдельного наблюдения только файлов непосредственно в корне.</summary>
public enum VolumeRootAllocationStatus
{
    Observed, ConsentRequired, Unsupported, Unavailable, Busy, Cancelled, LimitReached
}

/// <summary>
/// AllocationSize, сообщённый NTFS, для непосредственных обычных файлов корня.
/// Не физические уникальные блоки тома, не объём диска и не объём освобождения.
/// Подкаталоги, дополнительные потоки, метаданные ФС и ссылки вне корня не учтены.
/// </summary>
public sealed record VolumeRootAllocationResult(VolumeRootAllocationStatus Status)
{
    public DateTimeOffset? ObservedAtUtc { get; init; }
    public int? FileEntries { get; init; }
    public int? ObservedUniqueFiles { get; init; }
    public int? KnownAllocationFiles { get; init; }
    public int? UnknownAllocationFiles { get; init; }
    public int? SkippedUnsafeEntries { get; init; }
    public int? DirectoryEntriesNotIncluded { get; init; }
    public long? KnownReportedAllocationBytes { get; init; }
    public long? CompleteObservedRootFileAllocationBytes { get; init; }

    internal static VolumeRootAllocationResult FromObservation(WindowsDirectoryAllocationResult result)
    {
        if (result.Status != WindowsDirectoryLookupStatus.Observed || result.Summary is not {} summary)
            return new(result.Status switch
            {
                WindowsDirectoryLookupStatus.ConsentRequired => VolumeRootAllocationStatus.ConsentRequired,
                WindowsDirectoryLookupStatus.Cancelled => VolumeRootAllocationStatus.Cancelled,
                WindowsDirectoryLookupStatus.LimitReached or WindowsDirectoryLookupStatus.TimeLimit => VolumeRootAllocationStatus.LimitReached,
                _ => VolumeRootAllocationStatus.Unavailable
            });
        return new(VolumeRootAllocationStatus.Observed)
        {
            ObservedAtUtc = DateTimeOffset.UtcNow,
            FileEntries = summary.OrdinaryFileEntries,
            ObservedUniqueFiles = summary.ObservedUniqueFiles,
            KnownAllocationFiles = summary.KnownAllocationFiles,
            UnknownAllocationFiles = summary.UnknownAllocationFiles,
            SkippedUnsafeEntries = summary.SkippedUnsafeEntries,
            DirectoryEntriesNotIncluded = summary.ObservedDirectoryEntries,
            KnownReportedAllocationBytes = summary.KnownAllocationFiles > 0 ||
                summary.CompleteObservedDirectoryFileAllocationBytes.HasValue ? summary.KnownReportedAllocationBytes : null,
            CompleteObservedRootFileAllocationBytes = summary.CompleteObservedDirectoryFileAllocationBytes
        };
    }
}

internal static class WindowsRootAllocationSelection
{
    // Только exact drive-letter root из наблюдаемого Fixed NTFS с системным GUID.
    // Это admission, не доказательство того, что носитель остался подключён.
    internal static bool TryPlan(VolumeInventoryEntry selected, string selectedRoot, out string drive, out string guid)
    {
        drive = guid = "";
        if (!VolumeFileIndexService.TryNormalizeExactDriveRoot(selectedRoot, out var normalized) ||
            selected.Kind != VolumeInventoryKind.Fixed ||
            selected.Availability != VolumeInventoryAvailability.Available ||
            !string.Equals(selected.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
            !IsGuidRoot(selected.LogicalId) ||
            !selected.MountPaths.Any(path => VolumeFileIndexService.TryNormalizeExactDriveRoot(path, out var actual) &&
                actual.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
            return false;
        drive = normalized;
        guid = selected.LogicalId;
        return true;
    }

    private static bool IsGuidRoot(string? root)
    {
        const string prefix = @"\\?\Volume{";
        return root is { Length: 49 } && root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            root.EndsWith(@"}\", StringComparison.Ordinal) &&
            Guid.TryParseExact(root.AsSpan(prefix.Length, 36), "D", out _);
    }
}

/// <summary>
/// Не обходит дерево, не открывает дочерние объекты и никогда не создаёт
/// DASD handle. Открывает только GUID-корень локального Fixed NTFS как каталог,
/// под ограниченным токеном в рамках обычных ACL. OPEN_NO_RECALL ограничивает
/// запрос, но не обещает поведения произвольных сторонних фильтров.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsRootDirectoryAllocation
{
    internal static VolumeRootAllocationResult Observe(VolumeInventoryEntry selected, string selectedRoot,
        CancellationToken token) =>
        WithVerifiedRoot(selected, selectedRoot, token,
            (directory, guid, state) => VolumeRootAllocationResult.FromObservation(
                WindowsNtfsDirectoryMetadataReader.ObserveFileAllocation(directory, guid, state, true, token)),
            new VolumeRootAllocationResult(VolumeRootAllocationStatus.Unsupported),
            new VolumeRootAllocationResult(VolumeRootAllocationStatus.Unavailable),
            new VolumeRootAllocationResult(VolumeRootAllocationStatus.Cancelled));

    /// <summary>
    /// Единственный владелец подтверждённого GUID root directory handle.
    /// Callback только внутренний, синхронный, не возвращает handle. Все
    /// вызовы выполняются в ограниченном ACL/placeholder scope; root-only
    /// и рекурсивный анализ используют одинаковые проверки.
    /// </summary>
    internal static TResult WithVerifiedRoot<TResult>(VolumeInventoryEntry selected, string selectedRoot,
        CancellationToken token, Func<SafeFileHandle, string, WindowsNtfsDirectoryState, TResult> observe,
        TResult unsupported, TResult unavailable, TResult cancelled)
    {
        if (!WindowsRootAllocationSelection.TryPlan(selected, selectedRoot, out var root, out var guid))
            return unsupported;
        if (token.IsCancellationRequested) return cancelled;
        return WindowsMetadataAclScope.Run(
            () => WindowsPlaceholderExposure.Run(
                () => ObserveUnderOrdinaryAcl(root, guid, token, observe, unavailable, cancelled), unavailable),
            unavailable);
    }

    private const uint FixedDrive = 3;
    private const uint ReadDirectoryMetadata = 0x00000081; // LIST_DIRECTORY | READ_ATTRIBUTES
    private const uint OpenExisting = 3;
    private const uint DirectoryFlags = 0x02000000 | 0x00200000 | 0x00100000; // BACKUP_SEMANTICS | OPEN_REPARSE_POINT | OPEN_NO_RECALL
    private const uint GuidOpenedName = 1 | 8;
    private const uint FailCriticalErrors = 1;

    private static TResult ObserveUnderOrdinaryAcl<TResult>(string root, string guid, CancellationToken token,
        Func<SafeFileHandle, string, WindowsNtfsDirectoryState, TResult> observe, TResult unavailable, TResult cancelled)
    {
        if (!SetThreadErrorMode(FailCriticalErrors, out uint previousMode)) return unavailable;
        try
        {
            if (token.IsCancellationRequested) return cancelled;
            if (!MatchLiveMount(root, guid)) return unavailable;
            if (!WindowsMetadataAclScope.CurrentTokenExcludesBackupRestore()) return unavailable;
            // Хвостовой '\' обязателен: это файловый каталог, не raw volume.
            using var directory = CreateFileW(guid, ReadDirectoryMetadata,
                FileShare.Read | FileShare.Write | FileShare.Delete, IntPtr.Zero,
                OpenExisting, DirectoryFlags, IntPtr.Zero);
            if (directory.IsInvalid || !VerifyExactRoot(directory, guid) ||
                !WindowsNtfsDirectoryMetadataReader.TryReadVerifiedState(directory, guid, out var state) ||
                (state.Attributes & (0x200u | 0x800u | 0x4000u)) != 0 ||
                !MatchLiveMount(root, guid)) return unavailable;
            var result = observe(directory, guid, state);
            if (token.IsCancellationRequested) return cancelled;
            if (!MatchLiveMount(root, guid) || !VerifyExactRoot(directory, guid))
                return unavailable;
            return result;
        }
        finally { _ = SetThreadErrorMode(previousMode, out _); }
    }

    private static bool MatchLiveMount(string root, string expectedGuid)
    {
        if (GetDriveTypeW(root) != FixedDrive || GetDriveTypeW(expectedGuid) != FixedDrive) return false;
        var current = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPointW(root, current, (uint)current.Capacity) ||
            !current.ToString().Equals(expectedGuid, StringComparison.OrdinalIgnoreCase)) return false;
        var fileSystem = new StringBuilder(32);
        return GetVolumeInformationW(expectedGuid, IntPtr.Zero, 0, out _, out _, out _, fileSystem, (uint)fileSystem.Capacity) &&
            fileSystem.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase);
    }

    private static bool VerifyExactRoot(SafeFileHandle directory, string guid)
    {
        var name = new StringBuilder(128);
        uint count = GetFinalPathNameByHandleW(directory, name, (uint)name.Capacity, GuidOpenedName);
        if (count == 0 || count >= name.Capacity) return false;
        // Handle обязан представлять именно корень, а не произвольный путь
        // с совпадающим GUID-префиксом. Тип directory проверяется отдельно.
        var actual = name.ToString();
        return actual.Equals(guid, StringComparison.OrdinalIgnoreCase) ||
            actual.Equals(guid.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder guid, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string root, IntPtr volumeName, uint volumeNameSize,
        out uint serial, out uint maximumComponentLength, out uint flags, StringBuilder fileSystem, uint fileSystemSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint mode, out uint oldMode);
}


/// <summary>
/// На Windows 10 1709+ скрытие атрибутов placeholders задаётся compatibility
/// mode. В этом запросе явно раскрываем их, иначе нельзя доверять признакам
/// reparse/offline/sparse из выдачи. Не меняем process-wide mode.
/// Отсутствие API/ошибка — безопасная недоступность, не fallback.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsPlaceholderExposure
{
    private const sbyte Expose = 2;

    internal static TResult Run<TResult>(Func<TResult> operation, TResult denied)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299)) return denied;
        try
        {
            sbyte previous = RtlSetThreadPlaceholderCompatibilityMode(Expose);
            if (previous is < 0 or > Expose) return denied;
            TResult result = denied;
            bool restored = false;
            try
            {
                if (RtlQueryThreadPlaceholderCompatibilityMode() == Expose)
                    result = operation();
            }
            finally
            {
                // Возвращаем именно прежний thread mode, включая 0 (application default).
                restored = RtlSetThreadPlaceholderCompatibilityMode(previous) >= 0 &&
                    RtlQueryThreadPlaceholderCompatibilityMode() == previous;
            }
            return restored ? result : denied;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return denied;
        }
    }

    internal static sbyte ReadModeForDiagnostics() => RtlQueryThreadPlaceholderCompatibilityMode();

    // Microsoft documents both functions as CHAR (signed 8-bit return/mode).
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern sbyte RtlSetThreadPlaceholderCompatibilityMode(sbyte mode);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern sbyte RtlQueryThreadPlaceholderCompatibilityMode();
}
