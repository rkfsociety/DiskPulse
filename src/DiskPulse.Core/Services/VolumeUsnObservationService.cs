using System.Buffers.Binary;
using System.Diagnostics;

namespace Cleaner;

public enum VolumeUsnObservationStatus
{
    Captured, CursorUnchanged, Advanced, AdvancedIncomplete,
    CheckpointInvalid, ConsentRequired, Unsupported, AccessDenied, JournalUnavailable,
    Unavailable, Busy, Cancelled
}

/// <summary>Только временная отметка существующего журнала для текущего сеанса UI.</summary>
public sealed class VolumeUsnCheckpoint
{
    internal VolumeUsnCheckpoint(string guid, ulong serial, ulong journalId, long nextUsn)
    {
        Guid = guid;
        Serial = serial;
        JournalId = journalId;
        NextUsn = nextUsn;
        CapturedAtUtc = DateTimeOffset.UtcNow;
    }

    internal string Guid { get; }
    internal ulong Serial { get; }
    internal ulong JournalId { get; }
    internal long NextUsn { get; }
    public DateTimeOffset CapturedAtUtc { get; }
    public override string ToString() => "Local NTFS journal checkpoint";
}

/// <summary>Количество наблюдаемых записей журнала, не файлов и не байтов.
/// Причины могут пересекаться. Не является снимком ФС или доказательством
/// неизменности содержимого. Не используется для очистки или инкрементального индекса.</summary>
public sealed record VolumeUsnObservedCounts(int Records, int Create, int Delete, int Rename, int HardLink, int DataChange);

public sealed record VolumeUsnObservationResult(VolumeUsnObservationStatus Status)
{
    public VolumeUsnCheckpoint? Checkpoint { get; init; }
    public VolumeUsnObservedCounts? Counts { get; init; }
    public DateTimeOffset? ObservedAtUtc { get; init; }
    /// <summary>Журнал продолжил меняться после верхней границы прочитанного интервала.</summary>
    public bool MoreRecentEventsPossible { get; init; }
}

/// <summary>
/// Отдельное явное наблюдение существующего журнала только для доступного
/// локального Fixed NTFS. Не создаёт journal, не повышает права, не читает
/// содержимое. Нет автозапуска, хранения на диск или изменения file index.
/// </summary>
public sealed class VolumeUsnObservationService
{
    private readonly Func<IDisposable?> _tryAcquire;
    private readonly Func<string, string, UsnJournalOpenResult> _open;
    public VolumeUsnObservationService() : this(
        () => StandaloneInstanceLease.TryAcquire(StandaloneInstanceLease.InstanceName + ".VolumeAnalysis"),
        OpenPlatform) { }

    internal VolumeUsnObservationService(Func<IDisposable?> tryAcquire,
        Func<string, string, UsnJournalOpenResult> open)
    {
        _tryAcquire = tryAcquire;
        _open = open;
    }

    public Task<VolumeUsnObservationResult> CaptureAsync(VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot, bool explicitConsent, CancellationToken token = default) =>
        RunAsync(selectedVolume, selectedDriveRoot, null, explicitConsent, false, token);

    public Task<VolumeUsnObservationResult> CheckAsync(VolumeInventoryEntry selectedVolume,
        string selectedDriveRoot, VolumeUsnCheckpoint checkpoint, bool explicitConsent, CancellationToken token = default) =>
        RunAsync(selectedVolume, selectedDriveRoot, checkpoint, explicitConsent, true, token);

