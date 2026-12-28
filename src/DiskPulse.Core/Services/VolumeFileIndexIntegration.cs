using System.Runtime.InteropServices;
using System.Text;

namespace Cleaner;

public sealed partial class VolumeFileIndexService
{
    private const string DedicatedDirectoryName = "file-index";

    /// <summary>
    /// Explicit preparation for a user-approved build. Only the fixed subdirectory of an
    /// existing trusted module data directory is created. This does not read or scan a volume.
    /// </summary>
    public static bool TryPrepareDedicatedDirectory(string trustedModuleDataDirectory,
        out VolumeFileIndexService? service)
    {
        service = null;
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var parent = FromDataDirectory(trustedModuleDataDirectory);
            if (!parent.IsSafeDirectory()) return false;
            var root = Path.GetPathRoot(parent._directory);
            if (!TryNormalizeWindowsMount(parent._directory, out var normalizedParent) ||
                !TryNormalizeWindowsMount(root, out var normalizedRoot) ||
                normalizedParent.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                return false;

            var candidate = FromDataDirectory(Path.Combine(parent._directory, DedicatedDirectoryName));
            try
            {
                if (new DirectoryInfo(candidate._directory).LinkTarget != null) return false;
            }
            catch (FileNotFoundException) { } // no existing candidate, still recheck the parent
            if (!parent.IsSafeDirectory()) return false;
            Directory.CreateDirectory(candidate._directory);
            if (!candidate.IsSafeDirectory() || !candidate.IsDedicatedDirectory()) return false;
            service = candidate;
            return true;
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { return false; }
    }

    /// <summary>
    /// The explicit opt-in integration path. Only an exact ready Windows drive-letter root
    /// is scanned, under the existing bounded read-only traversal and fresh inventory checks.
    /// Never called automatically. The application must present a notice about persisted file names.
    /// </summary>
    public Task<VolumeFileIndexWriteResult> BuildFromVolumeAsync(VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot, bool consentToPersistRelativePaths,
        VolumeTraversalLimits? traversalLimits = null, VolumeFileIndexLimits? indexLimits = null,
        CancellationToken cancellationToken = default)
    {
        if (!consentToPersistRelativePaths)
            return Task.FromResult(new VolumeFileIndexWriteResult(VolumeFileIndexStatus.ConsentRequired));
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(new VolumeFileIndexWriteResult(VolumeFileIndexStatus.UnsupportedPlatform));
        ArgumentNullException.ThrowIfNull(selectedVolume);
        if (!TryNormalizeExactDriveRoot(selectedDriveRoot, out var root))
            return Task.FromResult(new VolumeFileIndexWriteResult(VolumeFileIndexStatus.IdentityUnavailable));
        return Task.Run(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                return new VolumeFileIndexWriteResult(VolumeFileIndexStatus.Cancelled);
            try
            {
                // Та же межпроцессная блокировка, что у обычного анализа, в том числе
                // при разных каталогах standalone/PCPulse. Mutex принадлежит потоку:
                // захватываем и освобождаем его на одном worker без await.
                using var lease = StandaloneInstanceLease.TryAcquire(StandaloneInstanceLease.InstanceName + ".VolumeAnalysis");
                if (lease is null) return new VolumeFileIndexWriteResult(VolumeFileIndexStatus.Busy);
                return BuildFromVolumeCoreAsync(selectedVolume, root, traversalLimits, indexLimits,
                    cancellationToken).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                return new VolumeFileIndexWriteResult(VolumeFileIndexStatus.Unavailable);
            }
        });
    }

    /// <summary>Search only a previously verified snapshot. This does not start a traversal.</summary>
    public Task<VolumeFileIndexSearchResult> SearchVolumeAsync(VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot, string query, int maxResults = 100, long offset = 0,
        CancellationToken cancellationToken = default) =>
        RunVolumeQueryAsync<VolumeFileIndexSearchResult>(selectedVolume, selectedDriveRoot,
            status => new(status, null, [], 0),
            (root, inventory) => SearchPageAsync(selectedVolume, root, inventory, query,
                maxResults, offset, cancellationToken), cancellationToken);

