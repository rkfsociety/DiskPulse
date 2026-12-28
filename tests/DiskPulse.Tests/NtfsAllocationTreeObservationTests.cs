using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Cleaner.Tests;

public sealed class NtfsAllocationTreeObservationTests
{
    private static WindowsNtfsDirectoryState DirectoryState(ulong id) => new(7, id, 0x10, 111, 222, 333);
    private static WindowsDirectoryMetadataObservation DirectoryEntry(string name, ulong id, uint flags = 0x10) =>
        new(name, id, flags, null, null, 111, 222, 333);
    private static WindowsDirectoryMetadataObservation FileEntry(string name, ulong id, long? allocated = 4096,
        long logical = 11, long? change = 333) =>
        new(name, id, 0x80, logical, allocated, 111, 222, change);

    private sealed class DirectorySource(ulong id, params WindowsDirectoryMetadataObservation[] entries)
        : IWindowsAllocationTreeDirectory
    {
        public WindowsNtfsDirectoryState State { get; init; } = DirectoryState(id);
        internal WindowsDirectoryLookupStatus ReadStatus { get; init; } = WindowsDirectoryLookupStatus.Observed;
        internal Dictionary<ulong, DirectorySource> Children { get; } = new();
        internal int SkippedUnsafe { get; init; }
        internal int? ExaminedOverride { get; init; }
        internal bool Changed { get; set; }
        internal Action? OnRead { get; init; }
        internal int Opens { get; private set; }
        internal bool Disposed { get; private set; }
        public bool StillVerified() => !Changed && !Disposed;
        public WindowsAllocationDirectoryRead Read(int remainingRecords, TimeSpan remainingDuration, CancellationToken token)
        {
            OnRead?.Invoke();
            if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
            return new(ReadStatus, ReadStatus == WindowsDirectoryLookupStatus.Observed ? entries : null,
                ExaminedOverride ?? entries.Length + SkippedUnsafe, SkippedUnsafe);
        }
        public IWindowsAllocationTreeDirectory? OpenObservedChild(WindowsDirectoryMetadataObservation entry, CancellationToken token)
        {
            Opens++;
            Assert.Contains(entry, entries);
            return Children.GetValueOrDefault(entry.FileId);
        }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void DeduplicatesMatchingIdentityAcrossDifferentDirectories()
    {
        var root = new DirectorySource(42, FileEntry("root-file", 100), DirectoryEntry("nested", 200));
        var child = new DirectorySource(200, FileEntry("alias", 100), FileEntry("different", 101, 8192));
        root.Children.Add(200, child);
        var result = WindowsAllocationTreeObservation.Read(root, default);
        Assert.Equal(VolumeNtfsTreeAllocationStatus.Observed, result.Status);
        Assert.Equal(3, result.FileEntries);
        Assert.Equal(2, result.ObservedUniqueFiles);
        Assert.Equal(2, result.KnownAllocationFiles);
        Assert.Equal(1, result.RepeatedFileIdentityEntries);
        Assert.Equal(2, result.DirectoriesObserved);
        Assert.Equal<long?>(12_288, result.KnownReportedAllocationBytes);
        Assert.Equal<long?>(12_288, result.CompleteObservedRegularFileAllocationBytes);
        Assert.True(child.Disposed);
        Assert.False(root.Disposed);
    }

    [Fact]
    public void ConflictingHardlinkMetadataUnknownAndUnsafeBranchesNeverBecomeExact()
    {
        var root = new DirectorySource(42, FileEntry("root-file", 100), FileEntry("only-known", 110),
            DirectoryEntry("nested", 200), DirectoryEntry("unsafe", 201, 0x410),
            DirectoryEntry("missing", 202)) { SkippedUnsafe = 1 };
        var child = new DirectorySource(200, FileEntry("alias-conflict", 100, 8192),
            FileEntry("unknown-allocation", 102, null), FileEntry("unknown-version", 103, 4096, change: null));
        root.Children.Add(200, child);
        var result = WindowsAllocationTreeObservation.Read(root, default);
        Assert.Equal(VolumeNtfsTreeAllocationStatus.Partial, result.Status);
        Assert.Equal(1, result.IdentityConflicts);
        Assert.Equal(3, result.UnknownAllocationFiles);
        Assert.Equal(1, result.KnownAllocationFiles);
        Assert.Equal(2, result.SkippedDirectories);
        Assert.Equal(1, result.SkippedUnsafeEntries);
        Assert.Equal(2, root.Opens); // unsafe candidate is never opened
        Assert.Equal<long?>(4096, result.KnownReportedAllocationBytes);
        Assert.Null(result.CompleteObservedRegularFileAllocationBytes);
    }

    [Fact]
    public void RepeatedDirectoryIdWrongVolumeOrObjectAndChangedParentFailClosed()
    {
        var root = new DirectorySource(42, DirectoryEntry("same-as-root", 42),
            DirectoryEntry("wrong-child", 202), DirectoryEntry("wrong-volume", 203));
        var wrongChild = new DirectorySource(999);
        var wrongVolume = new DirectorySource(203) { State = DirectoryState(203) with { VolumeSerial = 9 } };
        root.Children.Add(202, wrongChild);
        root.Children.Add(203, wrongVolume);
        var result = WindowsAllocationTreeObservation.Read(root, default);
        Assert.Equal(VolumeNtfsTreeAllocationStatus.Partial, result.Status);
        Assert.Equal(3, result.SkippedDirectories);
        Assert.True(wrongChild.Disposed);
        Assert.True(wrongVolume.Disposed);
        Assert.Null(result.KnownReportedAllocationBytes);
        var changed = new DirectorySource(42, FileEntry("known", 100), DirectoryEntry("child", 201));
        var child = new DirectorySource(201) { OnRead = () => changed.Changed = true };
        changed.Children.Add(201, child);
        var aborted = WindowsAllocationTreeObservation.Read(changed, default);
        Assert.Equal(VolumeNtfsTreeAllocationStatus.Changed, aborted.Status);
        Assert.Null(aborted.KnownReportedAllocationBytes);
        Assert.True(child.Disposed);
    }

    [Fact]
    public void LimitAndCancellationDoNotContinueIntoUnobservedTree()
    {
        var root = new DirectorySource(42, FileEntry("known", 100), DirectoryEntry("nested", 200))
            { ExaminedOverride = WindowsAllocationTreeObservation.MaximumRecords };
        var partial = WindowsAllocationTreeObservation.Read(root, default);
        Assert.Equal(VolumeNtfsTreeAllocationStatus.Partial, partial.Status);
        Assert.True(partial.LimitReached);
        Assert.Equal(1, partial.SkippedDirectories);
        Assert.Equal(0, root.Opens);
        Assert.Null(partial.CompleteObservedRegularFileAllocationBytes);
        using var cts = new CancellationTokenSource();
        root = new DirectorySource(42, DirectoryEntry("nested", 200));
        var child = new DirectorySource(200) { OnRead = cts.Cancel };
        root.Children.Add(200, child);
        var cancelled = WindowsAllocationTreeObservation.Read(root, cts.Token);
        Assert.Equal(VolumeNtfsTreeAllocationStatus.Cancelled, cancelled.Status);
        Assert.Null(cancelled.KnownReportedAllocationBytes);
        Assert.True(child.Disposed);
    }

    private static byte[] Record(string name, ulong id, uint attributes = 0x80)
    {
        byte[] chars = Encoding.Unicode.GetBytes(name);
        var data = new byte[WindowsDirectoryMetadataParser.FileNameOffset + chars.Length];
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(8), 111);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(24), 222);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(32), 333);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(40), 11);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(48), 4096);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(56), attributes);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(60), (uint)chars.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(96), id);
        chars.CopyTo(data, WindowsDirectoryMetadataParser.FileNameOffset);
        return data;
    }

    private sealed class BatchSource(params byte[][] batches) : IWindowsDirectoryBatchSource
    {
        private int _calls;
        public bool TryReadState(out WindowsNtfsDirectoryState state) { state = DirectoryState(42); return true; }
        public WindowsDirectoryBatchReadStatus ReadBatch(bool restart, byte[] zeroedBuffer)
        {
            Assert.True(zeroedBuffer.All(b => b == 0));
            Assert.Equal(_calls == 0, restart);
            int i = _calls++;
            if (i >= batches.Length) return WindowsDirectoryBatchReadStatus.End;
            batches[i].CopyTo(zeroedBuffer, 0);
            return WindowsDirectoryBatchReadStatus.Data;
        }
    }

    [Fact]
    public void DirectoryEnumerationSkipsUnsafeWithoutMakingItOpenableAndRejectsDuplicateNames()
    {
        var result = WindowsAllocationDirectoryEnumeration.Read(new BatchSource(Record("one", 100),
            Record("unsafe", 200, 0x410), Record("nested", 201, 0x10)),
            DirectoryState(42), 100, TimeSpan.FromSeconds(5), default);
        Assert.Equal(WindowsDirectoryLookupStatus.Observed, result.Status);
        Assert.Equal(1, result.SkippedUnsafe);
        Assert.Equal(3, result.Examined);
        Assert.Equal(2, result.Entries!.Count);
        var duplicate = WindowsAllocationDirectoryEnumeration.Read(new BatchSource(Record("one", 100), Record("ONE", 101)),
            DirectoryState(42), 100, TimeSpan.FromSeconds(5), default);
        Assert.Equal(WindowsDirectoryLookupStatus.UnsafeOrAmbiguous, duplicate.Status);
        Assert.Null(duplicate.Entries);
        var capped = WindowsAllocationDirectoryEnumeration.Read(new BatchSource(Record("one", 100), Record("two", 101)),
            DirectoryState(42), 1, TimeSpan.FromSeconds(5), default);
        Assert.Equal(WindowsDirectoryLookupStatus.LimitReached, capped.Status);
        Assert.Null(capped.Entries);
    }

    [Fact]
    public void NativeNameCheckRequiresExactDirectComponent()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(WindowsNtfsDirectoryMetadataReader.IsObservedDirectChildName(@"X:\parent", @"X:\parent\child", "child"));
        Assert.False(WindowsNtfsDirectoryMetadataReader.IsObservedDirectChildName(@"X:\parent", @"X:\parent\other\child", "child"));
        Assert.False(WindowsNtfsDirectoryMetadataReader.IsObservedDirectChildName(@"X:\parent", @"X:\other\child", "child"));
        Assert.False(WindowsNtfsDirectoryMetadataReader.IsObservedDirectChildName(@"X:\parent", @"X:\parent\CHILD", "child"));
        Assert.False(WindowsNtfsDirectoryMetadataReader.IsObservedDirectChildName(@"X:\parent", @"X:\parent\..", ".."));
    }

    [Fact]
    public async Task WindowsNativeSyntheticTreeThroughService_DedupAcrossOpenedDirectories()
    {
        if (!OperatingSystem.IsWindows()) return;
        string created = Path.Combine(Path.GetTempPath(), "DiskPulse-tree-allocation-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(created);
        try
        {
            string nested = Directory.CreateDirectory(Path.Combine(created, "nested")).FullName;
            string original = Path.Combine(created, "original");
            File.WriteAllBytes(original, new byte[10_003]);
            Assert.True(CreateHardLinkW(Path.Combine(nested, "alias"), original, IntPtr.Zero));
            File.WriteAllBytes(Path.Combine(nested, "other"), new byte[8_201]);
            string drive = Path.GetPathRoot(created)!;
            var volume = new StringBuilder(64);
            Assert.True(GetVolumeNameForVolumeMountPointW(drive, volume, (uint)volume.Capacity));
            var selected = new VolumeInventoryEntry(volume.ToString(), [drive], null, "NTFS",
                VolumeInventoryKind.Fixed, VolumeInventoryAvailability.Available, 10_000, 5_000, 5_000, null);
            // Подмена только root acquisition: используется каталог фикстуры,
            // а не корень хост-тома. Дальше реальные restricted ACL, PHCM,
            // OpenFileById, normalized name relation, native enumeration и dedup.
            var service = new VolumeNtfsTreeAllocationService(() => new Lease(), (_, _, token) =>
            {
                var denied = new VolumeNtfsTreeAllocationResult(VolumeNtfsTreeAllocationStatus.Unavailable);
                return WindowsMetadataAclScope.Run(() => WindowsPlaceholderExposure.Run(() =>
                {
                    Assert.True(WindowsMetadataAclScope.CurrentTokenExcludesBackupRestore());
                    using var dir = CreateFileW(created, 0x81u,
                        FileShare.Read | FileShare.Write | FileShare.Delete, IntPtr.Zero,
                        3u, 0x02000000u | 0x00200000u | 0x00100000u, IntPtr.Zero);
                    Assert.False(dir.IsInvalid);
                    Assert.True(WindowsNtfsDirectoryMetadataReader.TryReadVerifiedTreeState(dir, volume.ToString(), out var state));
                    using var root = new WindowsNativeAllocationTreeDirectory(dir, volume.ToString(), state, ownsHandle: false);
                    var read = root.Read(1000, TimeSpan.FromSeconds(5), token);
                    var observed = Assert.Single(read.Entries!.Where(x => x.IsDirectory));
                    // Даже точно совпавшие поля не дают чужому объекту права
                    // на открытие: требуется ссылка на актуальную запись.
                    var copied = new WindowsDirectoryMetadataObservation(observed.Name, observed.FileId, observed.Attributes,
                        observed.LogicalBytes, observed.ReportedAllocationBytes, observed.CreationTime, observed.LastWriteTime, observed.ChangeTime);
                    Assert.Null(root.OpenObservedChild(copied, token));
                    DiagnoseSyntheticChild(dir, volume.ToString(), state, observed);
                    return WindowsAllocationTreeObservation.Read(root, token);
                }, denied), denied);
            });
            Assert.Equal(VolumeNtfsTreeAllocationStatus.ConsentRequired, (await service.ObserveAsync(selected, drive, false)).Status);
            var result = await service.ObserveAsync(selected, drive, true);
            Assert.True(result.Status == VolumeNtfsTreeAllocationStatus.Observed,
                $"Synthetic tree outcome={result.Status}; files={result.FileEntries}; dirs={result.DirectoriesObserved}; " +
                $"skippedDirs={result.SkippedDirectories}; unsafe={result.SkippedUnsafeEntries}; known={result.KnownAllocationFiles}; " +
                $"unknown={result.UnknownAllocationFiles}; conflicts={result.IdentityConflicts}; repeats={result.RepeatedFileIdentityEntries}; limit={result.LimitReached}");
            Assert.Equal(2, result.DirectoriesObserved);
            Assert.Equal(3, result.FileEntries);
            Assert.Equal(2, result.ObservedUniqueFiles);
            Assert.Equal(1, result.RepeatedFileIdentityEntries);
            Assert.Equal(2, result.KnownAllocationFiles);
            Assert.True(result.KnownReportedAllocationBytes >= 18_204L);
            Assert.Equal(result.KnownReportedAllocationBytes, result.CompleteObservedRegularFileAllocationBytes);
        }
        finally { Directory.Delete(created, recursive: true); }
    }

    // Только диагностические запросы на каталоге созданной выше фикстуры.
    // Повторяем ровно READ_ATTRIBUTES-only open; не повышаем доступ до
    // FILE_LIST_DIRECTORY, не открываем содержимое и не печатаем пути/ID.
    private static void DiagnoseSyntheticChild(SafeFileHandle parent, string guid, WindowsNtfsDirectoryState expected,
        WindowsDirectoryMetadataObservation observed)
    {
        Assert.True(WindowsAllocationTreeObservation.IsSafeOrdinaryDirectory(observed),
            "Synthetic child not eligible by observed metadata");
        var descriptor = new TestFileIdDescriptor { Size = 24, Type = 0, Id = observed.FileId };
        using var child = OpenFileById(parent, ref descriptor, 0x80u,
            FileShare.Read | FileShare.Write | FileShare.Delete, IntPtr.Zero,
            0x02000000u | 0x00200000u | 0x00100000u);
        int openError = Marshal.GetLastWin32Error();
        Assert.True(!child.IsInvalid, $"Synthetic OpenFileById READ_ATTRIBUTES failed: Win32={openError}");
        var parentName = new StringBuilder(8192);
        var childName = new StringBuilder(8192);
        uint parentLen = GetFinalPathNameByHandleW(parent, parentName, (uint)parentName.Capacity, 1);
        int parentNameError = Marshal.GetLastWin32Error();
        uint childLen = GetFinalPathNameByHandleW(child, childName, (uint)childName.Capacity, 1);
        int childNameError = Marshal.GetLastWin32Error();
        Assert.True(parentLen > 0 && parentLen < parentName.Capacity,
            $"Synthetic parent normalized GUID name failed: Win32={parentNameError}");
        Assert.True(childLen > 0 && childLen < childName.Capacity,
            $"Synthetic child normalized GUID name failed: Win32={childNameError}");
        Assert.True(WindowsNtfsDirectoryMetadataReader.IsObservedDirectChildName(parentName.ToString(), childName.ToString(), observed.Name),
            "Synthetic normalized direct-child name verification failed");
        Assert.True(WindowsNtfsDirectoryMetadataReader.TryReadVerifiedTreeState(child, guid, out var actual),
            "Synthetic child verified directory state query failed");
        Assert.True(WindowsAllocationTreeObservation.MatchesDirectory(actual, expected, observed),
            $"Synthetic child state mismatches: volume={actual.VolumeSerial == expected.VolumeSerial}; " +
            $"id={actual.FileId == observed.FileId}; attributes={actual.Attributes == observed.Attributes}; " +
            $"creation={actual.CreationTime == observed.CreationTime}; lastWrite={actual.LastWriteTime == observed.LastWriteTime}; " +
            $"change={actual.ChangeTime == observed.ChangeTime}");
        Assert.True(WindowsNtfsDirectoryMetadataReader.TryReadVerifiedTreeState(parent, guid, out var current) && current == expected,
            "Synthetic parent state changed after metadata-only child open");

        // FILE_ID_BOTH_DIR_INFO ABI probe: capture Win32 code immediately.
        // Querying this known synthetic directory never reads file data.
        byte[] zero = new byte[WindowsDirectoryMetadataParser.MaximumBufferBytes];
        IntPtr memory = Marshal.AllocHGlobal(zero.Length);
        try
        {
            Marshal.Copy(zero, 0, memory, zero.Length);
            bool ok = GetFileInformationByHandleEx(child, 11, memory, (uint)zero.Length);
            int error = Marshal.GetLastWin32Error();
            Assert.True(ok, $"Synthetic directory enumeration on READ_ATTRIBUTES-only handle failed: Win32={error}");
        }
        finally
        {
            Marshal.Copy(zero, 0, memory, zero.Length);
            Marshal.FreeHGlobal(memory);
        }

        var read = WindowsNtfsDirectoryMetadataReader.ReadTreeChildren(child, guid, actual, 1000,
            TimeSpan.FromSeconds(5), default);
        Assert.True(read.Status == WindowsDirectoryLookupStatus.Observed,
            $"Synthetic child bounded read status={read.Status}, examined={read.Examined}, unsafe={read.SkippedUnsafe}");
        Assert.Equal(2, read.Entries!.Count);
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct TestFileIdDescriptor
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(4)] public int Type;
        [FieldOffset(8)] public ulong Id;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(SafeFileHandle volumeHint, ref TestFileIdDescriptor descriptor,
        uint access, FileShare share, IntPtr security, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint pathLength, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, IntPtr buffer, uint size);

    private sealed class Lease : IDisposable { public void Dispose() { } }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder guid, uint size);
}
