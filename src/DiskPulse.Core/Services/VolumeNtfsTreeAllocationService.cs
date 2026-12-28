using System.Diagnostics;

namespace Cleaner;

public enum VolumeNtfsTreeAllocationStatus
{
    Observed, Partial, ConsentRequired, Unsupported, Unavailable, Busy, Cancelled, Changed
}

/// <summary>Ограниченное наблюдение NTFS AllocationSize обычного потока файлов.
/// Не физические уникальные блоки тома, не данные каталога/ADS/ФС и не
/// объём освобождения при удалении. Наблюдения не атомарны.</summary>
public sealed record VolumeNtfsTreeAllocationResult(VolumeNtfsTreeAllocationStatus Status)
{
    public DateTimeOffset? ObservedAtUtc { get; init; }
    public int? FileEntries { get; init; }
    public int? ObservedUniqueFiles { get; init; }
    public int? KnownAllocationFiles { get; init; }
    public int? UnknownAllocationFiles { get; init; }
    public int? RepeatedFileIdentityEntries { get; init; }
    public int? IdentityConflicts { get; init; }
    public int? DirectoriesObserved { get; init; }
    public int? SkippedDirectories { get; init; }
    public int? SkippedUnsafeEntries { get; init; }
    public bool LimitReached { get; init; }
    public long? KnownReportedAllocationBytes { get; init; }
    public long? CompleteObservedRegularFileAllocationBytes { get; init; }
}

/// <summary>Отдельный явно подтверждённый обход метаданных выбранного Fixed NTFS.
/// Не сохраняет пути/ID, не запускается из обычного анализа, не читает содержимое.</summary>
public sealed class VolumeNtfsTreeAllocationService
{
    private readonly Func<IDisposable?> _tryAcquire;
    private readonly Func<VolumeInventoryEntry, string, CancellationToken, VolumeNtfsTreeAllocationResult> _observe;
    public VolumeNtfsTreeAllocationService() : this(
        () => StandaloneInstanceLease.TryAcquire(StandaloneInstanceLease.InstanceName + ".VolumeAnalysis"), ObservePlatform) { }

    internal VolumeNtfsTreeAllocationService(Func<IDisposable?> tryAcquire,
        Func<VolumeInventoryEntry, string, CancellationToken, VolumeNtfsTreeAllocationResult> observe)
    {
        _tryAcquire = tryAcquire;
        _observe = observe;
    }

    public Task<VolumeNtfsTreeAllocationResult> ObserveAsync(VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot, bool explicitConsent, CancellationToken token = default)
    {
        if (!explicitConsent) return Task.FromResult(new VolumeNtfsTreeAllocationResult(VolumeNtfsTreeAllocationStatus.ConsentRequired));
        ArgumentNullException.ThrowIfNull(selectedVolume);
        if (!OperatingSystem.IsWindows() ||
            !WindowsRootAllocationSelection.TryPlan(selectedVolume, selectedDriveRoot, out _, out _))
            return Task.FromResult(new VolumeNtfsTreeAllocationResult(VolumeNtfsTreeAllocationStatus.Unsupported));
        if (token.IsCancellationRequested)
            return Task.FromResult(new VolumeNtfsTreeAllocationResult(VolumeNtfsTreeAllocationStatus.Cancelled));
        return Task.Run(() =>
        {
            if (token.IsCancellationRequested) return new VolumeNtfsTreeAllocationResult(VolumeNtfsTreeAllocationStatus.Cancelled);
            using var lease = _tryAcquire();
            if (lease is null) return new VolumeNtfsTreeAllocationResult(VolumeNtfsTreeAllocationStatus.Busy);
            return _observe(selectedVolume, selectedDriveRoot, token);
        });
    }

    private static VolumeNtfsTreeAllocationResult ObservePlatform(VolumeInventoryEntry selected, string root, CancellationToken token) =>
        OperatingSystem.IsWindows() ? WindowsNativeAllocationTree.Observe(selected, root, token)
            : new(VolumeNtfsTreeAllocationStatus.Unsupported);
}

internal sealed record WindowsAllocationDirectoryRead(
    WindowsDirectoryLookupStatus Status, IReadOnlyList<WindowsDirectoryMetadataObservation>? Entries = null,
    int Examined = 0, int SkippedUnsafe = 0);

/// <summary>Источник только уже удерживаемых verified directory handles. Метод
/// OpenObservedChild принимает только объект из последнего успешного Read, не путь.</summary>
internal interface IWindowsAllocationTreeDirectory : IDisposable
{
    WindowsNtfsDirectoryState State { get; }
    bool StillVerified();
    WindowsAllocationDirectoryRead Read(int remainingRecords, TimeSpan remainingDuration, CancellationToken token);
    IWindowsAllocationTreeDirectory? OpenObservedChild(WindowsDirectoryMetadataObservation entry, CancellationToken token);
}

