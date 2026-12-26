namespace Cleaner;

/// <summary>A bounded page of directly observed child records in one saved folder.</summary>
public sealed record VolumeFileIndexBrowseResult(
    VolumeFileIndexStatus Status, VolumeFileIndexDescriptor? Snapshot, string? CanonicalFolderPath,
    IReadOnlyList<VolumeFileIndexEntry> Entries, long TotalMatches, long Offset,
    long? DirectObservedFiles, long? DirectObservedDirectories, long? DirectObservedLogicalBytes)
{
    /// <summary>Число записей-потомков по компонентному префиксу, не уникальные файлы/каталоги.
    /// Выбранный каталог не включён в счётчик. Null, если запрос не проверен.</summary>
    public long? RecursiveObservedFiles { get; init; }
    public long? RecursiveObservedDirectories { get; init; }
    /// <summary>Сумма наблюдаемых логических длин по именам; null при переполнении/неизвестной длине.</summary>
    public long? RecursiveObservedLogicalBytes { get; init; }
    /// <summary>Итоги дочерних папок только после отдельного запроса той же страницы и снимка.</summary>
    public IReadOnlyList<VolumeFileIndexChildFolderSummary> ChildFolders { get; init; } = [];
    public bool MoreMatches => TotalMatches > Offset + Entries.Count;
    public static VolumeFileIndexBrowseResult Unavailable(VolumeFileIndexStatus status) =>
        new(status, null, null, [], 0, 0, null, null, null);
}

