namespace Cleaner;

/// <summary>Только наблюдаемые потомки одной записи дочерней папки; null при неоднозначности или переполнении.</summary>
public sealed record VolumeFileIndexChildFolderSummary(
    string RelativePath, bool Ambiguous, long? ObservedFiles,
    long? ObservedDirectories, long? LogicalBytesByName);

public sealed partial class VolumeFileIndexService
{
    /// <summary>
    /// Сначала проверенная страница прямых детей, затем один проход по тому же
    /// снимку для итогов папок только этой страницы. Смена checksum исключает
    /// объединение двух разных снимков. Ни один путь не открывается на томе.
    /// </summary>
    public async Task<VolumeFileIndexBrowseResult> BrowsePageWithChildFoldersAsync(
        VolumeInventoryEntry selectedVolume, string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        string relativeFolder, int maxResults = 100, long offset = 0,
        CancellationToken cancellationToken = default)
    {
        var page = await BrowsePageAsync(selectedVolume, selectedMountPath, readFreshInventory,
            relativeFolder, maxResults, offset, cancellationToken).ConfigureAwait(false);
        if (page.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial) ||
            page.Snapshot is null || page.CanonicalFolderPath is null)
            return page;
        if (cancellationToken.IsCancellationRequested)
            return NoBrowseResult(VolumeFileIndexStatus.Cancelled, offset);
        var query = new ChildFolderQuery(page.CanonicalFolderPath, page.Entries);
        if (query.Count == 0) return page;
        return await Task.Run(() =>
        {
            var result = QueryCore(selectedVolume, selectedMountPath, readFreshInventory, query.Observe,
                maxResults: 1, offset: 0, token: cancellationToken);
            if (result.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial))
                return NoBrowseResult(result.Status, offset);
            if (page.Snapshot != result.Snapshot)
                return NoBrowseResult(VolumeFileIndexStatus.SnapshotChanged, offset);
            if (cancellationToken.IsCancellationRequested)
                return NoBrowseResult(VolumeFileIndexStatus.Cancelled, offset);
            return page with { ChildFolders = query.Finish() };
        }).ConfigureAwait(false);
    }

    public Task<VolumeFileIndexBrowseResult> BrowseVolumeWithChildFoldersAsync(
        VolumeInventoryEntry selectedVolume, string selectedDriveRoot, string relativeFolder,
        int maxResults = 100, long offset = 0, CancellationToken cancellationToken = default)
    {
        ValidateBrowsePage(maxResults, offset);
        if (!IsCanonicalBrowseFolder(relativeFolder))
            return Task.FromResult(NoBrowseResult(VolumeFileIndexStatus.InvalidFolderPath, offset));
        return RunVolumeQueryAsync<VolumeFileIndexBrowseResult>(selectedVolume, selectedDriveRoot,
            status => NoBrowseResult(status, offset),
            (root, inventory) => BrowsePageWithChildFoldersAsync(selectedVolume, root, inventory,
                relativeFolder, maxResults, offset, cancellationToken), cancellationToken);
    }

    private sealed class ChildFolderQuery
    {
        private sealed class Counter(string path)
        {
            public string Path { get; } = path;
            public bool Ambiguous;
            public bool ObservedDirectory;
            public long Files, Directories, Bytes;
            public bool Overflow;
        }

        private readonly string _parent;
        private readonly Dictionary<string, Counter> _groups = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _exactPaths = [];
        private readonly HashSet<string> _uniqueExact = new(StringComparer.Ordinal);
        public int Count => _groups.Count;

        public ChildFolderQuery(string parent, IReadOnlyList<VolumeFileIndexEntry> entries)
        {
            _parent = parent;
            foreach (var child in entries)
            {
                if (child.Kind != VolumeTraversalEntryKind.Directory) continue;
                if (_uniqueExact.Add(child.RelativePath)) _exactPaths.Add(child.RelativePath);
                if (!_groups.TryGetValue(child.RelativePath, out var existing))
                    _groups.Add(child.RelativePath, new Counter(child.RelativePath));
                else if (!existing.Path.Equals(child.RelativePath, StringComparison.Ordinal))
                    existing.Ambiguous = true;
            }
        }

        // Для каждой записи находим ровно один прямой компонент нужной папки.
        // Остальные ветви и папки других страниц не накапливаются.
        public bool Observe(string path, VolumeTraversalEntryKind kind, long? logicalBytes)
        {
            int start = 0;
            if (_parent.Length != 0)
            {
                if (path.Length <= _parent.Length || path[_parent.Length] != '/' ||
                    !path.AsSpan(0, _parent.Length).Equals(_parent.AsSpan(), StringComparison.Ordinal))
                    return false;
                start = _parent.Length + 1;
            }
            int next = path.IndexOf('/', start);
            string child = next < 0 ? path : path[..next];
            if (!_groups.TryGetValue(child, out var counter)) return false;
            if (!counter.Path.Equals(child, StringComparison.Ordinal))
                counter.Ambiguous = true;
            if (next < 0)
            {
                if (kind == VolumeTraversalEntryKind.Directory) counter.ObservedDirectory = true;
                else counter.Ambiguous = true; // имя одновременно файл и папка
                return false;
            }
            if (kind == VolumeTraversalEntryKind.Directory)
                counter.Directories++;
            else
            {
                counter.Files++;
                if (logicalBytes is not long length || length < 0 || length > long.MaxValue - counter.Bytes)
                    counter.Overflow = true;
                else if (!counter.Overflow) counter.Bytes += length;
            }
            return false; // Парсер не выделяет дополнительную страницу результатов.
        }

        public IReadOnlyList<VolumeFileIndexChildFolderSummary> Finish() =>
            Array.AsReadOnly(_exactPaths.Select(path =>
            {
                var value = _groups[path];
                bool ambiguous = value.Ambiguous || !value.ObservedDirectory;
                return new VolumeFileIndexChildFolderSummary(path, ambiguous,
                    ambiguous ? null : value.Files,
                    ambiguous ? null : value.Directories,
                    ambiguous || value.Overflow ? null : value.Bytes);
            }).ToArray());
    }
}