/// <summary>Полное ограниченное чтение одного каталога. Небезопасные записи
/// не становятся целями открытия. Повторные и case-conflicting имена не
/// публикуются, поскольку снимок этого каталога неоднозначен.</summary>
internal static class WindowsAllocationDirectoryEnumeration
{
    internal static WindowsAllocationDirectoryRead Read(IWindowsDirectoryBatchSource source,
        WindowsNtfsDirectoryState expected, int remainingRecords, TimeSpan remainingDuration, CancellationToken token)
    {
        if (!expected.IsSafe) return new(WindowsDirectoryLookupStatus.InvalidSelection);
        if (remainingRecords <= 0) return new(WindowsDirectoryLookupStatus.LimitReached);
        if (remainingDuration <= TimeSpan.Zero) return new(WindowsDirectoryLookupStatus.TimeLimit);
        var duration = remainingDuration < WindowsDirectoryIdentityLookup.MaximumDuration
            ? remainingDuration : WindowsDirectoryIdentityLookup.MaximumDuration;
        var timer = Stopwatch.StartNew();
        var buffer = new byte[WindowsDirectoryMetadataParser.MaximumBufferBytes];
        var entries = new List<WindowsDirectoryMetadataObservation>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int examined = 0, skipped = 0;
        try
        {
            for (int batch = 0; batch <= WindowsDirectoryIdentityLookup.MaximumBatches; batch++)
            {
                if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled, Examined: examined);
                if (timer.Elapsed >= duration)
                    return new(WindowsDirectoryLookupStatus.TimeLimit, Examined: examined);
                if (!source.TryReadState(out var current) || !current.IsSafe)
                    return new(WindowsDirectoryLookupStatus.ParentUnavailable, Examined: examined);
                if (current != expected) return new(WindowsDirectoryLookupStatus.ParentChanged, Examined: examined);
                Array.Clear(buffer);
                var status = source.ReadBatch(batch == 0, buffer);
                if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled, Examined: examined);
                if (timer.Elapsed >= duration)
                    return new(WindowsDirectoryLookupStatus.TimeLimit, Examined: examined);
                if (status == WindowsDirectoryBatchReadStatus.End)
                {
                    if (!source.TryReadState(out var final) || !final.IsSafe)
                        return new(WindowsDirectoryLookupStatus.ParentUnavailable, Examined: examined);
                    if (final != expected) return new(WindowsDirectoryLookupStatus.ParentChanged, Examined: examined);
                    if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled, Examined: examined);
                    return new(WindowsDirectoryLookupStatus.Observed, entries.AsReadOnly(), examined, skipped);
                }
                if (status != WindowsDirectoryBatchReadStatus.Data)
                    return new(WindowsDirectoryLookupStatus.Unavailable, Examined: examined);
                if (batch == WindowsDirectoryIdentityLookup.MaximumBatches)
                    return new(WindowsDirectoryLookupStatus.LimitReached, Examined: examined);
                if (!WindowsDirectoryMetadataParser.TryParse(buffer, out var parsed) || parsed is null)
                    return new(WindowsDirectoryLookupStatus.Malformed, Examined: examined);
                int count = parsed.Entries.Count + parsed.SkippedDotEntries + parsed.SkippedUnsafe;
                if (count > remainingRecords - examined ||
                    count > WindowsDirectoryIdentityLookup.MaximumRecords - examined)
                    return new(WindowsDirectoryLookupStatus.LimitReached, Examined: remainingRecords);
                examined += count;
                skipped += parsed.SkippedUnsafe;
                foreach (var item in parsed.Entries)
                {
                    if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled, Examined: examined);
                    if (!names.Add(item.Name))
                        return new(WindowsDirectoryLookupStatus.UnsafeOrAmbiguous, Examined: examined);
                    entries.Add(item);
                }
            }
            return new(WindowsDirectoryLookupStatus.LimitReached, Examined: examined);
        }
        finally { Array.Clear(buffer); }
    }
}

internal static class WindowsAllocationTreeObservation
{
    internal const int MaximumRecords = 100_000;
    internal const int MaximumDirectories = 4096;
    internal const int MaximumDepth = 32;
    internal static readonly TimeSpan MaximumDuration = TimeSpan.FromSeconds(20);

    private sealed class Frame(IWindowsAllocationTreeDirectory directory, WindowsAllocationDirectoryRead read)
    {
        internal IWindowsAllocationTreeDirectory Directory { get; } = directory;
        internal IReadOnlyList<WindowsDirectoryMetadataObservation> Entries { get; } = read.Entries!;
        internal int Next { get; set; }
    }