    private Task<VolumeUsnObservationResult> RunAsync(VolumeInventoryEntry selected, string root,
        VolumeUsnCheckpoint? checkpoint, bool consent, bool check, CancellationToken token)
    {
        if (!consent) return Task.FromResult(new VolumeUsnObservationResult(VolumeUsnObservationStatus.ConsentRequired));
        ArgumentNullException.ThrowIfNull(selected);
        if (!OperatingSystem.IsWindows() ||
            !WindowsRootAllocationSelection.TryPlan(selected, root, out var drive, out var guid))
            return Task.FromResult(new VolumeUsnObservationResult(VolumeUsnObservationStatus.Unsupported));
        if (check && (checkpoint is null || !checkpoint.Guid.Equals(guid, StringComparison.OrdinalIgnoreCase)))
            return Task.FromResult(new VolumeUsnObservationResult(VolumeUsnObservationStatus.CheckpointInvalid));
        if (token.IsCancellationRequested)
            return Task.FromResult(new VolumeUsnObservationResult(VolumeUsnObservationStatus.Cancelled));
        return Task.Run(() =>
        {
            if (token.IsCancellationRequested) return new VolumeUsnObservationResult(VolumeUsnObservationStatus.Cancelled);
            using var lease = _tryAcquire();
            if (lease is null) return new VolumeUsnObservationResult(VolumeUsnObservationStatus.Busy);
            var opened = _open(drive, guid);
            using var source = opened.Source;
            if (token.IsCancellationRequested) return new VolumeUsnObservationResult(VolumeUsnObservationStatus.Cancelled);
            return source is null ? new VolumeUsnObservationResult(opened.Status)
                : UsnObservationEngine.Run(source, guid, checkpoint, token);
        });
    }

    private static UsnJournalOpenResult OpenPlatform(string drive, string guid) =>
        OperatingSystem.IsWindows() ? WindowsUsnJournalReader.Open(drive, guid)
            : new(VolumeUsnObservationStatus.Unsupported);
}

internal enum UsnIoStatus { Ok, AccessDenied, JournalUnavailable, CheckpointInvalid, Unavailable }
internal readonly record struct UsnJournalState(ulong JournalId, long FirstUsn, long NextUsn, long LowestValidUsn,
    long MaxUsn, ushort MinVersion, ushort MaxVersion)
{
    internal bool IsValid => JournalId != 0 && FirstUsn >= 0 && NextUsn >= FirstUsn &&
        LowestValidUsn >= 0 && LowestValidUsn <= NextUsn && MaxUsn >= NextUsn &&
        ((MinVersion == 0 && MaxVersion == 0) || (MinVersion >= 2 && MaxVersion >= MinVersion));
    internal bool Retains(long start) => start >= Math.Max(FirstUsn, LowestValidUsn) && start <= NextUsn;
}

internal interface IUsnJournalSource : IDisposable
{
    ulong Serial { get; }
    bool SameVolume();
    UsnIoStatus Query(out UsnJournalState state);
    UsnIoStatus Read(long cursor, UsnJournalState state, byte[] clearedBuffer, out int used);
}
internal sealed record UsnJournalOpenResult(VolumeUsnObservationStatus Status, IUsnJournalSource? Source = null);

internal static class UsnObservationEngine
{
    internal const int BufferBytes = 64 * 1024;
    internal const int MaximumBatches = 64;
    internal const int MaximumRecords = 20_000;
    internal static readonly TimeSpan MaximumDuration = TimeSpan.FromSeconds(5);

