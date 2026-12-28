using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Cleaner.Tests;

public sealed class WindowsDirectoryAllocationObservationTests
{
    private static readonly WindowsNtfsDirectoryState Parent = new(7, 42, 0x10, 100, 200, 300);

    private static byte[] Record(string name, ulong id = 100, long logical = 11, long allocation = 4096,
        uint attributes = 0x80, long changed = 333)
    {
        byte[] chars = Encoding.Unicode.GetBytes(name);
        var data = new byte[WindowsDirectoryMetadataParser.FileNameOffset + chars.Length];
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(8), 111);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(24), 222);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(32), changed);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(40), logical);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(48), allocation);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(56), attributes);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(60), (uint)chars.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(96), id);
        chars.CopyTo(data, WindowsDirectoryMetadataParser.FileNameOffset);
        return data;
    }

    private sealed class Source(params byte[][] batches) : IWindowsDirectoryBatchSource
    {
        internal int Calls { get; private set; }
        internal int States { get; private set; }
        internal int ChangeOnState { get; init; }
        internal int ErrorOnBatch { get; init; } = -1;
        internal Action? OnBatch { get; init; }
        public bool TryReadState(out WindowsNtfsDirectoryState state)
        {
            state = ++States == ChangeOnState ? Parent with { ChangeTime = 500 } : Parent;
            return true;
        }

        public WindowsDirectoryBatchReadStatus ReadBatch(bool restart, byte[] zeroedBuffer)
        {
            Assert.Equal(Calls == 0, restart);
            Assert.True(zeroedBuffer.All(b => b == 0));
            int call = Calls++;
            OnBatch?.Invoke();
            if (call == ErrorOnBatch) return WindowsDirectoryBatchReadStatus.Unavailable;
            if (call >= batches.Length) return WindowsDirectoryBatchReadStatus.End;
            batches[call].CopyTo(zeroedBuffer, 0);
            return WindowsDirectoryBatchReadStatus.Data;
        }
    }

    private static WindowsDirectoryAllocationResult Read(Source source, CancellationToken token = default)
        => WindowsDirectoryAllocationObservation.Read(source, Parent, token);

    [Fact]
    public void RepeatedObservedIdentityCountedOnceButDifferentFilesCountedSeparately()
    {
        var result = Read(new Source(Record("one"), Record("alias"), Record("other", id: 101),
            Record("child-directory", id: 102, attributes: 0x10)));
        Assert.Equal(WindowsDirectoryLookupStatus.Observed, result.Status);
        var data = Assert.IsType<WindowsDirectoryAllocationSummary>(result.Summary);
        Assert.Equal(3, data.OrdinaryFileEntries);
        Assert.Equal(2, data.ObservedUniqueFiles);
        Assert.Equal(1, data.RepeatedFileIdentityEntries);
        Assert.Equal(2, data.KnownAllocationFiles);
        Assert.Equal(1, data.ObservedDirectoryEntries);
        Assert.Equal(0, data.UnknownAllocationFiles);
        Assert.Equal(8192L, data.KnownReportedAllocationBytes);
        Assert.Equal<long?>(8192L, data.CompleteObservedDirectoryFileAllocationBytes);
    }

    [Fact]
    public void UnknownAndUnsafeDoNotBecomeZeroOrCompleteTotal()
    {
        var result = Read(new Source(Record("plain"), Record("sparse", id: 101, attributes: 0x200),
            Record("no-version", id: 102, changed: 0),
            Record("offline", id: 103, attributes: 0x1000),
            Record("empty", id: 104, logical: 0, allocation: 0)));
        var data = Assert.IsType<WindowsDirectoryAllocationSummary>(result.Summary);
        Assert.Equal(4, data.OrdinaryFileEntries);
        Assert.Equal(2, data.KnownAllocationFiles);
        Assert.Equal(2, data.UnknownAllocationFiles);
        Assert.Equal(1, data.SkippedUnsafeEntries);
        Assert.Equal(4096L, data.KnownReportedAllocationBytes);
        Assert.Null(data.CompleteObservedDirectoryFileAllocationBytes);
    }

    [Fact]
    public void EmptyObservedDirectoryIsDistinguishedFromUnknown()
    {
        var result = Read(new Source());
        var data = Assert.IsType<WindowsDirectoryAllocationSummary>(result.Summary);
        Assert.Equal(0, data.ObservedUniqueFiles);
        Assert.Equal<long?>(0, data.CompleteObservedDirectoryFileAllocationBytes);
    }

    [Fact]
    public void IdentityConflictsAndRepeatedNamesDoNotPublishSubtotal()
    {
        foreach (var conflicting in new[]
        {
            Record("alias", changed: 999),
            Record("alias", logical: 12),
            Record("alias", allocation: 8192),
            Record("alias", changed: 0),
            Record("alias", attributes: 0x10),
        })
        {
            var result = Read(new Source(Record("original"), conflicting));
            Assert.Equal(WindowsDirectoryLookupStatus.MetadataMismatch, result.Status);
            Assert.Null(result.Summary);
        }
        foreach (string repeated in new[]{"original", "ORIGINAL"})
        {
            var result = Read(new Source(Record("original"), Record(repeated, id: 101)));
            Assert.Equal(WindowsDirectoryLookupStatus.UnsafeOrAmbiguous, result.Status);
            Assert.Null(result.Summary);
        }
        var parent = Read(new Source(Record("fake-child", id: Parent.FileId)));
        Assert.Equal(WindowsDirectoryLookupStatus.MetadataMismatch, parent.Status);
        Assert.Null(parent.Summary);
    }

    [Fact]
    public void PartialChangedMalformedOverflowAndCancelledEnumerationReturnNoData()
    {
        var cases = new[]
        {
            (new Source(Record("one")) { ErrorOnBatch = 1 }, WindowsDirectoryLookupStatus.Unavailable),
            (new Source(Record("one")) { ChangeOnState = 3 }, WindowsDirectoryLookupStatus.ParentChanged),
            (new Source(Record("one"), new byte[104]), WindowsDirectoryLookupStatus.Malformed),
            (new Source(Record("big", allocation: long.MaxValue), Record("another", id: 101)), WindowsDirectoryLookupStatus.LimitReached),
            (new Source(Enumerable.Range(0, WindowsDirectoryIdentityLookup.MaximumBatches + 1)
                .Select(i => Record("file-" + i, (ulong)(1000 + i))).ToArray()), WindowsDirectoryLookupStatus.LimitReached)
        };
        foreach (var (source, status) in cases)
        {
            var result = Read(source);
            Assert.Equal(status, result.Status);
            Assert.Null(result.Summary);
        }
        using var cts = new CancellationTokenSource();
        var cancelled = Read(new Source(Record("one")) { OnBatch = cts.Cancel }, cts.Token);
        Assert.Equal(WindowsDirectoryLookupStatus.Cancelled, cancelled.Status);
        Assert.Null(cancelled.Summary);
    }

    [Fact]
    public void WindowsFixture_ObservesNativeDirectoryHardLinkIdentityWithoutOpeningFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Изолированные файлы созданы самим тестом. Native reader получает только
        // удерживаемый каталог, не открывает дочерние файлы/том и не читает данные.
        string created = Path.Combine(Path.GetTempPath(), "DiskPulse-allocation-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(created);
        try
        {
            string original = Path.Combine(created, "original");
            File.WriteAllBytes(original, new byte[10_003]);
            Assert.True(CreateHardLinkW(Path.Combine(created, "alias"), original, IntPtr.Zero));
            File.WriteAllBytes(Path.Combine(created, "other"), new byte[8_201]);
            var guid = new StringBuilder(64);
            Assert.True(GetVolumeNameForVolumeMountPointW(Path.GetPathRoot(created)!, guid, (uint)guid.Capacity));
            using var dir = CreateFileW(created, 0x81u, FileShare.Read, IntPtr.Zero,
                3u, 0x02000000u | 0x00200000u | 0x00100000u, IntPtr.Zero);
            Assert.False(dir.IsInvalid);
            Assert.True(WindowsNtfsDirectoryMetadataReader.TryReadVerifiedState(dir, guid.ToString(), out var parent));
            var first = WindowsNtfsDirectoryMetadataReader.FindExactChild(dir, guid.ToString(), parent,
                "original", false, 10_003, explicitConsent: true);
            var second = WindowsNtfsDirectoryMetadataReader.FindExactChild(dir, guid.ToString(), parent,
                "alias", false, 10_003, explicitConsent: true);
            var other = WindowsNtfsDirectoryMetadataReader.FindExactChild(dir, guid.ToString(), parent,
                "other", false, 8_201, explicitConsent: true);
            var firstEntry = Assert.IsType<WindowsDirectoryMetadataObservation>(first.Observation);
            var secondEntry = Assert.IsType<WindowsDirectoryMetadataObservation>(second.Observation);
            var otherEntry = Assert.IsType<WindowsDirectoryMetadataObservation>(other.Observation);
            Assert.Equal(firstEntry.FileId, secondEntry.FileId);
            Assert.NotEqual(firstEntry.FileId, otherEntry.FileId);
            Assert.NotNull(firstEntry.ReportedAllocationBytes);
            Assert.NotNull(otherEntry.ReportedAllocationBytes);
            var result = WindowsNtfsDirectoryMetadataReader.ObserveFileAllocation(dir, guid.ToString(), parent,
                explicitConsent: true);
            Assert.Equal(WindowsDirectoryLookupStatus.Observed, result.Status);
            var data = Assert.IsType<WindowsDirectoryAllocationSummary>(result.Summary);
            Assert.Equal(3, data.OrdinaryFileEntries);
            Assert.Equal(2, data.KnownAllocationFiles);
            Assert.Equal(1, data.RepeatedFileIdentityEntries);
            Assert.Equal(firstEntry.ReportedAllocationBytes.Value + otherEntry.ReportedAllocationBytes.Value,
                data.KnownReportedAllocationBytes);
            var refused = WindowsNtfsDirectoryMetadataReader.ObserveFileAllocation(dir, guid.ToString(), parent,
                explicitConsent: false);
            Assert.Equal(WindowsDirectoryLookupStatus.ConsentRequired, refused.Status);
            Assert.Null(refused.Summary);
        }
        finally { Directory.Delete(created, recursive: true); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr security);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder guid, uint size);
}