public sealed partial class VolumeFileIndexService
{
    /// <summary>
    /// Browse the saved root ("") or an exactly identified canonical relative directory.
    /// No path is resolved against the live filesystem; children alone do not prove that the
    /// requested directory was observed. The complete bounded snapshot is integrity-checked.
    /// </summary>
    public Task<VolumeFileIndexBrowseResult> BrowsePageAsync(
        VolumeInventoryEntry selectedVolume,
        string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        string relativeFolder,
        int maxResults = 100,
        long offset = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedVolume);
        ArgumentNullException.ThrowIfNull(readFreshInventory);
        ValidateBrowsePage(maxResults, offset);
        if (!IsCanonicalBrowseFolder(relativeFolder))
            return Task.FromResult(NoBrowseResult(VolumeFileIndexStatus.InvalidFolderPath, offset));
        return Task.Run(() =>
        {
            var folder = new FolderQuery(relativeFolder);
            var result = QueryCore(selectedVolume, selectedMountPath, readFreshInventory, folder.Match,
                maxResults, offset, cancellationToken);
            // Do not leak even the accumulated counters if validation or re-identification failed.
            if (result.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial))
                return NoBrowseResult(result.Status, offset);
            if (folder.Ambiguous)
                return NoBrowseResult(VolumeFileIndexStatus.FolderAmbiguous, offset, result.Snapshot);
            if (folder.CanonicalPath == null)
                return NoBrowseResult(VolumeFileIndexStatus.FolderNotObserved, offset, result.Snapshot);
            return new VolumeFileIndexBrowseResult(result.Status, result.Snapshot, folder.CanonicalPath,
                result.Matches, result.TotalMatches, offset, folder.Files, folder.Directories,
                folder.Overflow ? null : folder.LogicalBytes)
            {
                RecursiveObservedFiles = folder.RecursiveFiles,
                RecursiveObservedDirectories = folder.RecursiveDirectories,
                RecursiveObservedLogicalBytes = folder.RecursiveOverflow ? null : folder.RecursiveLogicalBytes
            };
        });
    }

    /// <summary>Production Windows entry point; uses the same local-only snapshot admission as search.</summary>
    public Task<VolumeFileIndexBrowseResult> BrowseVolumeAsync(
        VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot,
        string relativeFolder,
        int maxResults = 100,
        long offset = 0,
        CancellationToken cancellationToken = default)
    {
        ValidateBrowsePage(maxResults, offset);
        if (!IsCanonicalBrowseFolder(relativeFolder))
            return Task.FromResult(NoBrowseResult(VolumeFileIndexStatus.InvalidFolderPath, offset));
        return RunVolumeQueryAsync<VolumeFileIndexBrowseResult>(selectedVolume, selectedDriveRoot,
            status => NoBrowseResult(status, offset),
            (root, inventory) => BrowsePageAsync(selectedVolume, root, inventory, relativeFolder,
                maxResults, offset, cancellationToken), cancellationToken);
    }

    private static void ValidateBrowsePage(int maxResults, long offset)
    {
        if (maxResults is < 1 or > MaxSearchResults)
            throw new ArgumentOutOfRangeException(nameof(maxResults));
        if (offset is < 0 or > HardMaxRecords)
            throw new ArgumentOutOfRangeException(nameof(offset));
    }

    private static bool IsCanonicalBrowseFolder(string? path) =>
        path == "" || (TryNormalizeRelativePath(path, out var normalized) &&
            string.Equals(path, normalized, StringComparison.Ordinal));

    private static VolumeFileIndexBrowseResult NoBrowseResult(VolumeFileIndexStatus status, long offset,
        VolumeFileIndexDescriptor? snapshot = null) =>
        new(status, snapshot, null, [], 0, offset, null, null, null);

    // Per-query bounded metadata only; the validated reader keeps at most one page of paths.
    // The selected directory record might appear later than its children in a malformed or
    // externally generated snapshot; no results escape until the entire stream is checked.
    private sealed class FolderQuery
    {
        private readonly string _requested;
        private bool _caseCollision, _exactFile;
        private string? _observedPrefixSpelling;
        public string? CanonicalPath { get; private set; }
        public bool Ambiguous => _caseCollision || (CanonicalPath != null && _exactFile);
        public long Files { get; private set; }
        public long Directories { get; private set; }
        public long LogicalBytes { get; private set; }
        public bool Overflow { get; private set; }
        public long RecursiveFiles { get; private set; }
        public long RecursiveDirectories { get; private set; }
        public long RecursiveLogicalBytes { get; private set; }
        public bool RecursiveOverflow { get; private set; }

        public FolderQuery(string requested)
        {
            _requested = requested;
            // Traversal counts the selected root, without a corresponding emitted index entry.
            if (requested.Length == 0) CanonicalPath = "";
        }

        public bool Match(string path, VolumeTraversalEntryKind kind, long? logicalBytes)
        {
            if (_requested.Length > 0 && path.Equals(_requested, StringComparison.OrdinalIgnoreCase))
            {
                if (kind == VolumeTraversalEntryKind.Directory)
                {
                    if (CanonicalPath != null && !CanonicalPath.Equals(path, StringComparison.Ordinal))
                        _caseCollision = true;
                    CanonicalPath ??= path;
                    if (_observedPrefixSpelling != null && !_observedPrefixSpelling.Equals(path, StringComparison.Ordinal))
                        _caseCollision = true;
                }
                else
                {
                    // Same case-insensitive name observed as both directory and file is not
                    // a verified navigable directory. File-only names are never directories.
                    _exactFile = true;
                }
                return false;
            }

            // Проверяем именно компоненты пути: Directory2 не потомок Directory.
            // Для корня любое имя является потомком. Суммы считают записи, а не
            // уникальные физические объекты; промежуточные каталоги не реконструируются.
            int prefixLength = _requested.Length;
            bool descendant = prefixLength == 0 ||
                (path.Length > prefixLength && path[prefixLength] == '/' &&
                 path.AsSpan(0, prefixLength).Equals(_requested.AsSpan(), StringComparison.OrdinalIgnoreCase));
            if (!descendant) return false;
            if (prefixLength > 0)
            {
                // Проверяем регистр префикса для ВСЕХ потомков, а не только прямых:
                // иначе кейс-коллизия глубокой записи незаметно исказит итог папки.
                var prefix = path.AsSpan(0, prefixLength);
                if ((_observedPrefixSpelling != null && !prefix.Equals(_observedPrefixSpelling.AsSpan(), StringComparison.Ordinal)) ||
                    (CanonicalPath != null && !prefix.Equals(CanonicalPath.AsSpan(), StringComparison.Ordinal)))
                    _caseCollision = true;
                _observedPrefixSpelling ??= path[..prefixLength];
            }

            if (kind == VolumeTraversalEntryKind.Directory)
                RecursiveDirectories++;
            else
            {
                RecursiveFiles++;
                if (logicalBytes is not long length || length < 0 || length > long.MaxValue - RecursiveLogicalBytes)
                    RecursiveOverflow = true;
                else if (!RecursiveOverflow)
                    RecursiveLogicalBytes += length;
            }

            // Страницы и непосредственные итоги остаются ограниченными прямыми детьми.
            int slash = path.LastIndexOf('/');
            bool direct = prefixLength == 0 ? slash < 0 : slash == prefixLength;
            if (!direct) return false;

            if (kind == VolumeTraversalEntryKind.Directory)
                Directories++;
            else
            {
                Files++;
                if (logicalBytes is not long length || length < 0 || length > long.MaxValue - LogicalBytes)
                    Overflow = true;
                else if (!Overflow)
                    LogicalBytes += length;
            }
            return true;
        }
    }
}