    private sealed class FileIdentity(WindowsDirectoryMetadataObservation first)
    {
        internal WindowsDirectoryMetadataObservation First { get; } = first;
        internal bool Conflict { get; set; }
        internal bool Known => !Conflict && First.ReportedAllocationBytes.HasValue &&
            First.CreationTime.HasValue && First.LastWriteTime.HasValue && First.ChangeTime.HasValue;
    }

    internal static VolumeNtfsTreeAllocationResult Read(IWindowsAllocationTreeDirectory root, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var frames = new Stack<Frame>();
        // ID непрозрачный локальный NTFS reference, только на время этого
        // обхода. Не хранится в снимке/файле, не выдаётся UI.
        var directoryIds = new HashSet<ulong> { root.State.FileId };
        var fileIds = new Dictionary<ulong, FileIdentity>();
        int examined = 0, fileEntries = 0, directories = 0, skippedDirs = 0, skippedUnsafe = 0;
        bool partial = false, limitsHit = false;

        bool AncestorsStable()
        {
            foreach (var frame in frames)
                if (!frame.Directory.StillVerified()) return false;
            return true;
        }

        WindowsAllocationDirectoryRead ReadDirectory(IWindowsAllocationTreeDirectory directory)
        {
            var read = directory.Read(MaximumRecords - examined, MaximumDuration - clock.Elapsed, token);
            // Учитываем затраты и пропуски даже незавершённых запросов.
            examined = Math.Min(MaximumRecords, examined + Math.Max(0, read.Examined));
            if (read.Status is WindowsDirectoryLookupStatus.LimitReached or WindowsDirectoryLookupStatus.TimeLimit)
                limitsHit = true;
            if (read.Status == WindowsDirectoryLookupStatus.Observed && read.Entries != null)
            {
                directories++;
                skippedUnsafe += read.SkippedUnsafe;
                if (read.SkippedUnsafe != 0) partial = true;
            }
            return read;
        }

        try
        {
            if (token.IsCancellationRequested) return new(VolumeNtfsTreeAllocationStatus.Cancelled);
            if (!root.State.IsSafe || !root.StillVerified()) return new(VolumeNtfsTreeAllocationStatus.Unavailable);
            var first = ReadDirectory(root);
            if (token.IsCancellationRequested) return new(VolumeNtfsTreeAllocationStatus.Cancelled);
            if (first.Status != WindowsDirectoryLookupStatus.Observed || first.Entries is null)
                return new(first.Status == WindowsDirectoryLookupStatus.ParentChanged
                    ? VolumeNtfsTreeAllocationStatus.Changed : VolumeNtfsTreeAllocationStatus.Unavailable);
            frames.Push(new(root, first));

            while (frames.Count > 0)
            {
                if (token.IsCancellationRequested) return new(VolumeNtfsTreeAllocationStatus.Cancelled);
                var frame = frames.Peek();
                // Метаданные файлов уже получены одной завершённой пачкой/выдачей.
                // Не делаем дорогие native state queries на каждый file record,
                // но проверяем цепочку периодически и обязательно на переходах.
                if ((frame.Next % 256 == 0 || frame.Next == frame.Entries.Count) &&
                    !AncestorsStable()) return new(VolumeNtfsTreeAllocationStatus.Changed);
                if (clock.Elapsed >= MaximumDuration)
                { partial = limitsHit = true; break; }
                if (frame.Next == frame.Entries.Count)
                {
                    var closed = frames.Pop();
                    if (!ReferenceEquals(closed.Directory, root)) closed.Directory.Dispose();
                    continue;
                }

                var item = frame.Entries[frame.Next++];
                if (!item.IsDirectory)
                {
                    fileEntries++;
                    if (!fileIds.TryGetValue(item.FileId, out var group))
                    {
                        group = new(item);
                        fileIds.Add(item.FileId, group);
                    }
                    else if (!Equivalent(group.First, item)) group.Conflict = true;
                    if (directoryIds.Contains(item.FileId)) group.Conflict = true;
                    continue;
                }

                if (!directoryIds.Add(item.FileId))
                { skippedDirs++; partial = true; continue; }
                if (fileIds.TryGetValue(item.FileId, out var collision))
                {
                    collision.Conflict = true;
                    skippedDirs++; partial = true; continue;
                }
                if (frames.Count >= MaximumDepth || directories >= MaximumDirectories || examined >= MaximumRecords)
                { skippedDirs++; partial = limitsHit = true; continue; }
                if (!IsSafeOrdinaryDirectory(item))
                { skippedDirs++; partial = true; continue; }
                if (!AncestorsStable()) return new(VolumeNtfsTreeAllocationStatus.Changed);

                var child = frame.Directory.OpenObservedChild(item, token);
                if (token.IsCancellationRequested)
                { child?.Dispose(); return new(VolumeNtfsTreeAllocationStatus.Cancelled); }
                if (!frame.Directory.StillVerified())
                { child?.Dispose(); return new(VolumeNtfsTreeAllocationStatus.Changed); }
                if (child is null)
                { skippedDirs++; partial = true; continue; }
                bool transferred = false;
                try
                {
                    if (!MatchesDirectory(child.State, frame.Directory.State, item) || !child.StillVerified())
                    { skippedDirs++; partial = true; continue; }
                    var read = ReadDirectory(child);
                    if (token.IsCancellationRequested) return new(VolumeNtfsTreeAllocationStatus.Cancelled);
                    if (!frame.Directory.StillVerified()) return new(VolumeNtfsTreeAllocationStatus.Changed);
                    if (read.Status != WindowsDirectoryLookupStatus.Observed || read.Entries is null)
                    { skippedDirs++; partial = true; continue; }
                    frames.Push(new(child, read));
                    transferred = true;
                }
                finally { if (!transferred) child.Dispose(); }
            }

            if (token.IsCancellationRequested) return new(VolumeNtfsTreeAllocationStatus.Cancelled);
            if (!AncestorsStable() || !root.StillVerified()) return new(VolumeNtfsTreeAllocationStatus.Changed);
            long bytes = 0;
            int known = 0, unknown = 0, conflicts = 0;
            foreach (var group in fileIds.Values)
            {
                if (token.IsCancellationRequested) return new(VolumeNtfsTreeAllocationStatus.Cancelled);
                if (group.Conflict) conflicts++;
                if (!group.Known) { unknown++; continue; }
                long value = group.First.ReportedAllocationBytes!.Value;
                if (value < 0 || bytes > long.MaxValue - value)
                    return new(VolumeNtfsTreeAllocationStatus.Unavailable);
                bytes += value;
                known++;
            }
            if (!root.StillVerified()) return new(VolumeNtfsTreeAllocationStatus.Changed);
            partial |= unknown != 0 || conflicts != 0;
            if (token.IsCancellationRequested) return new(VolumeNtfsTreeAllocationStatus.Cancelled);
            return new(partial ? VolumeNtfsTreeAllocationStatus.Partial : VolumeNtfsTreeAllocationStatus.Observed)
            {
                ObservedAtUtc = DateTimeOffset.UtcNow, FileEntries = fileEntries,
                ObservedUniqueFiles = fileIds.Count, KnownAllocationFiles = known,
                UnknownAllocationFiles = unknown, RepeatedFileIdentityEntries = fileEntries - fileIds.Count,
                IdentityConflicts = conflicts, DirectoriesObserved = directories,
                SkippedDirectories = skippedDirs, SkippedUnsafeEntries = skippedUnsafe, LimitReached = limitsHit,
                KnownReportedAllocationBytes = known > 0 || !partial ? bytes : null,
                CompleteObservedRegularFileAllocationBytes = partial ? null : bytes
            };
        }
        finally
        {
            while (frames.Count > 0)
            {
                var frame = frames.Pop();
                if (!ReferenceEquals(frame.Directory, root)) frame.Directory.Dispose();
            }
        }
    }

