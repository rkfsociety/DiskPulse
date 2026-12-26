namespace Cleaner;

/// <summary>Кандидат на сравнение только по логической длине. RecordCount — число записей путей, не уникальных файлов.</summary>
public sealed record VolumeFileIndexSizeCandidate(long LogicalBytes, long RecordCount);

/// <summary>Ограниченная выборка групп сходного размера; содержимое файлов не проверялось.</summary>
public sealed record VolumeFileIndexSizeCandidateResult(
    VolumeFileIndexStatus Status, VolumeFileIndexDescriptor? Snapshot,
    IReadOnlyList<VolumeFileIndexSizeCandidate> Groups,
    int TrackedDistinctSizes, int CandidateGroupsInTrackedSizes, bool DistinctSizeLimitReached)
{
    public static VolumeFileIndexSizeCandidateResult Unavailable(VolumeFileIndexStatus status) =>
        new(status, null, [], 0, 0, false);
}

public sealed partial class VolumeFileIndexService
{
    public const int SizeCandidateDistinctLimit = 4096;
    public const int SizeCandidateGroupLimit = 20;

    /// <summary>
    /// Один проверенный проход по существующему снимку. Учитываются только самые
    /// большие положительные длины; в памяти не сохраняются строки путей.
    /// </summary>
    public Task<VolumeFileIndexSizeCandidateResult> FindSizeCandidatesAsync(
        VolumeInventoryEntry selectedVolume, string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedVolume);
        ArgumentNullException.ThrowIfNull(readFreshInventory);
        return Task.Run(() =>
        {
            var sizes = new SizeCandidateQuery();
            var result = QueryCore(selectedVolume, selectedMountPath, readFreshInventory,
                sizes.Observe, maxResults: 1, offset: 0, token: cancellationToken);
            if (result.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial))
                return VolumeFileIndexSizeCandidateResult.Unavailable(result.Status);
            // QueryCore проверил весь checksum и свежий идентификатор тома.
            // Никаких промежуточных результатов при отказе или отмене.
            return cancellationToken.IsCancellationRequested
                ? VolumeFileIndexSizeCandidateResult.Unavailable(VolumeFileIndexStatus.Cancelled)
                : sizes.Finish(result.Status, result.Snapshot!);
        });
    }

    /// <summary>Проверенная страница записей файлов точно указанной положительной логической длины.</summary>
    public Task<VolumeFileIndexSearchResult> ReadSameSizePageAsync(
        VolumeInventoryEntry selectedVolume, string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        long logicalBytes, int maxResults = 100, long offset = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedVolume);
        ArgumentNullException.ThrowIfNull(readFreshInventory);
        if (logicalBytes <= 0) throw new ArgumentOutOfRangeException(nameof(logicalBytes));
        ValidateBrowsePage(maxResults, offset);
        return Task.Run(() => QueryCore(selectedVolume, selectedMountPath, readFreshInventory,
            (_, kind, length) => kind == VolumeTraversalEntryKind.File && length == logicalBytes,
            maxResults, offset, cancellationToken));
    }

    public Task<VolumeFileIndexSizeCandidateResult> FindVolumeSizeCandidatesAsync(
        VolumeInventoryEntry selectedVolume, string selectedDriveRoot,
        CancellationToken cancellationToken = default) =>
        RunVolumeQueryAsync<VolumeFileIndexSizeCandidateResult>(selectedVolume, selectedDriveRoot,
            VolumeFileIndexSizeCandidateResult.Unavailable,
            (root, inventory) => FindSizeCandidatesAsync(selectedVolume, root, inventory, cancellationToken),
            cancellationToken);

    public Task<VolumeFileIndexSearchResult> ReadVolumeSameSizeAsync(
        VolumeInventoryEntry selectedVolume, string selectedDriveRoot,
        long logicalBytes, int maxResults = 100, long offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (logicalBytes <= 0) throw new ArgumentOutOfRangeException(nameof(logicalBytes));
        ValidateBrowsePage(maxResults, offset);
        return RunVolumeQueryAsync<VolumeFileIndexSearchResult>(selectedVolume, selectedDriveRoot,
            status => new(status, null, [], 0),
            (root, inventory) => ReadSameSizePageAsync(selectedVolume, root, inventory, logicalBytes,
                maxResults, offset, cancellationToken), cancellationToken);
    }

    private sealed class SizeCandidateQuery
    {
        private readonly Dictionary<long, long> _counts = new();
        private readonly SortedSet<long> _lengths = new();
        private bool _limitReached;

        // Callback возвращает false: стандартный постраничный парсер не удерживает пути.
        public bool Observe(string path, VolumeTraversalEntryKind kind, long? logicalBytes)
        {
            if (kind != VolumeTraversalEntryKind.File || logicalBytes is not long length || length <= 0)
                return false;
            if (_counts.TryGetValue(length, out long count))
            {
                _counts[length] = count + 1; // <= HardMaxRecords, проверяет парсер
                return false;
            }
            if (_counts.Count >= SizeCandidateDistinctLimit)
            {
                _limitReached = true;
                long smallest = _lengths.Min;
                if (length <= smallest) return false;
                _lengths.Remove(smallest);
                _counts.Remove(smallest);
            }
            // Порог минимального удерживаемого размера монотонно растёт.
            // Поэтому финальные размеры ни разу не были пропущены/вытеснены,
            // и их количества точны за весь поток, а не только за его часть.
            _lengths.Add(length);
            _counts.Add(length, 1);
            return false;
        }

        public VolumeFileIndexSizeCandidateResult Finish(VolumeFileIndexStatus status,
            VolumeFileIndexDescriptor snapshot)
        {
            int groups = 0;
            var shown = new List<VolumeFileIndexSizeCandidate>(SizeCandidateGroupLimit);
            foreach (long length in _lengths.Reverse())
            {
                long count = _counts[length];
                if (count < 2) continue;
                groups++;
                if (shown.Count < SizeCandidateGroupLimit) shown.Add(new(length, count));
            }
            return new(status, snapshot, shown.AsReadOnly(), _counts.Count, groups, _limitReached);
        }
    }
}