    internal static VolumeUsnObservationResult Run(IUsnJournalSource source, string confirmedGuid,
        VolumeUsnCheckpoint? checkpoint, CancellationToken token)
    {
        if (token.IsCancellationRequested) return new(VolumeUsnObservationStatus.Cancelled);
        var timer = Stopwatch.StartNew();
        if (source.Serial == 0 || !source.SameVolume()) return new(VolumeUsnObservationStatus.Unavailable);
        if (checkpoint != null && (!checkpoint.Guid.Equals(confirmedGuid, StringComparison.OrdinalIgnoreCase) ||
            checkpoint.Serial != source.Serial))
            return new(VolumeUsnObservationStatus.CheckpointInvalid);
        var io = source.Query(out var state);
        if (token.IsCancellationRequested) return new(VolumeUsnObservationStatus.Cancelled);
        if (io != UsnIoStatus.Ok) return new(Map(io));
        if (!state.IsValid || !source.SameVolume() || timer.Elapsed >= MaximumDuration)
            return new(VolumeUsnObservationStatus.Unavailable);
        if (token.IsCancellationRequested) return new(VolumeUsnObservationStatus.Cancelled);
        if (checkpoint is null)
            return new(VolumeUsnObservationStatus.Captured)
            {
                Checkpoint = new(confirmedGuid, source.Serial, state.JournalId, state.NextUsn),
                ObservedAtUtc = DateTimeOffset.UtcNow
            };
        if (checkpoint.JournalId != state.JournalId || !state.Retains(checkpoint.NextUsn))
            return new(VolumeUsnObservationStatus.CheckpointInvalid);

        long start = checkpoint.NextUsn, cursor = start, target = state.NextUsn;
        var totals = new VolumeUsnObservedCounts(0, 0, 0, 0, 0, 0);
        bool incomplete = state.MinVersion == 0 || state.MaxVersion > 4 || state.MinVersion > 3;
        var buffer = new byte[BufferBytes];
        try
        {
            for (int batch = 0; cursor < target && !incomplete; batch++)
            {
                if (token.IsCancellationRequested) return new(VolumeUsnObservationStatus.Cancelled);
                if (batch >= MaximumBatches || timer.Elapsed >= MaximumDuration)
                { incomplete = true; break; }
                Array.Clear(buffer);
                io = source.Read(cursor, state, buffer, out int used);
                if (token.IsCancellationRequested) return new(VolumeUsnObservationStatus.Cancelled);
                if (io == UsnIoStatus.CheckpointInvalid) return new(VolumeUsnObservationStatus.CheckpointInvalid);
                if (io != UsnIoStatus.Ok) return new(Map(io));
                if (used < 8 || used > buffer.Length ||
                    !UsnJournalBuffer.TryParseBatch(buffer.AsSpan(0, used), cursor, target, out long next, out var counts) ||
                    next <= cursor || totals.Records > MaximumRecords - counts.Records)
                { incomplete = true; break; }
                if (timer.Elapsed >= MaximumDuration) { incomplete = true; break; }
                cursor = next;
                totals = new(totals.Records + counts.Records, totals.Create + counts.Create,
                    totals.Delete + counts.Delete, totals.Rename + counts.Rename,
                    totals.HardLink + counts.HardLink, totals.DataChange + counts.DataChange);
            }
        }
        finally { Array.Clear(buffer); }

        if (token.IsCancellationRequested) return new(VolumeUsnObservationStatus.Cancelled);
        if (timer.Elapsed >= MaximumDuration)
            return new(target > start ? VolumeUsnObservationStatus.AdvancedIncomplete : VolumeUsnObservationStatus.Unavailable);
        io = source.Query(out var final);
        if (token.IsCancellationRequested) return new(VolumeUsnObservationStatus.Cancelled);
        if (io != UsnIoStatus.Ok) return new(Map(io));
        if (!source.SameVolume() || !final.IsValid || final.JournalId != state.JournalId ||
            !final.Retains(start) || final.NextUsn < Math.Max(target, cursor))
            return new(VolumeUsnObservationStatus.CheckpointInvalid);
        if (timer.Elapsed >= MaximumDuration)
            return new(target > start || final.NextUsn > start ? VolumeUsnObservationStatus.AdvancedIncomplete : VolumeUsnObservationStatus.Unavailable);
        if (token.IsCancellationRequested) return new(VolumeUsnObservationStatus.Cancelled);

        // Даже ноль записей не означает отсутствие изменений, если USN сдвинулся.
        // Отметку не продвигаем: простой пересчёт журнала не обновляет file index.
        if (start == target && final.NextUsn == start)
            return new(VolumeUsnObservationStatus.CursorUnchanged) { ObservedAtUtc = DateTimeOffset.UtcNow };
        if (incomplete || cursor < target || start == target)
            return new(VolumeUsnObservationStatus.AdvancedIncomplete) { ObservedAtUtc = DateTimeOffset.UtcNow };
        return new(VolumeUsnObservationStatus.Advanced)
        {
            Counts = totals, ObservedAtUtc = DateTimeOffset.UtcNow,
            MoreRecentEventsPossible = final.NextUsn > target
        };
    }

    private static VolumeUsnObservationStatus Map(UsnIoStatus status) => status switch
    {
        UsnIoStatus.AccessDenied => VolumeUsnObservationStatus.AccessDenied,
        UsnIoStatus.JournalUnavailable => VolumeUsnObservationStatus.JournalUnavailable,
        UsnIoStatus.CheckpointInvalid => VolumeUsnObservationStatus.CheckpointInvalid,
        _ => VolumeUsnObservationStatus.Unavailable
    };
}

