namespace Cleaner;

/// <summary>Наибольшие наблюдаемые записи файлов по логической длине, не по физически занятому месту.</summary>
public sealed record VolumeFileIndexLargestFilesResult(
    VolumeFileIndexStatus Status, VolumeFileIndexDescriptor? Snapshot,
    IReadOnlyList<VolumeFileIndexEntry> Files, long ObservedFileRecords)
{
    public static VolumeFileIndexLargestFilesResult Unavailable(VolumeFileIndexStatus status) =>
        new(status, null, [], 0);
}

public sealed partial class VolumeFileIndexService
{
    public const int LargestFilesLimit = 100;

    /// <summary>
    /// Проверенный линейный проход по уже сохранённому снимку. Не запускает обход
    /// тома и не открывает реальные файлы. Удерживает не более 100 записей путей.
    /// </summary>
    public Task<VolumeFileIndexLargestFilesResult> FindLargestFilesAsync(
        VolumeInventoryEntry selectedVolume, string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedVolume);
        ArgumentNullException.ThrowIfNull(readFreshInventory);
        return Task.Run(() =>
        {
            var query = new LargestFilesQuery();
            var result = QueryCore(selectedVolume, selectedMountPath, readFreshInventory,
                query.Observe, maxResults: 1, offset: 0, token: cancellationToken);
            if (result.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial))
                return VolumeFileIndexLargestFilesResult.Unavailable(result.Status);
            return cancellationToken.IsCancellationRequested
                ? VolumeFileIndexLargestFilesResult.Unavailable(VolumeFileIndexStatus.Cancelled)
                : query.Finish(result.Status, result.Snapshot!);
        });
    }

    public Task<VolumeFileIndexLargestFilesResult> FindVolumeLargestFilesAsync(
        VolumeInventoryEntry selectedVolume, string selectedDriveRoot,
        CancellationToken cancellationToken = default) =>
        RunVolumeQueryAsync<VolumeFileIndexLargestFilesResult>(selectedVolume, selectedDriveRoot,
            VolumeFileIndexLargestFilesResult.Unavailable,
            (root, inventory) => FindLargestFilesAsync(selectedVolume, root, inventory, cancellationToken),
            cancellationToken);

    private sealed class LargestFilesQuery
    {
        // Минимум очереди — худший из удерживаемых файлов. При равной длине
        // оставляем канонические пути с меньшим ordinal-порядком. Одинаковые
        // записи не сливаем: снимок не гарантирует уникальность физических файлов.
        private static readonly IComparer<(long Bytes, string Path)> WorstFirst =
            Comparer<(long Bytes, string Path)>.Create((left, right) =>
            {
                int size = left.Bytes.CompareTo(right.Bytes);
                return size != 0 ? size : StringComparer.Ordinal.Compare(right.Path, left.Path);
            });

        private readonly PriorityQueue<VolumeFileIndexEntry, (long Bytes, string Path)> _files =
            new(LargestFilesLimit, WorstFirst);
        private long _observed;

        // false: обычный парсер не сохраняет дополнительную страницу совпадений.
        public bool Observe(string path, VolumeTraversalEntryKind kind, long? logicalBytes)
        {
            if (kind != VolumeTraversalEntryKind.File || logicalBytes is not long length)
                return false;
            _observed++; // Не больше HardMaxRecords, проверяет сам парсер.
            var priority = (length, path);
            if (_files.Count == LargestFilesLimit)
            {
                if (_files.TryPeek(out _, out var worst) && WorstFirst.Compare(priority, worst) <= 0)
                    return false;
                _files.Dequeue();
            }
            _files.Enqueue(new(path, kind, length), priority);
            return false;
        }

        public VolumeFileIndexLargestFilesResult Finish(VolumeFileIndexStatus status,
            VolumeFileIndexDescriptor snapshot) =>
            new(status, snapshot, Array.AsReadOnly(_files.UnorderedItems
                .Select(item => item.Element)
                .OrderByDescending(item => item.LogicalBytes)
                .ThenBy(item => item.RelativePath, StringComparer.Ordinal).ToArray()), _observed);
    }
}
