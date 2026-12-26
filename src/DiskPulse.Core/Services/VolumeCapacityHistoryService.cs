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
    Available, Empty, Saved, Unchanged, BackupAvailable, RecoveryRequired, Busy, Unavailable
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

    private sealed record HistoryDocument(int Version, VolumeCapacitySample[] Samples);
    private enum FileState { Missing, Valid, Invalid }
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

            WriteAtomic(bounded, raw.State == FileState.Valid ? BackupPath : null);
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
            var backup = ReadFile(BackupPath);
            if (backup.State != FileState.Valid || File.Exists(QuarantinePath))
                return new(VolumeCapacityHistoryStatus.RecoveryRequired,
                    backup.State == FileState.Valid ? Bound(backup.Samples, now) : []);
            // Копируем проверенную копию целиком: восстановление на фоне
            // отката часов не должно удалять точки с более поздними датами.
            WriteAtomic(backup.Samples, primary.State == FileState.Invalid ? QuarantinePath : null);
            return new(VolumeCapacityHistoryStatus.Saved, Bound(backup.Samples, now));
        }, createDirectory: false);

    private VolumeCapacityHistoryResult Load(DateTimeOffset now, FileRead? observedPrimary = null)
    {
        var primary = observedPrimary ?? ReadFile(_path);
        if (primary.State == FileState.Valid)
            return new(VolumeCapacityHistoryStatus.Available, Bound(primary.Samples, now));
        var backup = ReadFile(BackupPath);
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
            if (createDirectory) Directory.CreateDirectory(directory);
            else if (!Directory.Exists(directory)) return new(VolumeCapacityHistoryStatus.Empty, []);

            FileStream lease;
            try
            {
                // FileShare.None исключает потерянные обновления между standalone
                // и модулем, если они используют одну папку данных.
                lease = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) { return new(VolumeCapacityHistoryStatus.Busy, []); }
            using (lease) return operation();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(VolumeCapacityHistoryStatus.Unavailable, []);
        }
    }

    private static FileRead ReadFile(string path)
    {
        try
        {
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

    private void WriteAtomic(VolumeCapacitySample[] samples, string? backup)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new HistoryDocument(SchemaVersion, samples), JsonOptions);
        if (data.Length > MaximumFileBytes) throw new IOException("Capacity history size limit exceeded.");
        var temp = _path + ".tmp";
        try
        {
            File.Delete(temp);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            if (backup is not null)
                File.Replace(temp, _path, backup);
            else
                File.Move(temp, _path, overwrite: false);
        }
        finally
        {
            // Fixed staging filename is bounded; a crash before replace leaves the
            // authoritative primary untouched and the next writer reuses staging.
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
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
