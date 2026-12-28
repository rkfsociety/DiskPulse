namespace Cleaner;

public enum VolumeFileIndexChangeKind { OnlyBefore, OnlyAfter, SizeOrKindChanged }

public sealed record VolumeFileIndexChange(string RelativePath, VolumeFileIndexChangeKind Change,
    VolumeFileIndexEntry? Before, VolumeFileIndexEntry? After);

public sealed record VolumeFileIndexFolderChange(string Folder, long BeforeLogicalBytes, long AfterLogicalBytes)
{
    public long Delta => AfterLogicalBytes - BeforeLogicalBytes;
}

public sealed record VolumeFileIndexComparison(VolumeFileIndexStatus Status,
    VolumeFileIndexDescriptor? Baseline = null, VolumeFileIndexDescriptor? Current = null,
    long OnlyBefore = 0, long OnlyAfter = 0, long Changed = 0,
    IReadOnlyList<VolumeFileIndexChange>? Changes = null,
    IReadOnlyList<VolumeFileIndexFolderChange>? FolderChanges = null)
{
    // Даже полное покрытие двух обходов не доказывает неизменность содержимого.
    public bool CompleteCoverage => Baseline?.Complete == true && Current?.Complete == true;
}

public sealed partial class VolumeFileIndexService
{
    private string BaselinePath => PrimaryPath + ".baseline";
    private string BaselinePendingPath => BaselinePath + ".pending";
    // Ограничиваем память сравнения независимо от размера индексного файла.
    internal const int ComparisonMaxRecords = 250_000;
    private const long ComparisonMaxPathCharacters = 16L * 1024 * 1024;
    private const int ComparisonPreview = 100;

    public Task<VolumeFileIndexWriteResult> PinBaselineVolumeAsync(VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot, bool confirmed, CancellationToken cancellationToken = default) =>
        RunVolumeQueryAsync<VolumeFileIndexWriteResult>(selectedVolume, selectedDriveRoot, status => new(status),
            (root, inventory) => PinBaselineAsync(selectedVolume, root, inventory, confirmed, cancellationToken), cancellationToken);

    public Task<VolumeFileIndexWriteResult> PinBaselineAsync(VolumeInventoryEntry selectedVolume, string mountPath,
        Func<CancellationToken, VolumeInventorySnapshot> inventory, bool confirmed, CancellationToken cancellationToken = default) =>
        !confirmed ? Task.FromResult(new VolumeFileIndexWriteResult(VolumeFileIndexStatus.ConsentRequired))
            : Task.Run(() => PinBaselineCore(selectedVolume, mountPath, inventory, cancellationToken));

    public Task<VolumeFileIndexComparison> CompareBaselineVolumeAsync(VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot, int maxAgeDays, CancellationToken cancellationToken = default) =>
        RunVolumeQueryAsync<VolumeFileIndexComparison>(selectedVolume, selectedDriveRoot, status => new(status),
            (root, inventory) => CompareBaselineAsync(selectedVolume, root, inventory, maxAgeDays, cancellationToken), cancellationToken);

    /// <summary>Сравнение двух сохранённых снимков; срок ограничивает допустимую давность эталона.
    /// Хранится не более одного эталона, автоматических удалений/сканирования нет.</summary>
    public Task<VolumeFileIndexComparison> CompareBaselineAsync(VolumeInventoryEntry selectedVolume, string mountPath,
        Func<CancellationToken, VolumeInventorySnapshot> inventory, int maxAgeDays, CancellationToken cancellationToken = default)
    {
        if (maxAgeDays is not (7 or 30 or 90)) throw new ArgumentOutOfRangeException(nameof(maxAgeDays));
        return Task.Run(() => CompareBaselineCore(selectedVolume, mountPath, inventory, maxAgeDays, cancellationToken));
    }