    /// <summary>Проверенный поиск с фильтром наблюдаемых записей; без обхода файловой системы.</summary>
    public Task<VolumeFileIndexSearchResult> SearchVolumeFilteredAsync(VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot, string query, VolumeFileIndexSearchFilter filter, int maxResults = 100,
        long offset = 0, CancellationToken cancellationToken = default)
    {
        ValidateSearch(query, filter, maxResults, offset);
        return RunVolumeQueryAsync<VolumeFileIndexSearchResult>(selectedVolume, selectedDriveRoot,
            status => new(status, null, [], 0),
            (root, inventory) => SearchFilteredPageAsync(selectedVolume, root, inventory, query,
                filter, maxResults, offset, cancellationToken), cancellationToken);
    }

    // All user-facing snapshot queries share the same local-only admission,
    // missing-directory handling and real fresh inventory resolver.
    private Task<TResult> RunVolumeQueryAsync<TResult>(VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot,
        Func<VolumeFileIndexStatus, TResult> noResult,
        Func<string, Func<CancellationToken, VolumeInventorySnapshot>, Task<TResult>> read,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(noResult(VolumeFileIndexStatus.UnsupportedPlatform));
        ArgumentNullException.ThrowIfNull(selectedVolume);
        if (!TryNormalizeExactDriveRoot(selectedDriveRoot, out var root))
            return Task.FromResult(noResult(VolumeFileIndexStatus.IdentityUnavailable));
        if (!IsDedicatedDirectory())
            return Task.FromResult(noResult(VolumeFileIndexStatus.Unavailable));
        return Task.Run(async () =>
        {
            if (cancellationToken.IsCancellationRequested)
                return noResult(VolumeFileIndexStatus.Cancelled);
            try
            {
                var attributes = File.GetAttributes(_directory);
                if ((attributes & FileAttributes.Directory) == 0 || (attributes & UnsafeAttributes) != 0)
                    return noResult(VolumeFileIndexStatus.Unavailable);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return noResult(VolumeFileIndexStatus.Empty);
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                return noResult(VolumeFileIndexStatus.Unavailable);
            }
            var inventory = new VolumeInventoryService();
            return await read(root, inventory.Read).ConfigureAwait(false);
        });
    }

    private async Task<VolumeFileIndexWriteResult> BuildFromVolumeCoreAsync(VolumeInventoryEntry selectedVolume,
        string selectedRoot, VolumeTraversalLimits? traversalLimits, VolumeFileIndexLimits? indexLimits,
        CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows()) return new(VolumeFileIndexStatus.UnsupportedPlatform);
            if (!IsDedicatedDirectory() || !IsSafeDirectory() ||
                !TryCanonicalWindowsDirectory(_directory, out var initialCanonical))
                return new(VolumeFileIndexStatus.Unavailable);
            var inventory = new VolumeInventoryService();
            var initial = inventory.Read(token);
            if (!TryPlan(selectedVolume, selectedRoot, initialCanonical, initial, out var plan))
                return new(VolumeFileIndexStatus.IdentityUnavailable);