    // Не доверяем совпавшему ID, если метаданные разных имён конфликтуют.
    // Unknown никогда не превращается в 0 и не даёт false hard-link certainty.
    private static bool Equivalent(WindowsDirectoryMetadataObservation first, WindowsDirectoryMetadataObservation next) =>
        first.Attributes == next.Attributes && first.LogicalBytes == next.LogicalBytes &&
        first.ReportedAllocationBytes == next.ReportedAllocationBytes &&
        first.CreationTime.HasValue && first.LastWriteTime.HasValue && first.ChangeTime.HasValue &&
        first.CreationTime == next.CreationTime && first.LastWriteTime == next.LastWriteTime &&
        first.ChangeTime == next.ChangeTime;

    internal static bool IsSafeOrdinaryDirectory(WindowsDirectoryMetadataObservation item) =>
        item.IsDirectory && item.FileId != 0 && WindowsDirectoryMetadataParser.IsSingleSafeComponent(item.Name) &&
        (item.Attributes & (WindowsDirectoryMetadataParser.ExcludedAttributes | 0x200u | 0x800u | 0x4000u)) == 0 &&
        item.CreationTime.HasValue && item.LastWriteTime.HasValue && item.ChangeTime.HasValue;

    internal static bool MatchesDirectory(WindowsNtfsDirectoryState actual, WindowsNtfsDirectoryState parent,
        WindowsDirectoryMetadataObservation observed) => actual.IsSafe && IsSafeOrdinaryDirectory(observed) &&
        actual.VolumeSerial == parent.VolumeSerial && actual.FileId == observed.FileId &&
        actual.FileId != parent.FileId && actual.Attributes == observed.Attributes &&
        actual.CreationTime == observed.CreationTime && actual.LastWriteTime == observed.LastWriteTime &&
        actual.ChangeTime == observed.ChangeTime;
}
