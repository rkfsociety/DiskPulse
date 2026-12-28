using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cleaner;

public sealed record NvmeHealthSample(string DeviceKey, DateTimeOffset ObservedAtUtc,
    byte CriticalWarning, short? CompositeTemperatureCelsius,
    byte? AvailableSparePercent, byte? SpareThresholdPercent, byte PercentageUsed,
    ulong? HostReadBytesRoundedUp, ulong? HostWrittenBytesRoundedUp,
    ulong? PowerCycles, ulong? PowerOnHours, ulong? UnsafeShutdowns,
    ulong? MediaErrors, ulong? ErrorLogEntries);

public enum NvmeHealthHistoryStatus
{
    Available, Empty, Saved, PolicyUpdated, Unchanged, ConsentRequired, IdentityUnavailable, InvalidPolicy, Unavailable, InvalidHistory, Busy, WriteBlocked
}

public sealed record NvmeHealthHistoryPolicy(int RetentionDays, int MinimumIntervalMinutes)
{
    public static NvmeHealthHistoryPolicy Default { get; } = new(90, 60);
    internal bool IsValid => RetentionDays is >= 7 and <= 90 && MinimumIntervalMinutes is >= 15 and <= 1440;
}

public sealed record NvmeHealthHistoryResult(NvmeHealthHistoryStatus Status, IReadOnlyList<NvmeHealthSample> Samples)
{
    public NvmeHealthHistoryPolicy Policy { get; init; } = NvmeHealthHistoryPolicy.Default;
}