            VolumeInventorySnapshot ReadVerified(CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!IsSafeDirectory() || !TryCanonicalWindowsDirectory(_directory, out var canonical))
                    return new(DateTimeOffset.Now, [], false);
                var actual = inventory.Read(cancellation);
                if (!TryPlan(selectedVolume, selectedRoot, canonical, actual, out var observed) ||
                    !plan!.EquivalentTo(observed!))
                    return new(DateTimeOffset.Now, [], false);
                return actual;
            }

            var index = indexLimits ?? new VolumeFileIndexLimits();
            var requested = traversalLimits ?? new VolumeTraversalLimits();
            // The producer normally ends at its own examined-entry limit before the
            // writer's record ceiling. Byte/path ceilings still abort publication.
            var effective = requested with { MaxEntries = Math.Min(requested.MaxEntries, index.MaxRecords) };
            var traversal = new VolumeTraversalService();
            return await SaveAsync(selectedVolume, selectedRoot, ReadVerified,
                (consume, cancellation) => traversal.ScanExcludingDirectoryAsync(
                    selectedRoot, plan!.ExcludedDirectory, consume, effective, cancellation),
                index, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(VolumeFileIndexStatus.Cancelled);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return new(VolumeFileIndexStatus.Unavailable);
        }
    }

    internal sealed record TraversalIndexPlan(
        string SelectedRoot, string SelectedKey, string DataDirectory, string DataKey, string? ExcludedDirectory)
    {
        internal bool EquivalentTo(TraversalIndexPlan other) =>
            SelectedRoot.Equals(other.SelectedRoot, StringComparison.OrdinalIgnoreCase) &&
            SelectedKey == other.SelectedKey && DataKey == other.DataKey &&
            DataDirectory.Equals(other.DataDirectory, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(ExcludedDirectory, other.ExcludedDirectory, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryNormalizeExactDriveRoot(string? candidate, out string root)
    {
        root = "";
        if (candidate == null || candidate.Length != 3 || !char.IsAsciiLetter(candidate[0]) ||
            candidate[1] != ':' || candidate[2] is not ('\\' or '/'))
            return false;
        root = char.ToUpperInvariant(candidate[0]) + @":\";
        return true;
    }

    /// <summary>
    /// Pure planning from the freshly observed inventory. A different drive letter can be
    /// an alias of the same volume; remap the canonical data directory into the selected root.
    /// Distinct verified volume keys need no exclusion because traversal skips nested mounts.
    /// </summary>
    internal static bool TryPlan(VolumeInventoryEntry selected, string selectedRoot, string canonicalDataDirectory,
        VolumeInventorySnapshot snapshot, out TraversalIndexPlan? plan)
    {
        plan = null;
        if (!TryNormalizeExactDriveRoot(selectedRoot, out var actualRoot) ||
            !VolumeCapacityHistoryService.TryGetVolumeKey(selected, out var selectedKey) ||
            !TryNormalizeWindowsMount(canonicalDataDirectory, out var data) || data.Length <= 3 ||
            !IsFreshInventory(snapshot) ||
            !TryResolveReadyMountKey(snapshot, actualRoot.Replace('\\', '/'), out var scannedKey) ||
            scannedKey != selectedKey ||
            !TryResolveReadyMountKey(snapshot, data[..3], out var dataKey))
            return false;

        // Directory path is lexical, canonical long-name validated by the live caller.
        // 8.3 aliases are not compared as if they were distinct user directories.
        string? exclusion = dataKey == selectedKey ? actualRoot + data[3..].Replace('/', '\\') : null;
        plan = new(actualRoot, selectedKey, data, dataKey, exclusion);
        return true;
    }

    private static bool IsFreshInventory(VolumeInventorySnapshot? snapshot) =>
        snapshot != null && snapshot.Complete &&
        DateTimeOffset.UtcNow - snapshot.ObservedAt <= InventoryMaximumAge &&
        snapshot.ObservedAt - DateTimeOffset.UtcNow <= TimeSpan.FromMinutes(1);

    private static bool TryResolveReadyMountKey(VolumeInventorySnapshot snapshot, string mount, out string key)
    {
        key = "";
        int matches = 0;
        foreach (var entry in snapshot.Volumes)
        {
            if (!entry.MountPaths.Any(path => TryNormalizeWindowsMount(path, out var normalized) &&
                normalized.Equals(mount, StringComparison.OrdinalIgnoreCase))) continue;
            if (++matches > 1 || entry.Availability != VolumeInventoryAvailability.Available ||
                !VolumeCapacityHistoryService.TryGetVolumeKey(entry, out key))
                return false;
        }
        return matches == 1;
    }

    private static bool TryCanonicalWindowsDirectory(string directory, out string canonical)
    {
        canonical = "";
        if (!OperatingSystem.IsWindows()) return false;
        // GetFullPath alone does not expand NTFS 8.3 directory aliases. The data
        // directory already exists and has passed IsSafeDirectory (no reparse ancestors).
        var buffer = new StringBuilder(1024);
        uint length = GetLongPathName(directory, buffer, (uint)buffer.Capacity);
        if (length >= buffer.Capacity && length <= 32_767)
        {
            buffer = new StringBuilder((int)length + 1);
            length = GetLongPathName(directory, buffer, (uint)buffer.Capacity);
        }
        if (length == 0 || length >= buffer.Capacity ||
            !TryNormalizeWindowsMount(buffer.ToString(), out var normalized) || normalized.Length <= 3)
            return false;
        canonical = normalized.Replace('/', '\\');
        return true;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint capacity);

    private bool IsDedicatedDirectory() =>
        string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(_directory)),
            DedicatedDirectoryName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Explicit user-confirmed removal of recognizable index files only. No volume scan or
    /// cleanup; an unknown file at a reserved name is never removed. The empty lock remains.
    /// </summary>
    public Task<VolumeFileIndexWriteResult> ClearAsync(bool confirmed, CancellationToken cancellationToken = default)
    {
        if (!confirmed)
            return Task.FromResult(new VolumeFileIndexWriteResult(VolumeFileIndexStatus.ConsentRequired));
        return Task.Run(() => ClearCore(cancellationToken));
    }

    private VolumeFileIndexWriteResult ClearCore(CancellationToken token)
    {
        FileStream? lease = null;
        int deleted = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!IsDedicatedDirectory()) return new(VolumeFileIndexStatus.Unavailable);
            var lockStatus = TryLease(out lease);
            if (lockStatus != null) return new(lockStatus.Value);

            // Validate every existing candidate before deleting anything. Never touch
            // symlinks, directories, unknown/foreign files, or the coordination file.
            var candidates = new List<string>(6);
            foreach (var path in new[] { PrimaryPath, PendingPath, BaselinePath, BaselinePendingPath, FolderHistoryPath, FolderHistoryPendingPath })
            {
                var state = PathState(path);
                if (state == FileState.Missing) continue;
                if (state != FileState.Regular || !RecognizableOwnedData(path, token))
                    return new(VolumeFileIndexStatus.RecoveryRequired);
                candidates.Add(path);
            }
            token.ThrowIfCancellationRequested();
            foreach (var path in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!IsSafeDirectory() || PathState(path) != FileState.Regular || !RecognizableOwnedData(path, token))
                    return new(deleted > 0 ? VolumeFileIndexStatus.ClearPartial : VolumeFileIndexStatus.RecoveryRequired);
                File.Delete(path);
                deleted++;
            }
            return new(candidates.Count == 0 ? VolumeFileIndexStatus.Empty : VolumeFileIndexStatus.Cleared);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(deleted > 0 ? VolumeFileIndexStatus.ClearPartial : VolumeFileIndexStatus.Cancelled);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return new(deleted > 0 ? VolumeFileIndexStatus.ClearPartial : VolumeFileIndexStatus.Unavailable);
        }
        finally { lease?.Dispose(); }
    }

    private bool RecognizableOwnedData(string path, CancellationToken token) =>
        path == FolderHistoryPath || path == FolderHistoryPendingPath ? RecognizableFolderHistory(path, token) : RecognizableIndex(path);

    private static bool RecognizableIndex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length < Magic.Length || stream.Length > HardMaxBytes) return false;
        Span<byte> header = stackalloc byte[8];
        stream.ReadExactly(header);
        return header.SequenceEqual(Magic) || header.SequenceEqual(LegacyMagic);
    }
}