/// <summary>ABI-парсер метаданных V2/V3, без декодирования имён или сохранения ID.
/// Не интерпретирует незнакомые версии/фрагменты V4 как нулевое число записей.</summary>
internal static class UsnJournalBuffer
{
    internal static bool TryBuildReadRequest(long cursor, UsnJournalState state, out byte[]? request)
    {
        request = null;
        if (!state.IsValid || !state.Retains(cursor) || state.MinVersion < 2 || state.MaxVersion > 4)
            return false;
        // READ_USN_JOURNAL_DATA_V1, native alignment 8. Не ограничиваем причины
        // или версии молча; ReturnOnlyOnClose/Timeout/BytesToWaitFor остаются 0.
        request = new byte[48];
        BinaryPrimitives.WriteInt64LittleEndian(request, cursor);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), uint.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(request.AsSpan(32), state.JournalId);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(40), state.MinVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(42), state.MaxVersion);
        return true;
    }

    internal static bool TryParseState(ReadOnlySpan<byte> buffer, out UsnJournalState state)
    {
        state = default;
        if (buffer.Length is not (56 or 60 or 64 or 80)) return false;
        ushort min = buffer.Length == 56 ? (ushort)0 : BinaryPrimitives.ReadUInt16LittleEndian(buffer[56..]);
        ushort max = buffer.Length == 56 ? (ushort)0 : BinaryPrimitives.ReadUInt16LittleEndian(buffer[58..]);
        state = new(BinaryPrimitives.ReadUInt64LittleEndian(buffer),
            BinaryPrimitives.ReadInt64LittleEndian(buffer[8..]), BinaryPrimitives.ReadInt64LittleEndian(buffer[16..]),
            BinaryPrimitives.ReadInt64LittleEndian(buffer[24..]), BinaryPrimitives.ReadInt64LittleEndian(buffer[32..]),
            min, max);
        return state.IsValid;
    }

    internal static bool TryParseBatch(ReadOnlySpan<byte> buffer, long cursor, long upperExclusive,
        out long next, out VolumeUsnObservedCounts counts)
    {
        next = 0;
        counts = new(0, 0, 0, 0, 0, 0);
        if (buffer.Length < 8 || buffer.Length > UsnObservationEngine.BufferBytes || cursor < 0 ||
            upperExclusive < cursor) return false;
        next = BinaryPrimitives.ReadInt64LittleEndian(buffer);
        if (next < cursor) return false;
        int offset = 8, records = 0, create = 0, delete = 0, rename = 0, links = 0, data = 0;
        long previous = cursor - 1;
        while (offset < buffer.Length)
        {
            var record = buffer[offset..];
            if (record.Length < 8) return false;
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(record);
            ushort major = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
            ushort minor = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
            if (major is not (2 or 3) || minor != 0) return false;
            int extra = major == 3 ? 16 : 0;
            int header = 60 + extra;
            if (length < header || (length & 7) != 0 || length > record.Length) return false;
            long usn = BinaryPrimitives.ReadInt64LittleEndian(record[(24 + extra)..]);
            uint reason = BinaryPrimitives.ReadUInt32LittleEndian(record[(40 + extra)..]);
            int nameBytes = BinaryPrimitives.ReadUInt16LittleEndian(record[(56 + extra)..]);
            int nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[(58 + extra)..]);
            if (usn <= previous || usn >= next || reason == 0 || nameBytes <= 0 ||
                (nameBytes & 1) != 0 || (nameOffset & 1) != 0 || nameOffset < header ||
                nameOffset > length || nameBytes > length - nameOffset)
                return false;
            previous = usn;
            if (usn < upperExclusive)
            {
                records++;
                if ((reason & 0x100u) != 0) create++;
                if ((reason & 0x200u) != 0) delete++;
                if ((reason & 0x3000u) != 0) rename++;
                if ((reason & 0x10000u) != 0) links++;
                if ((reason & 0x77u) != 0) data++;
            }
            offset += (int)length;
        }
        counts = new(records, create, delete, rename, links, data);
        return true;
    }
}
