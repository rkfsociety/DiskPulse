using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cleaner;

public sealed record VolumeCapacitySample(
    string VolumeKey,
    DateTimeOffset ObservedAt,
    long TotalBytes,
    long FreeBytes,
    long? AvailableBytes)
{
    [JsonIgnore]
    public long UsedBytes => TotalBytes - FreeBytes;
}

public enum VolumeCapacityHistoryStatus
{
    Available, Empty, Saved, Unchanged, BackupAvailable, RecoveryRequired, Busy, Unavailable, WriteBlocked
}

public sealed record VolumeCapacityHistoryResult(
    VolumeCapacityHistoryStatus Status, IReadOnlyList<VolumeCapacitySample> Samples);

public sealed record VolumeCapacityChange(
    TimeSpan Elapsed, long CapacityDeltaBytes, long FreeDeltaBytes,
    long UsedDeltaBytes, long? AvailableDeltaBytes);

/// <summary>
/// Локальная числовая история логических томов. Не сканирует накопители и не
/// определяет цели очистки; получает только уже измеренный снимок инвентаризации.
/// </summary>
public sealed class VolumeCapacityHistoryService
{
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    internal static readonly TimeSpan MinimumInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);
    internal const int MaximumSamplesPerVolume = 2160;
    internal const int MaximumSamples = 16000;
    internal const int MaximumFileBytes = 4 * 1024 * 1024;
    private const int SchemaVersion = 1;
    private const FileAttributes UnsafeAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline |
        FileAttributes.Device | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        MaxDepth = 8,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    private readonly string _path;
    private string BackupPath => _path + ".bak";
    private string LockPath => _path + ".lock";
    private string QuarantinePath => _path + ".corrupt";
    private string StagingPath => _path + ".tmp";

    private sealed record HistoryDocument(int Version, VolumeCapacitySample[] Samples);
    private enum FileState { Missing, Valid, Invalid, Unsafe }
    private enum PathKind { Missing, Expected, Unsafe }
    private sealed record FileRead(FileState State, VolumeCapacitySample[] Samples);

    private VolumeCapacityHistoryService(string dataDirectory) =>
        _path = Path.Combine(Path.GetFullPath(dataDirectory), "volume-capacity-history.json");

    public static VolumeCapacityHistoryService FromDataDirectory(string dataDirectory) =>
        new(dataDirectory);

    /// <summary>
    /// Только GUID от Windows volume inventory, а не буква, точка монтирования,
    /// PhysicalDriveN, serial или Linux mount id. Хеш не является физическим ID.
    /// </summary>
    public static bool TryGetVolumeKey(VolumeInventoryEntry entry, out string key)
    {
        const string prefix = @"\\?\Volume{";
        key = "";
        if (entry.Kind is not (VolumeInventoryKind.Fixed or VolumeInventoryKind.Removable)
            || !entry.LogicalId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !entry.LogicalId.EndsWith(@"}\", StringComparison.Ordinal)
            || entry.LogicalId.Length != prefix.Length + 36 + 2
            || !Guid.TryParseExact(entry.LogicalId.AsSpan(prefix.Length, 36), "D", out var guid)
            || guid == Guid.Empty)
            return false;

        key = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes("diskpulse:windows-volume:" + guid.ToString("D"))))
            .ToLowerInvariant();
        return true;
    }

    /// <summary>Сравниваются только два реальных измерения одного логического тома.</summary>
    public static VolumeCapacityChange? Compare(VolumeCapacitySample earlier, VolumeCapacitySample later)
    {
        if (!IsValidSample(earlier) || !IsValidSample(later)
            || earlier.VolumeKey != later.VolumeKey || earlier.ObservedAt >= later.ObservedAt)
            return null;
        return new(later.ObservedAt - earlier.ObservedAt,
            later.TotalBytes - earlier.TotalBytes, later.FreeBytes - earlier.FreeBytes,
            later.UsedBytes - earlier.UsedBytes,
            later.AvailableBytes is long current && earlier.AvailableBytes is long previous
                ? current - previous : null);
    }

    public VolumeCapacityHistoryResult Read(DateTimeOffset now) =>
        WithLock(() => Load(now), createDirectory: false);

    /// <summary>Не заполняет пропуски нулями, не удаляет отсутствующий том из истории.</summary>
    public VolumeCapacityHistoryResult Record(VolumeInventorySnapshot snapshot, DateTimeOffset now) =>
        WithLock(() =>
        {
            var raw = ReadFile(_path);
            var old = Load(now, raw);
            if (old.Status is not (VolumeCapacityHistoryStatus.Available or VolumeCapacityHistoryStatus.Empty))
                return old;
            // После перевода системных часов назад не уничтожаем ранее
            // записанные измерения и не добавляем точки вне хронологии.
            if (raw.Samples.Any(sample => sample.ObservedAt > FutureLimit(now)))
                return new(VolumeCapacityHistoryStatus.Unchanged, old.Samples);

            var retained = old.Samples.ToList();
            var latest = retained.GroupBy(sample => sample.VolumeKey, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.MaxBy(sample => sample.ObservedAt)!,
                    StringComparer.Ordinal);
            var timestamp = snapshot.ObservedAt.ToUniversalTime();
            if (snapshot.Volumes.Count <= VolumeInventoryService.MaximumVolumes
                && timestamp >= Cutoff(now) && timestamp <= FutureLimit(now))
            {
                // Any duplicate identity in this snapshot is ambiguous, including one
                // valid and one unavailable row. Do not select either by guesswork.
                var candidates = new Dictionary<string, VolumeInventoryEntry?>(StringComparer.Ordinal);
                foreach (var entry in snapshot.Volumes)
                {
                    if (!TryGetVolumeKey(entry, out var key)) continue;
                    if (!candidates.TryAdd(key, entry)) candidates[key] = null;
                }
                foreach (var (key, entry) in candidates)
                {
                    if (entry is null || entry.Availability is not
                        (VolumeInventoryAvailability.Available or VolumeInventoryAvailability.Partial)
                        || entry.TotalBytes is not long total || entry.FreeBytes is not long free)
                        continue;
                    var sample = new VolumeCapacitySample(key, timestamp, total, free, entry.AvailableBytes);
                    if (!IsValidSample(sample)) continue;
                    if (latest.TryGetValue(key, out var last)
                        && timestamp - last.ObservedAt < MinimumInterval)
                        continue;
                    retained.Add(sample);
                }
            }

            var bounded = Bound(retained, now);
            if ((raw.State == FileState.Missing && bounded.Length == 0)
                || raw.Samples.SequenceEqual(bounded))
                return new(VolumeCapacityHistoryStatus.Unchanged, bounded);

            // Не заменяем неизвестный резервный файл и не удаляем старый staging.
            // Возвращаем именно сохранённые точки, а не новые несохранённые данные.
            if (!TryWriteAtomic(bounded, raw.State == FileState.Valid ? BackupPath : null,
                    allowReplaceBackup: raw.State == FileState.Valid))
                return new(VolumeCapacityHistoryStatus.WriteBlocked, old.Samples);
            return new(VolumeCapacityHistoryStatus.Saved, bounded);
        }, createDirectory: true);

    /// <summary>
    /// Явное восстановление после сообщения о повреждении. Повреждённый оригинал
    /// сохраняется под одним фиксированным именем, предыдущая копия не затирается.
    /// При отсутствии проверенной копии история не сбрасывается автоматически.
    /// </summary>
    public VolumeCapacityHistoryResult RecoverBackup(DateTimeOffset now) =>
        WithLock(() =>
        {
            var primary = ReadFile(_path);
            if (primary.State == FileState.Valid)
                return new(VolumeCapacityHistoryStatus.Available, Bound(primary.Samples, now));
            if (primary.State == FileState.Unsafe)
                return new(VolumeCapacityHistoryStatus.Unavailable, []);
            var backup = ReadFile(BackupPath);
            if (backup.State == FileState.Unsafe)
                return new(VolumeCapacityHistoryStatus.Unavailable, []);
            if (backup.State != FileState.Valid || InspectPath(QuarantinePath, directory: false) != PathKind.Missing)
                return new(VolumeCapacityHistoryStatus.RecoveryRequired,
                    backup.State == FileState.Valid ? Bound(backup.Samples, now) : []);
            // Копируем проверенную копию целиком: восстановление на фоне
            // отката часов не должно удалять точки с более поздними датами.
            if (!TryWriteAtomic(backup.Samples, primary.State == FileState.Invalid ? QuarantinePath : null,
                    allowReplaceBackup: false))
                return new(VolumeCapacityHistoryStatus.RecoveryRequired, Bound(backup.Samples, now));
            return new(VolumeCapacityHistoryStatus.Saved, Bound(backup.Samples, now));
        }, createDirectory: false);

    private VolumeCapacityHistoryResult Load(DateTimeOffset now, FileRead? observedPrimary = null)
    {
        var primary = observedPrimary ?? ReadFile(_path);
        if (primary.State == FileState.Valid)
            return new(VolumeCapacityHistoryStatus.Available, Bound(primary.Samples, now));
        if (primary.State == FileState.Unsafe)
            return new(VolumeCapacityHistoryStatus.Unavailable, []);
        var backup = ReadFile(BackupPath);
        if (backup.State == FileState.Unsafe)
            return new(VolumeCapacityHistoryStatus.Unavailable, []);
        if (backup.State == FileState.Valid)
            return new(VolumeCapacityHistoryStatus.BackupAvailable, Bound(backup.Samples, now));
        if (primary.State == FileState.Missing && backup.State == FileState.Missing)
            return new(VolumeCapacityHistoryStatus.Empty, []);
        return new(VolumeCapacityHistoryStatus.RecoveryRequired, []);
    }

    private VolumeCapacityHistoryResult WithLock(
        Func<VolumeCapacityHistoryResult> operation, bool createDirectory)
    {
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            // До создания папки проверяем уже существующие предки, а после
            // создания повторяем проверку. Не идём по видимым ссылкам.
            if (!IsSafeDirectoryChain(allowMissing: true))
                return new(VolumeCapacityHistoryStatus.Unavailable, []);
            if (InspectPath(directory, directory: true) == PathKind.Missing)
            {
                if (!createDirectory) return new(VolumeCapacityHistoryStatus.Empty, []);
                Directory.CreateDirectory(directory);
            }
            if (!IsSafeDirectoryChain(allowMissing: false) ||
                InspectPath(LockPath, directory: false) == PathKind.Unsafe)
                return new(VolumeCapacityHistoryStatus.Unavailable, []);

            FileStream lease;
            try
            {
                // FileShare.None исключает потерянные обновления между standalone
                // и модулем, если они используют одну папку данных.
                lease = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) { return new(VolumeCapacityHistoryStatus.Busy, []); }
            using (lease)
            {
                // Файл блокировки не содержит данных и не изменяется.
                if (lease.Length != 0 || InspectPath(LockPath, directory: false) != PathKind.Expected ||
                    !IsSafeDirectoryChain(allowMissing: false))
                    return new(VolumeCapacityHistoryStatus.Unavailable, []);
                return operation();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            System.Security.SecurityException or NotSupportedException)
        {
            return new(VolumeCapacityHistoryStatus.Unavailable, []);
        }
    }

    private static FileRead ReadFile(string path)
    {
        try
        {
            var pathState = InspectPath(path, directory: false);
            if (pathState == PathKind.Missing) return new(FileState.Missing, []);
            if (pathState != PathKind.Expected) return new(FileState.Unsafe, []);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > MaximumFileBytes)
                return new(FileState.Invalid, []);
            // Ограничиваем объём чтения до десериализации, в том числе если файл
            // изменился после проверки Length внешним процессом.
            using var bytes = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, MaximumFileBytes + 1L - bytes.Length));
                if (count == 0) break;
                bytes.Write(buffer, 0, count);
                if (bytes.Length > MaximumFileBytes) return new(FileState.Invalid, []);
            }
            var doc = JsonSerializer.Deserialize<HistoryDocument>(bytes.ToArray(), JsonOptions);
            if (doc is null || doc.Version != SchemaVersion || doc.Samples is null
                || doc.Samples.Length > MaximumSamples || doc.Samples.Any(sample => !IsValidSample(sample))
                || doc.Samples.GroupBy(sample => sample.VolumeKey, StringComparer.Ordinal)
                    .Any(group => group.Count() > MaximumSamplesPerVolume
                        || group.Select(sample => sample.ObservedAt).Distinct().Count() != group.Count()))
                return new(FileState.Invalid, []);
            return new(FileState.Valid, doc.Samples);
        }
        catch (FileNotFoundException) { return new(FileState.Missing, []); }
        catch (DirectoryNotFoundException) { return new(FileState.Missing, []); }
        catch (JsonException) { return new(FileState.Invalid, []); }
    }

    // Проверка видимых атрибутов и ссылок в каталоге, принадлежащем приложению.
    // Это не нативный handle-based sandbox против локальной конкурентной подмены.
    private bool IsSafeDirectoryChain(bool allowMissing)
    {
        string directory = Path.GetDirectoryName(_path)!;
        if (OperatingSystem.IsWindows())
        {
            string? root = Path.GetPathRoot(directory);
            if (root is not { Length: 3 } || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\' ||
                new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
                return false;
        }
        for (DirectoryInfo? current = new(directory); current is not null; current = current.Parent)
        {
            var state = InspectPath(current.FullName, directory: true);
            if (state == PathKind.Unsafe || (!allowMissing && state == PathKind.Missing)) return false;
        }
        return true;
    }

    private static PathKind InspectPath(string path, bool directory)
    {
        try
        {
            FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.LinkTarget is not null) return PathKind.Unsafe;
            var attributes = File.GetAttributes(path);
            if ((attributes & UnsafeAttributes) != 0 ||
                ((attributes & FileAttributes.Directory) != 0) != directory)
                return PathKind.Unsafe;
            return PathKind.Expected;
        }
        catch (FileNotFoundException) { return PathKind.Missing; }
        catch (DirectoryNotFoundException) { return PathKind.Missing; }
    }

    private bool CanPublish(string? backup, bool allowReplaceBackup)
    {
        if (!IsSafeDirectoryChain(allowMissing: false)) return false;
        var primary = InspectPath(_path, directory: false);
        if (backup is null) return primary == PathKind.Missing;
        if (primary != PathKind.Expected) return false;
        var target = InspectPath(backup, directory: false);
        if (target == PathKind.Missing) return true;
        if (target != PathKind.Expected || !allowReplaceBackup) return false;
        try { return ReadFile(backup).State == FileState.Valid; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private bool TryWriteAtomic(VolumeCapacitySample[] samples, string? backup, bool allowReplaceBackup)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new HistoryDocument(SchemaVersion, samples), JsonOptions);
        if (data.Length > MaximumFileBytes) throw new IOException("Capacity history size limit exceeded.");
        if (!CanPublish(backup, allowReplaceBackup) || InspectPath(StagingPath, directory: false) != PathKind.Missing)
            return false;
        bool ownsStaging = false;
        try
        {
            // CreateNew не заменяет заранее существующий файл. Неизвестный
            // staging после сбоя сохраняется до ручной проверки.
            using (var stream = new FileStream(StagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsStaging = true;
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            if (!CanPublish(backup, allowReplaceBackup) ||
                InspectPath(StagingPath, directory: false) != PathKind.Expected)
                return false;
            if (backup is not null)
                File.Replace(StagingPath, _path, backup);
            else
                File.Move(StagingPath, _path, overwrite: false);
            ownsStaging = false;
            return true;
        }
        finally
        {
            // Только созданный этой операцией staging и только при безопасных
            // видимых путях. Не трогаем чужие или оставленные ранее файлы.
            if (ownsStaging)
            {
                try
                {
                    if (IsSafeDirectoryChain(allowMissing: false) &&
                        InspectPath(StagingPath, directory: false) == PathKind.Expected)
                        File.Delete(StagingPath);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsValidSample(VolumeCapacitySample? sample) =>
        sample is not null && sample.VolumeKey is { Length: 64 }
        && sample.VolumeKey.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f')
        && sample.ObservedAt > DateTimeOffset.MinValue
        && sample.TotalBytes >= 0 && sample.FreeBytes >= 0 && sample.FreeBytes <= sample.TotalBytes
        && (sample.AvailableBytes is null || sample.AvailableBytes >= 0 && sample.AvailableBytes <= sample.FreeBytes);

    private static DateTimeOffset Cutoff(DateTimeOffset now) =>
        now - DateTimeOffset.MinValue < Retention ? DateTimeOffset.MinValue : now - Retention;

    private static DateTimeOffset FutureLimit(DateTimeOffset now) =>
        DateTimeOffset.MaxValue - now < FutureTolerance ? DateTimeOffset.MaxValue : now + FutureTolerance;

    private static VolumeCapacitySample[] Bound(IEnumerable<VolumeCapacitySample> samples, DateTimeOffset now) =>
        samples.Where(sample => sample.ObservedAt >= Cutoff(now) && sample.ObservedAt <= FutureLimit(now))
            .GroupBy(sample => sample.VolumeKey, StringComparer.Ordinal)
            .SelectMany(group => group.OrderByDescending(sample => sample.ObservedAt).Take(MaximumSamplesPerVolume))
            .OrderByDescending(sample => sample.ObservedAt)
            .ThenBy(sample => sample.VolumeKey, StringComparer.Ordinal)
            .Take(MaximumSamples)
            .ToArray();
}
