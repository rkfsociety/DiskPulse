using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace Cleaner.Tests;

public sealed class UsnJournalObservationTests
{
    private const string Guid = @"\\?\Volume{d163aa12-7adf-44bc-95f8-857fc3e88b1b}\";
    private static UsnJournalState State(long next = 100, long first = 8, long lowest = 8, ulong id = 31) =>
        new(id, first, next, lowest, 10_000_000, 2, 4);
    private static VolumeUsnCheckpoint Checkpoint(long next = 100, ulong serial = 17, ulong id = 31) =>
        new(Guid, serial, id, next);
    private static VolumeInventoryEntry Selected => new(Guid, [@"X:\"], null, "NTFS",
        VolumeInventoryKind.Fixed, VolumeInventoryAvailability.Available, 10_000, 5_000, 5_000, null);

    private static byte[] StateBytes(UsnJournalState state, int size = 80)
    {
        var data = new byte[size];
        BinaryPrimitives.WriteUInt64LittleEndian(data, state.JournalId);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(8), state.FirstUsn);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16), state.NextUsn);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(24), state.LowestValidUsn);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(32), state.MaxUsn);
        if (size >= 60)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(56), state.MinVersion);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(58), state.MaxVersion);
        }
        return data;
    }

    private static byte[] Record(long usn, uint reason, ushort version = 2)
    {
        byte[] name = Encoding.Unicode.GetBytes("synthetic-local");
        int extra = version == 3 ? 16 : 0;
        int offset = 60 + extra;
        var bytes = new byte[(offset + name.Length + 7) & ~7];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)bytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), version);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24 + extra), usn);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40 + extra), reason);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(56 + extra), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(58 + extra), (ushort)offset);
        name.CopyTo(bytes, offset);
        return bytes;
    }

    private static byte[] Batch(long next, params byte[][] records)
    {
        var prefix = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(prefix, next);
        return prefix.Concat(records.SelectMany(x => x)).ToArray();
    }

    private sealed class Source : IUsnJournalSource
    {
        internal UsnJournalState Initial { get; init; } = State();
        internal UsnJournalState Final { get; init; } = State();
        internal byte[][] Batches { get; init; } = [];
        internal UsnIoStatus QueryStatus { get; init; } = UsnIoStatus.Ok;
        internal UsnIoStatus ReadStatus { get; init; } = UsnIoStatus.Ok;
        internal int ChangeVolumeOn { get; init; } = -1;
        internal Action? OnRead { get; init; }
        internal int Queries { get; private set; }
        internal int Reads { get; private set; }
        internal int MountChecks { get; private set; }
        internal bool Disposed { get; private set; }
        public ulong Serial { get; init; } = 17;
        public bool SameVolume() => ++MountChecks != ChangeVolumeOn;
        public UsnIoStatus Query(out UsnJournalState state)
        {
            state = Queries++ == 0 ? Initial : Final;
            return QueryStatus;
        }
        public UsnIoStatus Read(long cursor, UsnJournalState state, byte[] clearedBuffer, out int used)
        {
            Assert.True(clearedBuffer.All(b => b == 0));
            OnRead?.Invoke();
            int i = Reads++;
            if (i >= Batches.Length) { used = 0; return ReadStatus == UsnIoStatus.Ok ? UsnIoStatus.Unavailable : ReadStatus; }
            var batch = Batches[i];
            batch.CopyTo(clearedBuffer, 0);
            used = batch.Length;
            return ReadStatus;
        }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void NativeReadRequestUsesAllReasonsNoWaitNoCloseFilterAndFullVersionRange()
    {
        Assert.True(UsnJournalBuffer.TryBuildReadRequest(100, State(200), out var request));
        Assert.NotNull(request);
        Assert.Equal(48, request!.Length);
        Assert.Equal(100L, BinaryPrimitives.ReadInt64LittleEndian(request));
        Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(8)));
        Assert.True(request.AsSpan(12, 20).ToArray().All(b => b == 0));
        Assert.Equal(31UL, BinaryPrimitives.ReadUInt64LittleEndian(request.AsSpan(32)));
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(40)));
        Assert.Equal((ushort)4, BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(42)));
        Assert.False(UsnJournalBuffer.TryBuildReadRequest(99, State(first: 100), out _));
        Assert.False(UsnJournalBuffer.TryBuildReadRequest(100, State() with { MinVersion = 0, MaxVersion = 0 }, out _));
        Assert.False(UsnJournalBuffer.TryBuildReadRequest(100, State() with { MaxVersion = 5 }, out _));
    }

    [Fact]
    public void QueryParsesOnlyKnownBoundsAndV0NeverAssumesNewVersions()
    {
        Assert.True(UsnJournalBuffer.TryParseState(StateBytes(State()), out var observed));
        Assert.Equal(State(), observed);
        Assert.True(UsnJournalBuffer.TryParseState(StateBytes(State(), 56), out var legacy));
        Assert.Equal((ushort)0, legacy.MinVersion);
        Assert.False(UsnJournalBuffer.TryParseState(StateBytes(State(), 55).AsSpan(0, 55), out _));
        Assert.False(UsnJournalBuffer.TryParseState(StateBytes(State(next: 100, first: 101)), out _));
        Assert.False(UsnJournalBuffer.TryParseState(StateBytes(State(next: 100, lowest: 101)), out _));
        Assert.False(UsnJournalBuffer.TryParseState(StateBytes(State(id: 0)), out _));
    }

    [Fact]
    public void BatchCountsV2AndV3ReasonsAndExcludesRecordsBeyondUpperExclusive()
    {
        byte[] data = Batch(280, Record(100, 0x101), Record(150, 0x12000, 3), Record(250, 0x200));
        Assert.True(UsnJournalBuffer.TryParseBatch(data, 100, 200, out long next, out var counts));
        Assert.Equal(280, next);
        Assert.Equal(new VolumeUsnObservedCounts(2, 1, 0, 1, 1, 1), counts);
    }

    [Fact]
    public void BatchRejectsMalformedBoundsNonIncreasingCursorAndUnknownVersion()
    {
        var invalidName = Record(100, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(invalidName.AsSpan(58), 2);
        var invalidLength = Record(100, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(invalidLength, uint.MaxValue);
        foreach (var bytes in new[]
        {
            Batch(200, invalidName), Batch(200, invalidLength),
            Batch(200, Record(100, 1, 4)), Batch(200, Record(100, 1), Record(100, 1)),
            Batch(100, Record(100, 1)), Batch(99), new byte[7],
            Batch(200, Record(100, 1))[..^1]
        })
            Assert.False(UsnJournalBuffer.TryParseBatch(bytes, 100, 200, out _, out _));
    }

    [Fact]
    public void CaptureAndUnchangedOnlyReturnSessionCheckpointAndCursorObservation()
    {
        using var source = new Source();
        var captured = UsnObservationEngine.Run(source, Guid, null, default);
        Assert.Equal(VolumeUsnObservationStatus.Captured, captured.Status);
        Assert.NotNull(captured.Checkpoint);
        Assert.Null(captured.Counts);
        Assert.Equal("Local NTFS journal checkpoint", captured.Checkpoint!.ToString());
        var unchanged = UsnObservationEngine.Run(source, Guid, captured.Checkpoint, default);
        Assert.Equal(VolumeUsnObservationStatus.CursorUnchanged, unchanged.Status);
        Assert.Null(unchanged.Counts);
        Assert.Null(unchanged.Checkpoint);
        Assert.Equal(0, source.Reads);
    }

    [Fact]
    public void AdvancedIntervalStopsAtCapturedBoundaryAndReportsLaterAdvancement()
    {
        using var source = new Source
        {
            Initial = State(200), Final = State(400),
            Batches = [Batch(280, Record(100, 0x100), Record(180, 0x200), Record(250, 0x10))]
        };
        var result = UsnObservationEngine.Run(source, Guid, Checkpoint(), default);
        Assert.Equal(VolumeUsnObservationStatus.Advanced, result.Status);
        Assert.Equal(new VolumeUsnObservedCounts(2, 1, 1, 0, 0, 0), result.Counts);
        Assert.True(result.MoreRecentEventsPossible);
        Assert.Null(result.Checkpoint);
    }

    [Fact]
    public void AdvancedButNoReturnedRecordsNeverMeansUnchanged()
    {
        using var source = new Source { Initial = State(200), Final = State(200), Batches = [Batch(200)] };
        var result = UsnObservationEngine.Run(source, Guid, Checkpoint(), default);
        Assert.Equal(VolumeUsnObservationStatus.Advanced, result.Status);
        Assert.Equal(0, result.Counts!.Records);
    }

    [Fact]
    public void ResetWrapRemountAndReadErrorsDoNotProduceCounts()
    {
        foreach (var source in new[]
        {
            new Source { Initial = State(200, id: 32), Final = State(200) },
            new Source { Initial = State(200, first: 101), Final = State(200) },
            new Source { Initial = State(200, lowest: 101), Final = State(200) },
            new Source { Initial = State(99), Final = State(99) },
            new Source { Initial = State(200), Final = State(200, id: 32), Batches = [Batch(200, Record(100, 1))] },
            new Source { Initial = State(200), Final = State(200, first: 101), Batches = [Batch(200, Record(100, 1))] },
            new Source { Initial = State(200), Final = State(200), ChangeVolumeOn = 3, Batches = [Batch(200, Record(100, 1))] },
            new Source { Initial = State(200), Final = State(200), ReadStatus = UsnIoStatus.CheckpointInvalid },
            new Source { Serial = 99 }
        })
        {
            using (source)
            {
                var result = UsnObservationEngine.Run(source, Guid, Checkpoint(), default);
                Assert.Equal(VolumeUsnObservationStatus.CheckpointInvalid, result.Status);
                Assert.Null(result.Counts);
            }
        }
        using var denied = new Source { QueryStatus = UsnIoStatus.AccessDenied };
        Assert.Equal(VolumeUsnObservationStatus.AccessDenied, UsnObservationEngine.Run(denied, Guid, null, default).Status);
        using var unavailable = new Source { QueryStatus = UsnIoStatus.JournalUnavailable };
        Assert.Equal(VolumeUsnObservationStatus.JournalUnavailable, UsnObservationEngine.Run(unavailable, Guid, null, default).Status);
    }

    [Fact]
    public void LimitsUnsupportedRecordsStalledCursorAndCancellationFailClosed()
    {
        using var limited = new Source
        {
            Initial = State(1000), Final = State(1000),
            Batches = Enumerable.Range(100, UsnObservationEngine.MaximumBatches)
                .Select(i => Batch(i + 1, Record(i, 1))).ToArray()
        };
        var capped = UsnObservationEngine.Run(limited, Guid, Checkpoint(), default);
        Assert.Equal(VolumeUsnObservationStatus.AdvancedIncomplete, capped.Status);
        Assert.Null(capped.Counts);
        Assert.Equal(UsnObservationEngine.MaximumBatches, limited.Reads);
        foreach (var source in new[]
        {
            new Source { Initial = State(200), Final = State(200), Batches = [Batch(100)] },
            new Source { Initial = State(200), Final = State(200), Batches = [Batch(200, Record(100, 1, 4))] },
            new Source { Initial = State(200) with { MinVersion = 0, MaxVersion = 0 }, Final = State(200) },
            new Source { Initial = State(200) with { MaxVersion = 5 }, Final = State(200) }
        })
        {
            using (source)
            {
                var result = UsnObservationEngine.Run(source, Guid, Checkpoint(), default);
                Assert.Equal(VolumeUsnObservationStatus.AdvancedIncomplete, result.Status);
                Assert.Null(result.Counts);
            }
        }
        using var cts = new CancellationTokenSource();
        using var cancelled = new Source { Initial = State(200), Final = State(200),
            Batches = [Batch(200, Record(100, 1))], OnRead = cts.Cancel };
        Assert.Equal(VolumeUsnObservationStatus.Cancelled, UsnObservationEngine.Run(cancelled, Guid, Checkpoint(), cts.Token).Status);
    }

    [Fact]
    public async Task ServiceEntryPointRequiresConsentAndSelectedFixedNtfsAndNoRealVolumeOpen()
    {
        var blocked = new VolumeUsnObservationService(() => throw new InvalidOperationException("No lease"),
            (_, _) => throw new InvalidOperationException("No query"));
        Assert.Equal(VolumeUsnObservationStatus.ConsentRequired, (await blocked.CaptureAsync(Selected, @"X:\", false)).Status);
        Assert.Equal(VolumeUsnObservationStatus.Unsupported, (await blocked.CaptureAsync(
            Selected with { Kind = VolumeInventoryKind.Network }, @"X:\", true)).Status);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(VolumeUsnObservationStatus.Unsupported, (await blocked.CaptureAsync(Selected, @"X:\", true)).Status);
            return;
        }

        // Public entry point with synthetic source only. No native handle opened.
        var fake = new Source();
        var service = new VolumeUsnObservationService(() => new Lease(),
            (drive, guid) => { Assert.Equal(@"X:\", drive); Assert.Equal(Guid, guid); return new(VolumeUsnObservationStatus.Captured, fake); });
        var result = await service.CaptureAsync(Selected, @"X:\", true);
        Assert.Equal(VolumeUsnObservationStatus.Captured, result.Status);
        Assert.True(fake.Disposed);
        var checkedSource = new Source { Initial = State(200), Final = State(200), Batches = [Batch(200, Record(100, 1))] };
        var checkService = new VolumeUsnObservationService(() => new Lease(),
            (_, _) => new(VolumeUsnObservationStatus.Captured, checkedSource));
        var observed = await checkService.CheckAsync(Selected, @"X:\", result.Checkpoint!, true);
        Assert.Equal(VolumeUsnObservationStatus.Advanced, observed.Status);
        Assert.Equal(1, observed.Counts!.Records);
        Assert.True(checkedSource.Disposed);
        var busy = new VolumeUsnObservationService(() => null, (_, _) => throw new InvalidOperationException("No query"));
        Assert.Equal(VolumeUsnObservationStatus.Busy, (await busy.CaptureAsync(Selected, @"X:\", true)).Status);
        Assert.Equal(VolumeUsnObservationStatus.CheckpointInvalid, (await blocked.CheckAsync(
            Selected, @"X:\", new VolumeUsnCheckpoint(@"other", 17, 31, 100), true)).Status);
    }

    private sealed class Lease : IDisposable { public void Dispose() { } }
}
