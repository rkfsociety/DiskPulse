namespace Cleaner;

internal enum ContentPairPlanStatus
{
    Ready, ConsentRequired, InvalidSelection, LimitReached, SnapshotChanged,
    PathNotObserved, AmbiguousPath, MetadataMismatch, IndexUnavailable
}

/// <summary>
/// Подтверждена только пара записей сохранённого снимка, не объекты файловой системы.
/// Относительные пути не являются разрешением открыть файлы.
/// </summary>
internal sealed record SavedContentPairPlan(
    VolumeFileIndexDescriptor Snapshot, string FirstRelativePath, string SecondRelativePath, long ExpectedLength);

internal sealed record ContentPairPlanResult(
    ContentPairPlanStatus Status, SavedContentPairPlan? Pair = null, VolumeFileIndexStatus? SnapshotStatus = null);

public sealed partial class VolumeFileIndexService
{
    /// <summary>
    /// Метаданные будущей явной проверки пары из группы совпадающих длин.
    /// Только локальный сохранённый снимок; не открывает реальные файлы и не запускает обход.
    /// </summary>
    internal Task<ContentPairPlanResult> PlanContentPairAsync(
        VolumeInventoryEntry selectedVolume, string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        VolumeFileIndexDescriptor expectedSnapshot, string firstPath, string secondPath,
        long logicalBytes, bool consentToReadContents, CancellationToken cancellationToken = default)
    {
        if (!consentToReadContents)
            return Task.FromResult(new ContentPairPlanResult(ContentPairPlanStatus.ConsentRequired));
        ArgumentNullException.ThrowIfNull(selectedVolume);
        ArgumentNullException.ThrowIfNull(readFreshInventory);
        if (ValidateContentPair(expectedSnapshot, firstPath, secondPath, logicalBytes) is { } invalid)
            return Task.FromResult(new ContentPairPlanResult(invalid));

        return Task.Run(() =>
        {
            var first = new ContentPairObservation(firstPath);
            var second = new ContentPairObservation(secondPath);
            var read = QueryCore(selectedVolume, selectedMountPath, readFreshInventory,
                (path, kind, length) =>
                {
                    first.Observe(path, kind, length, logicalBytes);
                    second.Observe(path, kind, length, logicalBytes);
                    return false; // Не сохраняем ни одной страницы дополнительных путей.
                }, maxResults: 1, offset: 0, token: cancellationToken);
            if (read.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial) ||
                read.Snapshot is not { } actual)
                return new ContentPairPlanResult(ContentPairPlanStatus.IndexUnavailable, SnapshotStatus: read.Status);
            if (cancellationToken.IsCancellationRequested)
                return new ContentPairPlanResult(ContentPairPlanStatus.IndexUnavailable, SnapshotStatus: VolumeFileIndexStatus.Cancelled);
            // Проверенная контрольная сумма входит в равенство дескрипторов. Совпадение
            // времени, количества записей и ключа тома само по себе недостаточно.
            if (actual != expectedSnapshot)
                return new ContentPairPlanResult(ContentPairPlanStatus.SnapshotChanged, SnapshotStatus: read.Status);
            if (first.Ambiguous || second.Ambiguous)
                return new ContentPairPlanResult(ContentPairPlanStatus.AmbiguousPath, SnapshotStatus: read.Status);
            if (first.Count == 0 || second.Count == 0)
                return new ContentPairPlanResult(ContentPairPlanStatus.PathNotObserved, SnapshotStatus: read.Status);
            if (!first.MetadataMatches || !second.MetadataMatches)
                return new ContentPairPlanResult(ContentPairPlanStatus.MetadataMismatch, SnapshotStatus: read.Status);
            return new ContentPairPlanResult(ContentPairPlanStatus.Ready,
                new(actual, firstPath, secondPath, logicalBytes), read.Status);
        });
    }

    /// <summary>Тот же план с производственной проверкой локального Windows-тома; открывает только индекс.</summary>
    internal Task<ContentPairPlanResult> PlanVolumeContentPairAsync(
        VolumeInventoryEntry selectedVolume, string selectedDriveRoot,
        VolumeFileIndexDescriptor expectedSnapshot, string firstPath, string secondPath,
        long logicalBytes, bool consentToReadContents, CancellationToken cancellationToken = default)
    {
        if (!consentToReadContents)
            return Task.FromResult(new ContentPairPlanResult(ContentPairPlanStatus.ConsentRequired));
        if (ValidateContentPair(expectedSnapshot, firstPath, secondPath, logicalBytes) is { } invalid)
            return Task.FromResult(new ContentPairPlanResult(invalid));
        return RunVolumeQueryAsync<ContentPairPlanResult>(selectedVolume, selectedDriveRoot,
            status => new(ContentPairPlanStatus.IndexUnavailable, SnapshotStatus: status),
            (root, inventory) => PlanContentPairAsync(selectedVolume, root, inventory, expectedSnapshot,
                firstPath, secondPath, logicalBytes, consentToReadContents, cancellationToken), cancellationToken);
    }

    private static ContentPairPlanStatus? ValidateContentPair(
        VolumeFileIndexDescriptor expectedSnapshot, string firstPath, string secondPath, long logicalBytes)
    {
        if (expectedSnapshot?.SnapshotChecksum is not { Length: 64 } checksum || !checksum.All(Uri.IsHexDigit) ||
            !TryNormalizeRelativePath(firstPath, out var first) || first != firstPath ||
            !TryNormalizeRelativePath(secondPath, out var second) || second != secondPath ||
            first.Equals(second, StringComparison.OrdinalIgnoreCase) || logicalBytes <= 0)
            return ContentPairPlanStatus.InvalidSelection;
        return logicalBytes > BoundedContentStreamComparer.MaxLogicalBytes
            ? ContentPairPlanStatus.LimitReached : null;
    }

    // Намеренно строгая идентификация именно записи: повторное наблюдение того
    // же имени, отличие регистра либо иной тип/размер не сводятся к одному файлу.
    private sealed class ContentPairObservation(string expectedPath)
    {
        public long Count { get; private set; }
        private bool _caseMismatch;
        public bool Ambiguous => Count > 1 || _caseMismatch;
        public bool MetadataMatches { get; private set; }

        public void Observe(string path, VolumeTraversalEntryKind kind, long? length, long expectedLength)
        {
            if (!path.Equals(expectedPath, StringComparison.OrdinalIgnoreCase)) return;
            Count++; // <= HardMaxRecords
            if (!path.Equals(expectedPath, StringComparison.Ordinal))
                _caseMismatch = true;
            MetadataMatches = kind == VolumeTraversalEntryKind.File && length == expectedLength;
        }
    }
}
