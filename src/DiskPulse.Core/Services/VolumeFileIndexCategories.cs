namespace Cleaner;

/// <summary>Взаимоисключающие группы наблюдаемых записей файлов по имени/пути, не по содержимому.</summary>
public sealed record VolumeFileIndexCategoryResult(
    VolumeFileIndexStatus Status, VolumeFileIndexDescriptor? Snapshot,
    IReadOnlyList<VolumeAnalysisCategory> Categories)
{
    public static VolumeFileIndexCategoryResult Unavailable(VolumeFileIndexStatus status) => new(status, null, []);
}

public sealed partial class VolumeFileIndexService
{
    /// <summary>Только сохранённый снимок, один проверенный потоковый проход; никаких открытий файлов.</summary>
    public Task<VolumeFileIndexCategoryResult> FindCategoriesAsync(
        VolumeInventoryEntry selectedVolume, string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedVolume);
        ArgumentNullException.ThrowIfNull(readFreshInventory);
        return Task.Run(() =>
        {
            var categories = new CategoryQuery();
            var result = QueryCore(selectedVolume, selectedMountPath, readFreshInventory,
                categories.Observe, maxResults: 1, offset: 0, token: cancellationToken);
            if (result.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial))
                return VolumeFileIndexCategoryResult.Unavailable(result.Status);
            return cancellationToken.IsCancellationRequested
                ? VolumeFileIndexCategoryResult.Unavailable(VolumeFileIndexStatus.Cancelled)
                : categories.Finish(result.Status, result.Snapshot!);
        });
    }

    /// <summary>Одна страница записей той же категории в порядке снимка; общий парсер сверяет весь поток.</summary>
    public Task<VolumeFileIndexSearchResult> ReadCategoryPageAsync(
        VolumeInventoryEntry selectedVolume, string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        VolumeFileClass category, int maxResults = 100, long offset = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedVolume);
        ArgumentNullException.ThrowIfNull(readFreshInventory);
        if (!Enum.IsDefined(category)) throw new ArgumentOutOfRangeException(nameof(category));
        ValidateBrowsePage(maxResults, offset);
        return Task.Run(() => QueryCore(selectedVolume, selectedMountPath, readFreshInventory,
            (path, kind, length) => kind == VolumeTraversalEntryKind.File && ClassifySavedFile(path, length) == category,
            maxResults, offset, cancellationToken));
    }

    public Task<VolumeFileIndexCategoryResult> FindVolumeCategoriesAsync(
        VolumeInventoryEntry selectedVolume, string selectedDriveRoot,
        CancellationToken cancellationToken = default) =>
        RunVolumeQueryAsync<VolumeFileIndexCategoryResult>(selectedVolume, selectedDriveRoot,
            VolumeFileIndexCategoryResult.Unavailable,
            (root, inventory) => FindCategoriesAsync(selectedVolume, root, inventory, cancellationToken),
            cancellationToken);

    public Task<VolumeFileIndexSearchResult> ReadVolumeCategoryAsync(
        VolumeInventoryEntry selectedVolume, string selectedDriveRoot,
        VolumeFileClass category, int maxResults = 100, long offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(category)) throw new ArgumentOutOfRangeException(nameof(category));
        ValidateBrowsePage(maxResults, offset);
        return RunVolumeQueryAsync<VolumeFileIndexSearchResult>(selectedVolume, selectedDriveRoot,
            status => new(status, null, [], 0),
            (root, inventory) => ReadCategoryPageAsync(selectedVolume, root, inventory, category,
                maxResults, offset, cancellationToken), cancellationToken);
    }

    // Снимок хранит канонические относительные пути с '/', обе поддерживаемые
    // платформы классификатора распознают этот разделитель. Не строим путь ОС.
    // Та же эвристика, что в обычном анализе: приоритет контекста каталога,
    // затем расширения; это не подтверждение назначения/владельца файла.
    private static VolumeFileClass ClassifySavedFile(string path, long? logicalBytes) =>
        logicalBytes is >= 0 ? VolumeAnalysisAccumulator.Classify(path) : VolumeFileClass.Unknown;

    private sealed class CategoryQuery
    {
        private static readonly VolumeFileClass[] Classes = Enum.GetValues<VolumeFileClass>();
        private readonly long[] _observed = new long[Classes.Length];
        private readonly long[] _known = new long[Classes.Length];
        private readonly long[] _logical = new long[Classes.Length];
        private readonly bool[] _overflow = new bool[Classes.Length];

        // false — стандартная выборка страниц не удерживает пути.
        public bool Observe(string path, VolumeTraversalEntryKind kind, long? logicalBytes)
        {
            if (kind != VolumeTraversalEntryKind.File) return false;
            int index = (int)ClassifySavedFile(path, logicalBytes);
            _observed[index]++;
            if (logicalBytes is not long length || length < 0) return false;
            _known[index]++;
            if (length > long.MaxValue - _logical[index])
            {
                _logical[index] = long.MaxValue;
                _overflow[index] = true;
            }
            else _logical[index] += length;
            return false;
        }

        public VolumeFileIndexCategoryResult Finish(VolumeFileIndexStatus status, VolumeFileIndexDescriptor snapshot) =>
            new(status, snapshot, Array.AsReadOnly(Classes
                .Where(c => _observed[(int)c] > 0)
                .Select(c => new VolumeAnalysisCategory(c, _observed[(int)c], _known[(int)c],
                    _logical[(int)c], _overflow[(int)c]))
                .OrderByDescending(c => c.LogicalSizeOverflow)
                .ThenByDescending(c => c.LogicalBytesByName).ThenBy(c => c.Class).ToArray()));
    }
}