/// <summary>Локальные измерения здоровья; запись только при отдельном согласии
/// для текущего наблюдения. Диски и контроллеры этот сервис не опрашивает.</summary>
public sealed class NvmeHealthHistoryService
{
    internal const int MaximumSamplesPerDevice = 2160;
    internal const int MaximumSamples = 3000;
    internal const int MaximumFileBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 8, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };
    private const FileAttributes UnsafeAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline |
        FileAttributes.Device | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;
    private readonly string _directory;
    private string HistoryPath => Path.Combine(_directory, "nvme-health-history.json");
    private string LockPath => HistoryPath + ".lock";
    private string StagingPath => HistoryPath + ".tmp";
    private sealed record Document(int Version, NvmeHealthSample[] Samples, NvmeHealthHistoryPolicy? Policy = null);
    private enum PathKind { Missing, Expected, Unsafe }

    public NvmeHealthHistoryService(string dataDirectory) => _directory = Path.GetFullPath(dataDirectory);

    // Чтение только для вновь подтверждённого устройства. Файлы/папки не создаём.
    public NvmeHealthHistoryResult Read(WindowsDiskTemperatureObservation observation, DateTimeOffset now)
    {
        if (observation.Status != WindowsDiskTemperatureStatus.Observed ||
            observation.Health is null || !ValidKey(observation.StableHistoryKey))
            return new(NvmeHealthHistoryStatus.IdentityUnavailable, []);
        try
        {
            if (!SafeDirectoryChain(true)) return new(NvmeHealthHistoryStatus.Unavailable, []);
            var primary = InspectPath(HistoryPath, false);
            if (primary == PathKind.Missing) return new(NvmeHealthHistoryStatus.Empty, []);
            if (primary == PathKind.Unsafe) return new(NvmeHealthHistoryStatus.Unavailable, []);
            var document = TryRead();
            if (document is null) return new(NvmeHealthHistoryStatus.InvalidHistory, []);
            var policy = document.Policy ?? NvmeHealthHistoryPolicy.Default;
            return Result(NvmeHealthHistoryStatus.Available, Bound(document.Samples, now, policy),
                observation.StableHistoryKey!, policy);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            System.Security.SecurityException or NotSupportedException)
        {
            return new(NvmeHealthHistoryStatus.Unavailable, []);
        }
    }

    public NvmeHealthHistoryResult Record(WindowsDiskTemperatureObservation observation, bool consent, DateTimeOffset now,
        int? retentionDays = null, int? minimumIntervalMinutes = null)
    {
        if (!consent) return new(NvmeHealthHistoryStatus.ConsentRequired, []);
        if (retentionDays is < 7 or > 90 || minimumIntervalMinutes is < 15 or > 1440)
            return new(NvmeHealthHistoryStatus.InvalidPolicy, []);
        if (observation.Status != WindowsDiskTemperatureStatus.Observed ||
            observation.Health is not { } health || !ValidKey(observation.StableHistoryKey))
            return new(NvmeHealthHistoryStatus.IdentityUnavailable, []);
        string key = observation.StableHistoryKey!;
        var sample = new NvmeHealthSample(key, observation.ObservedAtUtc.ToUniversalTime(),
            health.CriticalWarning, health.CompositeTemperatureCelsius, health.AvailableSparePercent,
            health.SpareThresholdPercent, health.PercentageUsed, Narrow(health.HostReadBytesRoundedUp),
            Narrow(health.HostWrittenBytesRoundedUp), Narrow(health.PowerCycles), Narrow(health.PowerOnHours),
            Narrow(health.UnsafeShutdowns), Narrow(health.MediaErrors), Narrow(health.ErrorLogEntries));
        // Только актуальное измерение, а не произвольный старый ответ.
        if (!ValidSample(sample) || sample.ObservedAtUtc > now || now - sample.ObservedAtUtc > TimeSpan.FromMinutes(5))
            return new(NvmeHealthHistoryStatus.IdentityUnavailable, []);
        try
        {
            if (!SafeDirectoryChain(allowMissing: true)) return new(NvmeHealthHistoryStatus.Unavailable, []);
            Directory.CreateDirectory(_directory);
            if (!SafeDirectoryChain(allowMissing: false) || InspectPath(LockPath, false) == PathKind.Unsafe)
                return new(NvmeHealthHistoryStatus.Unavailable, []);
            FileStream lease;
            try { lease = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return new(NvmeHealthHistoryStatus.Busy, []); }
            using (lease)
            {
                if (lease.Length != 0 || !SafeDirectoryChain(allowMissing: false) ||
                    InspectPath(LockPath, false) != PathKind.Expected)
                    return new(NvmeHealthHistoryStatus.Unavailable, []);
                var primary = InspectPath(HistoryPath, false);
                if (primary == PathKind.Unsafe) return new(NvmeHealthHistoryStatus.Unavailable, []);
                Document? document = primary == PathKind.Missing ? new(2, [], NvmeHealthHistoryPolicy.Default) : TryRead();
                if (document is null) return new(NvmeHealthHistoryStatus.InvalidHistory, []);
                var old = document.Samples;
                var oldPolicy = document.Policy ?? NvmeHealthHistoryPolicy.Default;
                // Не теряем точки при откате часов и не применяем изменение срока хранения.
                var oldView = Bound(old, now, oldPolicy);
                if (old.Any(x => x.ObservedAtUtc > now))
                    return Result(NvmeHealthHistoryStatus.Unchanged, oldView, key, oldPolicy);
                var policy = new NvmeHealthHistoryPolicy(retentionDays ?? oldPolicy.RetentionDays,
                    minimumIntervalMinutes ?? oldPolicy.MinimumIntervalMinutes);
                var retained = Bound(old, now, policy);
                var latest = retained.Where(x => x.DeviceKey == key).MaxBy(x => x.ObservedAtUtc);
                bool add = latest is null || sample.ObservedAtUtc - latest.ObservedAtUtc >= TimeSpan.FromMinutes(policy.MinimumIntervalMinutes);
                var bounded = add ? Bound(retained.Append(sample), now, policy) : retained;
                if (old.SequenceEqual(bounded) && policy == oldPolicy)
                    return Result(NvmeHealthHistoryStatus.Unchanged, oldView, key, oldPolicy);
                if (!TryPublish(bounded, primary, policy))
                    return Result(NvmeHealthHistoryStatus.WriteBlocked, oldView, key, oldPolicy);
                return Result(add ? NvmeHealthHistoryStatus.Saved : NvmeHealthHistoryStatus.PolicyUpdated, bounded, key, policy);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            System.Security.SecurityException or NotSupportedException)
        {
            return new(NvmeHealthHistoryStatus.Unavailable, []);
        }
    }

    private static NvmeHealthHistoryResult Result(NvmeHealthHistoryStatus status,
        IEnumerable<NvmeHealthSample> samples, string key, NvmeHealthHistoryPolicy policy) =>
        new(status, samples.Where(s => s.DeviceKey == key).ToArray()) { Policy = policy };

    private Document? TryRead()
    {
        if (InspectPath(HistoryPath, false) != PathKind.Expected) return null;
        using var stream = new FileStream(HistoryPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaximumFileBytes) return null;
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, MaximumFileBytes + 1L - bytes.Length));
            if (read == 0) break;
            bytes.Write(buffer, 0, read);
            if (bytes.Length > MaximumFileBytes) return null;
        }
        Document? document;
        try { document = JsonSerializer.Deserialize<Document>(bytes.ToArray(), Options); }
        catch (JsonException) { return null; }
        if (document is null || document.Version is not (1 or 2) ||
            (document.Version == 1 && document.Policy is not null) ||
            (document.Version == 2 && document.Policy?.IsValid != true) || document.Samples is null ||
            document.Samples.Length > MaximumSamples || document.Samples.Any(x => !ValidSample(x)) ||
            document.Samples.GroupBy(x => x.DeviceKey, StringComparer.Ordinal).Any(group =>
                group.Count() > MaximumSamplesPerDevice ||
                group.Select(x => x.ObservedAtUtc).Distinct().Count() != group.Count()))
            return null;
        return document;
    }

    private bool TryPublish(NvmeHealthSample[] samples, PathKind original, NvmeHealthHistoryPolicy policy)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new Document(2, samples, policy), Options);
        if (data.Length > MaximumFileBytes || !SafeDirectoryChain(false) ||
            InspectPath(HistoryPath, false) != original || InspectPath(StagingPath, false) != PathKind.Missing)
            return false;
        bool ownsStaging = false;
        try
        {
            using (var stream = new FileStream(StagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsStaging = true;
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            if (!SafeDirectoryChain(false) || InspectPath(StagingPath, false) != PathKind.Expected ||
                InspectPath(HistoryPath, false) != original) return false;
            // Atomic replace; не создаём резервный файл с данными старше retention.
            if (original == PathKind.Expected) File.Replace(StagingPath, HistoryPath, null);
            else File.Move(StagingPath, HistoryPath, overwrite: false);
            ownsStaging = false;
            return true;
        }
        finally
        {
            if (ownsStaging)
            {
                try
                {
                    if (SafeDirectoryChain(false) && InspectPath(StagingPath, false) == PathKind.Expected)
                        File.Delete(StagingPath);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private bool SafeDirectoryChain(bool allowMissing)
    {
        if (OperatingSystem.IsWindows())
        {
            string? root = Path.GetPathRoot(_directory);
            if (root is not { Length: 3 } || !char.IsAsciiLetter(root[0]) || root[1] != ':' ||
                root[2] != '\\' || new DriveInfo(root).DriveType is not DriveType.Fixed)
                return false;
        }
        for (DirectoryInfo? current = new(_directory); current is not null; current = current.Parent)
        {
            var state = InspectPath(current.FullName, true);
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
            return (attributes & UnsafeAttributes) != 0 ||
                ((attributes & FileAttributes.Directory) != 0) != directory ? PathKind.Unsafe : PathKind.Expected;
        }
        catch (FileNotFoundException) { return PathKind.Missing; }
        catch (DirectoryNotFoundException) { return PathKind.Missing; }
    }

    private static ulong? Narrow(BigInteger? value) => value.HasValue &&
        value.Value >= BigInteger.Zero && value.Value <= ulong.MaxValue ? (ulong)value.Value : null;

    private static bool ValidKey(string? key) => key is { Length: 64 } &&
        key.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool ValidSample(NvmeHealthSample? sample) => sample is not null &&
        ValidKey(sample.DeviceKey) && sample.ObservedAtUtc > DateTimeOffset.MinValue &&
        sample.ObservedAtUtc.Offset == TimeSpan.Zero &&
        sample.CompositeTemperatureCelsius is null or >= -272 and <= 300 &&
        sample.AvailableSparePercent is null or <= 100 && sample.SpareThresholdPercent is null or <= 100;

    private static DateTimeOffset Cutoff(DateTimeOffset now, NvmeHealthHistoryPolicy policy)
    {
        var retention = TimeSpan.FromDays(policy.RetentionDays);
        return now - DateTimeOffset.MinValue < retention ? DateTimeOffset.MinValue : now - retention;
    }

    private static NvmeHealthSample[] Bound(IEnumerable<NvmeHealthSample> samples, DateTimeOffset now, NvmeHealthHistoryPolicy policy) =>
        samples.Where(sample => sample.ObservedAtUtc >= Cutoff(now, policy) && sample.ObservedAtUtc <= now)
            .GroupBy(sample => sample.DeviceKey, StringComparer.Ordinal)
            .SelectMany(group => group.OrderByDescending(sample => sample.ObservedAtUtc).Take(MaximumSamplesPerDevice))
            .OrderByDescending(sample => sample.ObservedAtUtc)
            .ThenBy(sample => sample.DeviceKey, StringComparer.Ordinal).Take(MaximumSamples).ToArray();
}
