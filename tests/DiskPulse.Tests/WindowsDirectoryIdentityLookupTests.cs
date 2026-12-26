using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Cleaner.Tests;

public sealed class WindowsDirectoryIdentityLookupTests
{
    private static readonly WindowsNtfsDirectoryState Parent = new(7, 42, 0x10, 100, 200, 300);

    private static byte[] Record(string name, ulong id = 100, uint attr = 0x80, long length = 11)
    {
        byte[] chars = Encoding.Unicode.GetBytes(name);
        byte[] result = new byte[WindowsDirectoryMetadataParser.FileNameOffset + chars.Length];
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(8), 111);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(24), 222);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(32), 333);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(40), length);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(48), 4096);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(56), attr);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(60), (uint)chars.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(96), id);
        chars.CopyTo(result, WindowsDirectoryMetadataParser.FileNameOffset);
        return result;
    }

    private sealed class Source : IWindowsDirectoryBatchSource
    {
        private readonly byte[][] batches;
        internal Source(params byte[][] batches) => this.batches = batches;
        internal int Calls { get; private set; }
        internal int States { get; private set; }
        internal int ChangeOnState { get; init; }
        internal int FailOnBatch { get; init; } = -1;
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
            if (call == FailOnBatch) return WindowsDirectoryBatchReadStatus.Unavailable;
            if (call >= batches.Length) return WindowsDirectoryBatchReadStatus.End;
            batches[call].CopyTo(zeroedBuffer, 0);
            return WindowsDirectoryBatchReadStatus.Data;
        }
    }

    private static WindowsDirectoryLookupResult Find(Source source, string name = "target", long length = 11,
        CancellationToken token = default) =>
        WindowsDirectoryIdentityLookup.FindExactChild(source, Parent, name, false, length, token);

    [Fact]
    public void ExactNameObservedOnlyAfterWholeDirectoryAndStableParent()
    {
        var source = new Source(Record("ignored"), Record("target"), Record("later"));
        var result = Find(source);
        Assert.Equal(WindowsDirectoryLookupStatus.Observed, result.Status);
        Assert.Equal(4, source.Calls); // includes end of enumeration
        Assert.Equal(5, source.States);
        var item = Assert.IsType<WindowsDirectoryMetadataObservation>(result.Observation);
        Assert.Equal("target", item.Name);
        Assert.Equal<ulong>(100, item.FileId);
        Assert.Equal<long?>(11, item.LogicalBytes);
        Assert.Equal<long?>(111, item.CreationTime);
        Assert.Equal<long?>(222, item.LastWriteTime);
        Assert.Equal<long?>(333, item.ChangeTime);
        Assert.Equal("Local directory metadata observation", item.ToString());
    }

    [Theory]
    [InlineData("Target")]
    [InlineData("target")]
    public void CaseCollisionOrRepeatedRecordAcrossBatchesIsAmbiguous(string repeated)
    {
        var result = Find(new Source(Record("target"), Record(repeated, id: 101)));
        Assert.Equal(WindowsDirectoryLookupStatus.UnsafeOrAmbiguous, result.Status);
        Assert.Null(result.Observation);
    }

    [Theory]
    [InlineData(0x410u)]
    [InlineData(0x1000u)]
    [InlineData(0x400000u)]
    [InlineData(0x100000u)]
    public void UnsafeEntryDoesNotPermitLookup(uint flags)
    {
        var result = Find(new Source(Record("target"), Record("unsafe", attr: flags)));
        Assert.Equal(WindowsDirectoryLookupStatus.UnsafeOrAmbiguous, result.Status);
        Assert.Null(result.Observation);
    }

    [Fact]
    public void MissingMalformedOrIncompleteEnumerationDoesNotPublishObservedId()
    {
        Assert.Equal(WindowsDirectoryLookupStatus.NotObserved, Find(new Source(Record("other"))).Status);
        Assert.Equal(WindowsDirectoryLookupStatus.MetadataMismatch, Find(new Source(Record("target", length: 10))).Status);
        Assert.Equal(WindowsDirectoryLookupStatus.InvalidSelection, Find(new Source(), "..").Status);
        Assert.Equal(WindowsDirectoryLookupStatus.InvalidSelection, Find(new Source(), @"a\b").Status);
        var malformed = Find(new Source(Record("target"), new byte[104]));
        Assert.Equal(WindowsDirectoryLookupStatus.Malformed, malformed.Status);
        Assert.Null(malformed.Observation);
        var failed = Find(new Source(Record("target")) { FailOnBatch = 1 });
        Assert.Equal(WindowsDirectoryLookupStatus.Unavailable, failed.Status);
        Assert.Null(failed.Observation);
    }

    [Fact]
    public void ParentChangeAfterEndOrCancellationDeniesPreviouslyObservedId()
    {
        var changed = Find(new Source(Record("target")) { ChangeOnState = 3 });
        Assert.Equal(WindowsDirectoryLookupStatus.ParentChanged, changed.Status);
        Assert.Null(changed.Observation);
        using var cts = new CancellationTokenSource();
        var cancelled = Find(new Source(Record("target")) { OnBatch = cts.Cancel }, token: cts.Token);
        Assert.Equal(WindowsDirectoryLookupStatus.Cancelled, cancelled.Status);
        Assert.Null(cancelled.Observation);
    }

    [Fact]
    public void MaximumBatchesCannotReturnIncompleteResult()
    {
        var batches = Enumerable.Range(0, WindowsDirectoryIdentityLookup.MaximumBatches + 1)
            .Select(i => Record(i == 0 ? "target" : $"other-{i}")).ToArray();
        var source = new Source(batches);
        var result = Find(source);
        Assert.Equal(WindowsDirectoryLookupStatus.LimitReached, result.Status);
        Assert.Null(result.Observation);
        Assert.Equal(WindowsDirectoryIdentityLookup.MaximumBatches + 1, source.Calls);
    }

    [Fact]
    public void WindowsFixture_QueriesOnlyGeneratedDirectoryHandle()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Реальная проверка ABI только на собственном синтетическом каталоге.
        // Не открываем содержимое файла, не обходим родительскую папку/том.
        string created = Path.Combine(Path.GetTempPath(), "DiskPulse-identity-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(created);
        try
        {
            File.WriteAllBytes(Path.Combine(created, "target"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(created, "other"), [4, 5]);
            var guid = new StringBuilder(64);
            Assert.True(GetVolumeNameForVolumeMountPointW(Path.GetPathRoot(created)!, guid, (uint)guid.Capacity));
            using var dir = CreateFileW(created, 0x81u, FileShare.Read, IntPtr.Zero,
                3u, 0x02000000u | 0x00200000u | 0x00100000u, IntPtr.Zero);
            Assert.False(dir.IsInvalid);
            Assert.True(WindowsNtfsDirectoryMetadataReader.TryReadVerifiedState(dir, guid.ToString(), out var parent));
            var observed = WindowsNtfsDirectoryMetadataReader.FindExactChild(dir, guid.ToString(),
                parent, "target", false, 3, explicitConsent: true);
            Assert.Equal(WindowsDirectoryLookupStatus.Observed, observed.Status);
            var entry = Assert.IsType<WindowsDirectoryMetadataObservation>(observed.Observation);
            Assert.Equal<long?>(3, entry.LogicalBytes);
            Assert.NotEqual<ulong>(0, entry.FileId);
            Assert.Equal(WindowsDirectoryLookupStatus.ConsentRequired,
                WindowsNtfsDirectoryMetadataReader.FindExactChild(dir, guid.ToString(), parent, "target", false, 3, explicitConsent: false).Status);
            Assert.Equal(WindowsDirectoryLookupStatus.NotObserved,
                WindowsNtfsDirectoryMetadataReader.FindExactChild(dir, guid.ToString(), parent, "missing", false, 3, explicitConsent: true).Status);
        }
        finally { Directory.Delete(created, recursive: true); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder guid, uint size);
}