    private VolumeFileIndexWriteResult PinBaselineCore(VolumeInventoryEntry selectedVolume, string mountPath,
        Func<CancellationToken, VolumeInventorySnapshot> inventory, CancellationToken token)
    {
        FileStream? lease = null;
        bool ownsPending = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!TrySelection(selectedVolume, mountPath, out var key, out var mount))
                return new(VolumeFileIndexStatus.IdentityUnavailable);
            var identity = VerifyIdentity(key, mount, inventory, token);
            if (identity != null) return new(identity.Value);
            var lockStatus = TryLease(out lease);
            if (lockStatus != null) return new(lockStatus.Value);
            if (PathState(BaselinePendingPath) != FileState.Missing)
                return new(VolumeFileIndexStatus.RecoveryRequired);
            var baselineState = PathState(BaselinePath);
            if (baselineState == FileState.Unsafe || (baselineState == FileState.Regular && !RecognizableIndex(BaselinePath)))
                return new(VolumeFileIndexStatus.RecoveryRequired);
            if (PathState(PrimaryPath) == FileState.Missing) return new(VolumeFileIndexStatus.Empty);
            if (PathState(PrimaryPath) != FileState.Regular) return new(VolumeFileIndexStatus.Unavailable);

            VolumeFileIndexDescriptor descriptor;
            using (var source = new FileStream(PrimaryPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var verified = ReadSnapshot(source, key, (_, _, _) => false, 1, 0, token);
                if (verified.Snapshot is null) return new(verified.Status);
                descriptor = verified.Snapshot;
                source.Position = 0;
                using var pending = new FileStream(BaselinePendingPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                ownsPending = true;
                var buffer = new byte[64 * 1024];
                long copied = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int count = source.Read(buffer);
                    if (count == 0) break;
                    copied += count;
                    if (copied > HardMaxBytes) throw new InvalidDataException("Index grew during copy.");
                    pending.Write(buffer, 0, count);
                }
                pending.Flush(flushToDisk: true);
                pending.Position = 0;
                var copiedSnapshot = ReadSnapshot(pending, key, (_, _, _) => false, 1, 0, token);
                if (copiedSnapshot.Snapshot?.SnapshotChecksum != descriptor.SnapshotChecksum)
                    return new(VolumeFileIndexStatus.SnapshotChanged);
            }
            identity = VerifyIdentity(key, mount, inventory, token);
            if (identity != null) return new(identity.Value);
            if (!IsSafeDirectory() || PathState(BaselinePendingPath) != FileState.Regular ||
                PathState(BaselinePath) != baselineState ||
                (baselineState == FileState.Regular && !RecognizableIndex(BaselinePath)))
                return new(VolumeFileIndexStatus.Unavailable);
            token.ThrowIfCancellationRequested();
            File.Move(BaselinePendingPath, BaselinePath, overwrite: true);
            ownsPending = false;
            return new(descriptor.Complete ? VolumeFileIndexStatus.SavedComplete : VolumeFileIndexStatus.SavedPartial, descriptor);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(VolumeFileIndexStatus.Cancelled); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or System.Text.DecoderFallbackException)
        { return new(VolumeFileIndexStatus.Corrupt); }
        catch (Exception ex) when (IsStorageFailure(ex)) { return new(VolumeFileIndexStatus.Unavailable); }
        finally
        {
            if (ownsPending)
            {
                try { if (IsSafeDirectory() && PathState(BaselinePendingPath) == FileState.Regular) File.Delete(BaselinePendingPath); }
                catch (Exception ex) when (IsStorageFailure(ex)) { }
            }
            lease?.Dispose();
        }
    }

    private VolumeFileIndexComparison CompareBaselineCore(VolumeInventoryEntry selectedVolume, string mountPath,
        Func<CancellationToken, VolumeInventorySnapshot> inventory, int maxAgeDays, CancellationToken token)
    {
        FileStream? lease = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!TrySelection(selectedVolume, mountPath, out var key, out var mount))
                return new(VolumeFileIndexStatus.IdentityUnavailable);
            var identity = VerifyIdentity(key, mount, inventory, token);
            if (identity != null) return new(identity.Value);
            var lockStatus = TryLease(out lease);
            if (lockStatus != null) return new(lockStatus.Value);
            var aState = PathState(BaselinePath);
            var bState = PathState(PrimaryPath);
            if (aState == FileState.Unsafe || bState == FileState.Unsafe)
                return new(VolumeFileIndexStatus.Unavailable);
            if (aState == FileState.Missing || bState == FileState.Missing)
                return new(VolumeFileIndexStatus.Empty);

            // Ordinal: регистрозависимые имена NTFS не объединяются ошибочно.
            var before = new Dictionary<string, VolumeFileIndexEntry>(StringComparer.Ordinal);
            var after = new Dictionary<string, VolumeFileIndexEntry>(StringComparer.Ordinal);
            long totalCharacters = 0;
            VolumeFileIndexSearchResult Read(string path, Dictionary<string, VolumeFileIndexEntry> target)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return ReadSnapshot(stream, key, (name, kind, size) =>
                {
                    totalCharacters += name.Length;
                    if (target.Count >= ComparisonMaxRecords || totalCharacters > ComparisonMaxPathCharacters)
                        throw new IndexLimitException();
                    // Повтор точного пути делает сравнение неоднозначным: не выбираем случайный экземпляр.
                    if (!target.TryAdd(name, new(name, kind, size)))
                        throw new InvalidDataException("Ambiguous duplicate snapshot path.");
                    return false;
                }, 1, 0, token);
            }
            var a = Read(BaselinePath, before);
            if (a.Snapshot is null) return new(a.Status);
            var b = Read(PrimaryPath, after);
            if (b.Snapshot is null) return new(b.Status);
            if (a.Snapshot.SavedAtUtc > b.Snapshot.SavedAtUtc ||
                b.Snapshot.SavedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                DateTimeOffset.UtcNow - a.Snapshot.SavedAtUtc > TimeSpan.FromDays(maxAgeDays))
                return new(VolumeFileIndexStatus.SnapshotChanged);

            var changes = new List<VolumeFileIndexChange>(3 * ComparisonPreview);
            var previewCounts = new int[3];
            long onlyBefore = 0, onlyAfter = 0, changed = 0;
            void Add(VolumeFileIndexChange change)
            {
                int group = (int)change.Change;
                if (previewCounts[group]++ < ComparisonPreview) changes.Add(change);
            }
            foreach (var (name, value) in before)
            {
                token.ThrowIfCancellationRequested();
                if (!after.TryGetValue(name, out var next))
                {
                    onlyBefore++;
                    Add(new(name, VolumeFileIndexChangeKind.OnlyBefore, value, null));
                }
                else if (value.Kind != next.Kind || value.LogicalBytes != next.LogicalBytes)
                {
                    changed++;
                    Add(new(name, VolumeFileIndexChangeKind.SizeOrKindChanged, value, next));
                }
            }
            foreach (var (name, value) in after)
            {
                token.ThrowIfCancellationRequested();
                if (before.ContainsKey(name)) continue;
                onlyAfter++;
                Add(new(name, VolumeFileIndexChangeKind.OnlyAfter, null, value));
            }
            // Логические суммы наблюдаемых потомков верхних папок; неизвестные
            // пути не дорисовываем, корневые файлы сюда не входят.
            Dictionary<string, long> SumFolders(Dictionary<string, VolumeFileIndexEntry> entries)
            {
                var result = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var entry in entries.Values)
                {
                    token.ThrowIfCancellationRequested();
                    int slash = entry.RelativePath.IndexOf('/');
                    if (slash < 0 || entry.Kind != VolumeTraversalEntryKind.File || entry.LogicalBytes is not long bytes) continue;
                    string folder = entry.RelativePath[..slash];
                    result[folder] = checked(result.GetValueOrDefault(folder) + bytes);
                }
                return result;
            }
            var oldFolders = SumFolders(before);
            var newFolders = SumFolders(after);
            var folderChanges = oldFolders.Keys.Union(newFolders.Keys, StringComparer.Ordinal)
                .Select(folder => new VolumeFileIndexFolderChange(folder, oldFolders.GetValueOrDefault(folder), newFolders.GetValueOrDefault(folder)))
                .Where(row => row.Delta != 0)
                .OrderByDescending(row => Math.Abs((decimal)row.Delta)).ThenBy(row => row.Folder, StringComparer.Ordinal)
                .Take(ComparisonPreview).ToArray();
            token.ThrowIfCancellationRequested();
            identity = VerifyIdentity(key, mount, inventory, token);
            if (identity != null) return new(identity.Value);
            return new(a.Snapshot.Complete && b.Snapshot.Complete ? VolumeFileIndexStatus.AvailableComplete : VolumeFileIndexStatus.AvailablePartial,
                a.Snapshot, b.Snapshot, onlyBefore, onlyAfter, changed, changes, folderChanges);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(VolumeFileIndexStatus.Cancelled); }
        catch (IndexLimitException) { return new(VolumeFileIndexStatus.LimitReached); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or System.Text.DecoderFallbackException or OverflowException)
        { return new(VolumeFileIndexStatus.Corrupt); }
        catch (Exception ex) when (IsStorageFailure(ex)) { return new(VolumeFileIndexStatus.Unavailable); }
        finally { lease?.Dispose(); }
    }
}
