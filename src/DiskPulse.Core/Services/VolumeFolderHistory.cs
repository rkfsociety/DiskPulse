using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cleaner;

/// <summary>Пределы локальной истории наблюдаемых папок, применяемые при явной записи.</summary>
public sealed record VolumeFolderHistorySettings(int RetentionDays = 30, int MaximumPoints = 512)
{
    [JsonIgnore]
    public bool IsValid => (RetentionDays is 7 or 30 or 90) && (MaximumPoints is 128 or 512 or 1024);
}

public sealed record VolumeFolderHistoryPoint(string VolumeKey, string RelativeFolder, string SnapshotChecksum,
    DateTimeOffset ObservedAtUtc, bool CompleteCoverage, long Files, long Directories, long? LogicalBytes);

public sealed record VolumeFolderHistoryResult(VolumeFileIndexStatus Status,
    VolumeFolderHistorySettings? Settings = null, IReadOnlyList<VolumeFolderHistoryPoint>? Points = null,
    IReadOnlyList<string>? AvailableFolders = null, bool Recorded = false);

public sealed partial class VolumeFileIndexService
{
    internal const int FolderHistoryMaxBytes = 2 * 1024 * 1024;
    private const int FolderHistoryHardPoints = 1024;
    private const string FolderHistorySchema = "DPFolderHistory1";
    private string FolderHistoryPath => Path.Combine(_directory, "folder-history.v1.json");
    private string FolderHistoryPendingPath => FolderHistoryPath + ".pending";
    private static readonly JsonSerializerOptions FolderHistoryJson = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };
    private sealed record HistoryDocument(string Schema, VolumeFolderHistorySettings Settings, VolumeFolderHistoryPoint[] Points);
    private sealed record HistoryEnvelope(HistoryDocument Document, string Checksum);

    public Task<VolumeFolderHistoryResult> ReadFolderHistoryVolumeAsync(VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot, string relativeFolder, CancellationToken cancellationToken = default) =>
        RunVolumeQueryAsync<VolumeFolderHistoryResult>(selectedVolume, selectedDriveRoot, status => new(status),
            (root, inventory) => ReadFolderHistoryAsync(selectedVolume, root, inventory, relativeFolder, cancellationToken), cancellationToken);

    public Task<VolumeFolderHistoryResult> RecordFolderHistoryVolumeAsync(VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot, string relativeFolder, VolumeFileIndexDescriptor expected,
        VolumeFolderHistorySettings settings, bool confirmed, CancellationToken cancellationToken = default) =>
        RunVolumeQueryAsync<VolumeFolderHistoryResult>(selectedVolume, selectedDriveRoot, status => new(status),
            (root, inventory) => RecordFolderHistoryAsync(selectedVolume, root, inventory, relativeFolder, expected,
                settings, confirmed, cancellationToken), cancellationToken);

    /// <summary>Читает только ранее сохранённые точки одного проверенного логического тома.
    /// Выбор папки остаётся доступен, даже если в текущем снимке её больше нет.</summary>
    public Task<VolumeFolderHistoryResult> ReadFolderHistoryAsync(VolumeInventoryEntry selectedVolume,
        string mountPath, Func<CancellationToken, VolumeInventorySnapshot> inventory, string relativeFolder,
        CancellationToken cancellationToken = default)
    {
        if (!IsCanonicalBrowseFolder(relativeFolder))
            return Task.FromResult(new VolumeFolderHistoryResult(VolumeFileIndexStatus.InvalidFolderPath));
        return Task.Run(() => FolderHistoryCore(selectedVolume, mountPath, inventory, relativeFolder,
            null, null, cancellationToken));
    }

    /// <summary>Явно сохраняет итог папки из уже проверенного снимка. Никакого нового
    /// физического обхода. Дата точки — дата наблюдения снимка, а не время нажатия кнопки.</summary>
    public Task<VolumeFolderHistoryResult> RecordFolderHistoryAsync(VolumeInventoryEntry selectedVolume,
        string mountPath, Func<CancellationToken, VolumeInventorySnapshot> inventory, string relativeFolder,
        VolumeFileIndexDescriptor expected, VolumeFolderHistorySettings settings, bool confirmed,
        CancellationToken cancellationToken = default)
    {
        if (!confirmed) return Task.FromResult(new VolumeFolderHistoryResult(VolumeFileIndexStatus.ConsentRequired));
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.IsValid) throw new ArgumentOutOfRangeException(nameof(settings));
        if (!IsCanonicalBrowseFolder(relativeFolder))
            return Task.FromResult(new VolumeFolderHistoryResult(VolumeFileIndexStatus.InvalidFolderPath));
        return Task.Run(() => FolderHistoryCore(selectedVolume, mountPath, inventory, relativeFolder,
            expected, settings, cancellationToken));
    }

    private VolumeFolderHistoryResult FolderHistoryCore(VolumeInventoryEntry selectedVolume, string mountPath,
        Func<CancellationToken, VolumeInventorySnapshot> inventory, string folder,
        VolumeFileIndexDescriptor? expected, VolumeFolderHistorySettings? settings, CancellationToken token)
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
            // Чтение отсутствующей истории не создаёт даже lock.
            if (expected is null && IsSafeDirectory() && PathState(FolderHistoryPath) == FileState.Missing &&
                PathState(FolderHistoryPendingPath) == FileState.Missing)
                return new(VolumeFileIndexStatus.Empty);
            var lockStatus = TryLease(out lease);
            if (lockStatus != null) return new(lockStatus.Value);
            var state = PathState(FolderHistoryPath);
            if (state == FileState.Unsafe) return new(VolumeFileIndexStatus.Unavailable);
            if (PathState(FolderHistoryPendingPath) != FileState.Missing && expected is not null)
                return new(VolumeFileIndexStatus.RecoveryRequired);
            if (state == FileState.Missing && expected is null)
                return new(PathState(FolderHistoryPendingPath) == FileState.Missing ?
                    VolumeFileIndexStatus.Empty : VolumeFileIndexStatus.RecoveryRequired);

            var document = state == FileState.Missing
                ? new HistoryDocument(FolderHistorySchema, settings ?? new(), [])
                : ReadFolderHistoryDocument(FolderHistoryPath, token);
            var now = DateTimeOffset.UtcNow;
            // После перевода часов назад не вытесняем предыдущие точки и не рисуем их как актуальные.
            if (document.Points.Any(p => p.ObservedAtUtc > now))
                return new(VolumeFileIndexStatus.SnapshotChanged);
            if (expected is null)
            {
                identity = VerifyIdentity(key, mount, inventory, token);
                return identity != null ? new(identity.Value) : HistoryResult(document, key, folder, now, false);
            }
            if (settings is null || expected.VolumeKey != key ||
                string.IsNullOrEmpty(expected.SnapshotChecksum))
                return new(VolumeFileIndexStatus.SnapshotChanged);
            if (PathState(PrimaryPath) == FileState.Missing) return new(VolumeFileIndexStatus.Empty);
            if (PathState(PrimaryPath) != FileState.Regular) return new(VolumeFileIndexStatus.Unavailable);
            var query = new FolderQuery(folder);
            VolumeFileIndexSearchResult verified;
            using (var stream = new FileStream(PrimaryPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                verified = ReadSnapshot(stream, key, query.Match, 1, 0, token);
            if (verified.Snapshot is not { } snapshot) return new(verified.Status);
            if (expected != snapshot || snapshot.SavedAtUtc > now ||
                now - snapshot.SavedAtUtc > TimeSpan.FromDays(settings.RetentionDays))
                return new(VolumeFileIndexStatus.SnapshotChanged);
            if (query.Ambiguous) return new(VolumeFileIndexStatus.FolderAmbiguous);
            if (query.CanonicalPath != folder) return new(VolumeFileIndexStatus.FolderNotObserved);
            var point = new VolumeFolderHistoryPoint(key, folder, snapshot.SnapshotChecksum!,
                snapshot.SavedAtUtc, snapshot.Complete, query.RecursiveFiles, query.RecursiveDirectories,
                query.RecursiveOverflow ? null : query.RecursiveLogicalBytes);
            var previous = document.Points.Where(p => p.VolumeKey == key && p.RelativeFolder == folder)
                .OrderByDescending(p => p.ObservedAtUtc).FirstOrDefault();
            bool recorded = previous != point;
            if (recorded && previous is not null && previous.ObservedAtUtc >= point.ObservedAtUtc)
                return new(VolumeFileIndexStatus.SnapshotChanged);
            var candidate = document.Points.Where(p => now - p.ObservedAtUtc <= TimeSpan.FromDays(settings.RetentionDays))
                .Concat(recorded ? new[] { point } : Array.Empty<VolumeFolderHistoryPoint>())
                .OrderByDescending(p => p.ObservedAtUtc).ThenBy(p => p.VolumeKey, StringComparer.Ordinal)
                .ThenBy(p => p.RelativeFolder, StringComparer.Ordinal).Take(settings.MaximumPoints).Reverse().ToList();
            // При равном времени не вытесняем выбранную точку на этом же согласованном сохранении.
            if (!candidate.Contains(point)) return new(VolumeFileIndexStatus.LimitReached);
            // Размер каждого JSON-объекта считаем один раз; запас 1 КиБ покрывает
            // оболочку и настройки. Не пересериализуем мегабайты при каждой обрезке.
            var encodedLengths = candidate.Select(p => JsonSerializer.SerializeToUtf8Bytes(p, FolderHistoryJson).Length + 1).ToArray();
            long encodedBudget = encodedLengths.Sum(n => (long)n) + 1024;
            int first = 0;
            while (encodedBudget > FolderHistoryMaxBytes)
            {
                token.ThrowIfCancellationRequested();
                if (first >= candidate.Count - 1 || candidate[first] == point)
                    return new(VolumeFileIndexStatus.LimitReached);
                encodedBudget -= encodedLengths[first++];
            }
            var next = new HistoryDocument(FolderHistorySchema, settings, candidate.Skip(first).ToArray());
            byte[] data = EncodeFolderHistory(next);
            if (data.Length > FolderHistoryMaxBytes) return new(VolumeFileIndexStatus.LimitReached);
            if (state == FileState.Regular && EncodeFolderHistory(document).AsSpan().SequenceEqual(data))
            {
                identity = VerifyIdentity(key, mount, inventory, token);
                return identity != null ? new(identity.Value) : HistoryResult(document, key, folder, now, false);
            }
            // Записываем только служебные агрегаты; старую базу не подменяем до проверки.
            using (var stream = new FileStream(FolderHistoryPendingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsPending = true;
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            var reread = ReadFolderHistoryDocument(FolderHistoryPendingPath, token);
            if (!EncodeFolderHistory(reread).AsSpan().SequenceEqual(data))
                return new(VolumeFileIndexStatus.Corrupt);
            identity = VerifyIdentity(key, mount, inventory, token);
            if (identity != null) return new(identity.Value);
            if (!IsSafeDirectory() || PathState(FolderHistoryPendingPath) != FileState.Regular ||
                PathState(FolderHistoryPath) != state)
                return new(VolumeFileIndexStatus.Unavailable);
            if (state == FileState.Regular &&
                !EncodeFolderHistory(ReadFolderHistoryDocument(FolderHistoryPath, token)).AsSpan().SequenceEqual(EncodeFolderHistory(document)))
                return new(VolumeFileIndexStatus.SnapshotChanged);
            token.ThrowIfCancellationRequested();
            File.Move(FolderHistoryPendingPath, FolderHistoryPath, overwrite: true);
            ownsPending = false;
            return HistoryResult(next, key, folder, now, recorded);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return new(VolumeFileIndexStatus.Cancelled); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or EndOfStreamException or System.Text.DecoderFallbackException)
        { return new(VolumeFileIndexStatus.Corrupt); }
        catch (Exception ex) when (IsStorageFailure(ex))
        { return new(VolumeFileIndexStatus.Unavailable); }
        finally
        {
            if (ownsPending)
            {
                try { if (IsSafeDirectory() && PathState(FolderHistoryPendingPath) == FileState.Regular) File.Delete(FolderHistoryPendingPath); }
                catch (Exception ex) when (IsStorageFailure(ex)) { }
            }
            lease?.Dispose();
        }
    }

    private static VolumeFolderHistoryResult HistoryResult(HistoryDocument document, string key, string folder,
        DateTimeOffset now, bool recorded)
    {
        var visible = document.Points.Where(p => p.VolumeKey == key &&
            p.ObservedAtUtc <= now && now - p.ObservedAtUtc <= TimeSpan.FromDays(document.Settings.RetentionDays)).ToArray();
        var points = visible.Where(p => p.RelativeFolder == folder).OrderBy(p => p.ObservedAtUtc).ToArray();
        return new(points.Length == 0 ? VolumeFileIndexStatus.Empty :
            points.All(p => p.CompleteCoverage) ? VolumeFileIndexStatus.AvailableComplete : VolumeFileIndexStatus.AvailablePartial,
            document.Settings, points, visible.Select(p => p.RelativeFolder).Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal).ToArray(), recorded);
    }

    private static byte[] EncodeFolderHistory(HistoryDocument doc)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(doc, FolderHistoryJson);
        return JsonSerializer.SerializeToUtf8Bytes(new HistoryEnvelope(doc,
            Convert.ToHexString(SHA256.HashData(body))), FolderHistoryJson);
    }

    private static bool ValidHex(string? value, bool upper) =>
        value is { Length: 64 } && value.All(c => char.IsAsciiDigit(c) || (upper ? c is >= 'A' and <= 'F' : c is >= 'a' and <= 'f'));

    private static HistoryDocument ReadFolderHistoryDocument(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length is < 1 or > FolderHistoryMaxBytes) throw new InvalidDataException("Invalid folder history length.");
        byte[] data = new byte[(int)length];
        stream.ReadExactly(data);
        if (stream.Length != length) throw new InvalidDataException("Folder history changed.");
        var envelope = JsonSerializer.Deserialize<HistoryEnvelope>(data, FolderHistoryJson);
        if (envelope?.Document is not { } doc || doc.Schema != FolderHistorySchema ||
            doc.Settings is not { IsValid: true } || doc.Points is null ||
            doc.Points.Length > FolderHistoryHardPoints || doc.Points.Length > doc.Settings.MaximumPoints ||
            !ValidHex(envelope.Checksum, true))
            throw new InvalidDataException("Invalid folder history schema.");
        byte[] computed = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(doc, FolderHistoryJson));
        if (!CryptographicOperations.FixedTimeEquals(computed, Convert.FromHexString(envelope.Checksum)))
            throw new InvalidDataException("Folder history checksum mismatch.");
        var seen = new HashSet<(string Volume, string Folder, DateTimeOffset Timestamp)>();
        var checksums = new HashSet<(string Volume, string Folder, string Checksum)>();
        foreach (var p in doc.Points)
        {
            token.ThrowIfCancellationRequested();
            if (p is null || !ValidHex(p.VolumeKey, false) || !ValidHex(p.SnapshotChecksum, true) ||
                !IsCanonicalBrowseFolder(p.RelativeFolder) || p.ObservedAtUtc.Offset != TimeSpan.Zero ||
                p.ObservedAtUtc < DateTimeOffset.UnixEpoch || p.Files < 0 || p.Files > HardMaxRecords ||
                p.Directories < 0 || p.Directories > HardMaxRecords || p.Files + p.Directories > HardMaxRecords ||
                p.LogicalBytes < 0 || !seen.Add((p.VolumeKey, p.RelativeFolder, p.ObservedAtUtc)) ||
                !checksums.Add((p.VolumeKey, p.RelativeFolder, p.SnapshotChecksum)))
                throw new InvalidDataException("Invalid folder history point.");
        }
        return doc;
    }

    private static bool RecognizableFolderHistory(string path, CancellationToken token)
    {
        try { _ = ReadFolderHistoryDocument(path, token); return true; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or EndOfStreamException or System.Text.DecoderFallbackException)
        { return false; }
    }
}
