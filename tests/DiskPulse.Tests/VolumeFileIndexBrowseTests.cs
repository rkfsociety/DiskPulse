using Xunit;

namespace Cleaner.Tests;

public sealed class VolumeFileIndexBrowseTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "DiskPulse-browse-" + Guid.NewGuid().ToString("N"));
    private const string Mount = @"C:\";
    private const string VolumeA = @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\";
    private const string VolumeB = @"\\?\Volume{12345678-9abc-def0-1234-56789abcdef0}\";
    private VolumeFileIndexService Service => VolumeFileIndexService.FromDataDirectory(_directory);
    private string Primary => Path.Combine(_directory, "volume-file-index.v1");

    public VolumeFileIndexBrowseTests() => Directory.CreateDirectory(_directory);

    private static VolumeInventoryEntry Entry(string id = VolumeA) =>
        new(id, [Mount], "Volume", "NTFS", VolumeInventoryKind.Fixed,
            VolumeInventoryAvailability.Available, 1000, 500, 500, null);
    private static VolumeInventorySnapshot Inventory(CancellationToken _) =>
        new(DateTimeOffset.Now, [Entry()], true);
    private static VolumeTraversalEntry FileRow(string path, long length) =>
        new(path, VolumeTraversalEntryKind.File, length, null, null, null, DateTimeOffset.UtcNow);
    private static VolumeTraversalEntry Dir(string path) =>
        new(path, VolumeTraversalEntryKind.Directory, null, null, null, null, DateTimeOffset.UtcNow);

    private Task<VolumeFileIndexWriteResult> Save(VolumeTraversalEntry[] rows,
        VolumeTraversalEndReason reason = VolumeTraversalEndReason.Exhausted) =>
        Service.SaveAsync(Entry(), Mount, Inventory, async (consume, token) =>
        {
            long files = 0, directories = 1, total = 0;
            bool overflow = false;
            foreach (var row in rows)
            {
                if (row.Kind == VolumeTraversalEntryKind.Directory) directories++;
                else
                {
                    files++;
                    long length = row.LogicalBytes!.Value;
                    if (length > long.MaxValue - total) { total = long.MaxValue; overflow = true; }
                    else total += length;
                }
                await consume(row, token);
            }
            return new VolumeTraversalSummary(reason, rows.LongLength, files, directories, total,
                0, 0, 0, 0, overflow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        });

    private Task<VolumeFileIndexBrowseResult> Browse(string folder, int page = 100, long offset = 0) =>
        Service.BrowsePageAsync(Entry(), Mount, Inventory, folder, page, offset);

    [Fact]
    public async Task RootAndFolderReturnOnlyImmediateChildrenPreservingCanonicalSpelling()
    {
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, (await Save([
            Dir("Folder"), FileRow("Folder/one.txt", 10), Dir("Folder/Sub"),
            FileRow("Folder/Sub/deep.bin", 99), Dir("Folderish"),
            FileRow("Folderish/not-ours.bin", 80), FileRow("root.txt", 5)
        ])).Status);

        var root = await Browse("");
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, root.Status);
        Assert.Equal("", root.CanonicalFolderPath);
        Assert.Equal(new[] { "Folder", "Folderish", "root.txt" }, root.Entries.Select(x => x.RelativePath));
        Assert.Equal(3L, root.TotalMatches);
        Assert.Equal<long?>(1L, root.DirectObservedFiles);
        Assert.Equal<long?>(2L, root.DirectObservedDirectories);
        Assert.Equal<long?>(5L, root.DirectObservedLogicalBytes);
        Assert.Equal<long?>(4L, root.RecursiveObservedFiles);
        Assert.Equal<long?>(3L, root.RecursiveObservedDirectories);
        Assert.Equal<long?>(194L, root.RecursiveObservedLogicalBytes);

        var first = await Browse("fOlDeR", 1, 0);
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, first.Status);
        Assert.Equal("Folder", first.CanonicalFolderPath);
        Assert.Equal("Folder/one.txt", Assert.Single(first.Entries).RelativePath);
        Assert.Equal(2L, first.TotalMatches);
        Assert.True(first.MoreMatches);
        Assert.Equal<long?>(10L, first.DirectObservedLogicalBytes);
        Assert.Equal<long?>(2L, first.RecursiveObservedFiles);
        Assert.Equal<long?>(1L, first.RecursiveObservedDirectories);
        Assert.Equal<long?>(109L, first.RecursiveObservedLogicalBytes);
        var next = await Browse("Folder", 1, 1);
        Assert.Equal("Folder/Sub", Assert.Single(next.Entries).RelativePath);
        Assert.Equal(2L, next.TotalMatches);
        Assert.Equal(1L, next.Offset);
        Assert.False(next.MoreMatches);
        Assert.Equal<long?>(10L, next.DirectObservedLogicalBytes);
        Assert.Equal(first.RecursiveObservedFiles, next.RecursiveObservedFiles);
        Assert.Equal(first.RecursiveObservedDirectories, next.RecursiveObservedDirectories);
        Assert.Equal(first.RecursiveObservedLogicalBytes, next.RecursiveObservedLogicalBytes);
        var sub = await Browse("folder/sub");
        Assert.Equal("Folder/Sub", sub.CanonicalFolderPath);
        Assert.Equal("Folder/Sub/deep.bin", Assert.Single(sub.Entries).RelativePath);
        Assert.Equal<long?>(99L, sub.DirectObservedLogicalBytes);
        Assert.Equal<long?>(1L, sub.RecursiveObservedFiles);
        Assert.Equal<long?>(0L, sub.RecursiveObservedDirectories);
        Assert.Equal<long?>(99L, sub.RecursiveObservedLogicalBytes);
        var beyond = await Browse("Folder", 1, 2);
        Assert.Empty(beyond.Entries);
        Assert.Equal(2L, beyond.TotalMatches);
        Assert.False(beyond.MoreMatches);
        Assert.Equal(first.RecursiveObservedLogicalBytes, beyond.RecursiveObservedLogicalBytes);
    }

    [Fact]
    public async Task ObservedEmptyFolderIsDifferentFromMissingFileOnlyAndOrphanChildren()
    {
        await Save([Dir("Empty"), FileRow("plain.txt", 1), FileRow("Orphan/child.txt", 10)]);
        var empty = await Browse("empty");
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, empty.Status);
        Assert.Equal("Empty", empty.CanonicalFolderPath);
        Assert.Empty(empty.Entries);
        Assert.Equal<long?>(0L, empty.DirectObservedFiles);
        Assert.Equal<long?>(0L, empty.DirectObservedLogicalBytes);
        Assert.Equal<long?>(0L, empty.RecursiveObservedFiles);
        Assert.Equal<long?>(0L, empty.RecursiveObservedDirectories);
        Assert.Equal<long?>(0L, empty.RecursiveObservedLogicalBytes);
        foreach (var name in new[] { "Missing", "plain.txt", "Orphan", "Empt" })
        {
            var missing = await Browse(name);
            Assert.Equal(VolumeFileIndexStatus.FolderNotObserved, missing.Status);
            Assert.NotNull(missing.Snapshot);
            Assert.Null(missing.CanonicalFolderPath);
            Assert.Null(missing.DirectObservedFiles);
            Assert.Null(missing.DirectObservedLogicalBytes);
            Assert.Null(missing.RecursiveObservedFiles);
            Assert.Null(missing.RecursiveObservedDirectories);
            Assert.Null(missing.RecursiveObservedLogicalBytes);
            Assert.Empty(missing.Entries);
        }
    }

    [Fact]
    public async Task PartialSnapshotNeverClaimsUnobservedFolderOrObservedCoverageComplete()
    {
        await Save([Dir("Partial"), FileRow("Partial/seen", 3)], VolumeTraversalEndReason.EntryLimit);
        var partial = await Browse("Partial");
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, partial.Status);
        Assert.False(partial.Snapshot!.Complete);
        Assert.Equal("Partial/seen", Assert.Single(partial.Entries).RelativePath);
        Assert.Equal<long?>(3L, partial.DirectObservedLogicalBytes);
        Assert.Equal<long?>(1L, partial.RecursiveObservedFiles);
        Assert.Equal<long?>(3L, partial.RecursiveObservedLogicalBytes);
        var missing = await Browse("NotYetSeen");
        Assert.Equal(VolumeFileIndexStatus.FolderNotObserved, missing.Status);
        Assert.False(missing.Snapshot!.Complete);
        Assert.Empty(missing.Entries);
        Assert.Null(missing.DirectObservedLogicalBytes);
        Assert.Null(missing.RecursiveObservedFiles);
        Assert.Null(missing.RecursiveObservedDirectories);
        Assert.Null(missing.RecursiveObservedLogicalBytes);
    }

    [Fact]
    public async Task AmbiguousCaseTypeAndParentSpellingNeverMergeFolders()
    {
        await Save([Dir("Case"), Dir("case"), FileRow("Case/one", 1), FileRow("case/two", 2),
            Dir("Changed"), FileRow("Changed", 1), FileRow("Changed/child", 3),
            Dir("Mixed"), FileRow("mixed/child", 4)]);
        foreach (var name in new[] { "Case", "CHANGED", "Mixed" })
        {
            var result = await Browse(name);
            Assert.Equal(VolumeFileIndexStatus.FolderAmbiguous, result.Status);
            Assert.Empty(result.Entries);
            Assert.Null(result.CanonicalFolderPath);
            Assert.Null(result.DirectObservedLogicalBytes);
            Assert.Null(result.RecursiveObservedLogicalBytes);
        }
    }

    [Theory]
    [InlineData(@"C:\absolute")]
    [InlineData("../parent")]
    [InlineData("foo/../bar")]
    [InlineData("foo/")]
    [InlineData(@"foo\bar")]
    [InlineData("foo//bar")]
    [InlineData("foo/name:stream")]
    [InlineData(null)]
    public async Task MalformedFolderDoesNotReadSnapshot(string? folder)
    {
        int calls = 0;
        var result = await Service.BrowsePageAsync(Entry(), Mount, _ =>
        {
            calls++;
            throw new InvalidOperationException();
        }, folder!);
        Assert.Equal(VolumeFileIndexStatus.InvalidFolderPath, result.Status);
        Assert.Equal(0, calls);
        Assert.Empty(result.Entries);
        Assert.Null(result.Snapshot);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task ChecksumMismatchAndVolumeReplacementDiscardPageAndAllCounters()
    {
        await Save([Dir("Folder"), FileRow("Folder/one", 1)]);
        int inventories = 0;
        var mismatch = await Service.BrowsePageAsync(Entry(), Mount, _ =>
            new(DateTimeOffset.Now, [Entry(++inventories == 1 ? VolumeA : VolumeB)], true), "Folder");
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, mismatch.Status);
        Assert.Equal(2, inventories);
        Assert.Empty(mismatch.Entries);
        Assert.Null(mismatch.DirectObservedLogicalBytes);
        Assert.Null(mismatch.RecursiveObservedFiles);
        Assert.Null(mismatch.RecursiveObservedLogicalBytes);

        var snapshot = File.ReadAllBytes(Primary);
        snapshot[^1] ^= 0x80;
        File.WriteAllBytes(Primary, snapshot);
        var corrupt = await Browse("Folder");
        Assert.Equal(VolumeFileIndexStatus.Corrupt, corrupt.Status);
        Assert.Empty(corrupt.Entries);
        Assert.Null(corrupt.DirectObservedLogicalBytes);
        Assert.Null(corrupt.RecursiveObservedFiles);
        Assert.Null(corrupt.RecursiveObservedLogicalBytes);
        Assert.Null(corrupt.Snapshot);
    }

    [Fact]
    public async Task OverflowLeavesOnlyLogicalSumsUnknownWithoutFabricatingBytes()
    {
        var saved = await Save([Dir("Big"), FileRow("Big/a", long.MaxValue), FileRow("Big/b", 1)]);
        Assert.Equal(VolumeFileIndexStatus.SavedPartial, saved.Status);
        var result = await Browse("Big");
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, result.Status);
        Assert.Equal(2L, result.TotalMatches);
        Assert.Equal<long?>(2L, result.DirectObservedFiles);
        Assert.Null(result.DirectObservedLogicalBytes);
        Assert.Equal<long?>(2L, result.RecursiveObservedFiles);
        Assert.Null(result.RecursiveObservedLogicalBytes);
        var root = await Browse("");
        Assert.Equal<long?>(0L, root.DirectObservedLogicalBytes);
        Assert.Equal<long?>(2L, root.RecursiveObservedFiles);
        Assert.Null(root.RecursiveObservedLogicalBytes);
    }

    [Fact]
    public async Task DeepCaseMismatchBeforeFolderRecordDoesNotMergeDescendantTotals()
    {
        await Save([FileRow("mixed/Sub/leaf", 5), Dir("Mixed"), Dir("Mixed/Sub"),
            FileRow("Mixed/Sub/one", 4)]);
        var result = await Browse("Mixed");
        Assert.Equal(VolumeFileIndexStatus.FolderAmbiguous, result.Status);
        Assert.Null(result.RecursiveObservedFiles);
        Assert.Null(result.RecursiveObservedLogicalBytes);
        Assert.Empty(result.Entries);
    }

    [Fact]
    public async Task RecursiveTotalsArePathRecordCountsNotDeduplicatedDirectoryTree()
    {
        await Save([Dir("Parent"), Dir("Parent/Case"), Dir("Parent/case"),
            FileRow("Parent/Case/a", 3), FileRow("Parent/case/a", 7),
            FileRow("Parent/Case/a", 3), FileRow("Parent/Unseen/leaf", 11),
            Dir("Parentish"), FileRow("Parentish/not-child", 101)]);
        var parent = await Browse("Parent");
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, parent.Status);
        Assert.Equal<long?>(2L, parent.RecursiveObservedDirectories);
        Assert.Equal<long?>(4L, parent.RecursiveObservedFiles);
        Assert.Equal<long?>(24L, parent.RecursiveObservedLogicalBytes);
        Assert.Equal<long?>(0L, parent.DirectObservedFiles);
        Assert.Equal(VolumeFileIndexStatus.FolderAmbiguous, (await Browse("Parent/Case")).Status);
        Assert.Equal(VolumeFileIndexStatus.FolderNotObserved, (await Browse("Parent/Unseen")).Status);
    }

    [Fact]
    public async Task CancellationAfterReadDoesNotPublishAccumulatedRecursiveCounters()
    {
        await Save([Dir("Folder"), Dir("Folder/Sub"), FileRow("Folder/Sub/leaf", 10)]);
        using var cts = new CancellationTokenSource();
        int reads = 0;
        var cancelled = await Service.BrowsePageAsync(Entry(), Mount, _ =>
        {
            if (++reads == 2) cts.Cancel();
            return Inventory(CancellationToken.None);
        }, "Folder", cancellationToken: cts.Token);
        Assert.Equal(2, reads);
        Assert.Equal(VolumeFileIndexStatus.Cancelled, cancelled.Status);
        Assert.Empty(cancelled.Entries);
        Assert.Null(cancelled.RecursiveObservedFiles);
        Assert.Null(cancelled.RecursiveObservedDirectories);
        Assert.Null(cancelled.RecursiveObservedLogicalBytes);
    }

    [Fact]
    public async Task ExistingTextSearchStillIncludesDescendantsAndIsNotFolderBrowse()
    {
        await Save([Dir("Folder"), Dir("Folder/Sub"), FileRow("Folder/Sub/leaf", 1)]);
        var ordinary = await Service.SearchPageAsync(Entry(), Mount, Inventory, "folder", 3, 0);
        Assert.Equal(3L, ordinary.TotalMatches);
        Assert.Equal(3, ordinary.Matches.Count);
        Assert.Equal(1L, (await Browse("Folder")).TotalMatches);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Browse("", 501); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Browse("", 1, -1); });
    }

    [Fact]
    public async Task SizeCandidates_CountEqualNonzeroLengthsAndPageExactRecords()
    {
        var saved = await Save([Dir("Folder"), FileRow("Folder/a", 50), FileRow("Folder/b", 50),
            FileRow("Folder/c", 50), FileRow("Folder/other", 60), FileRow("zero-a", 0), FileRow("zero-b", 0),
            FileRow("small-a", 1), FileRow("small-b", 1)]);
        var groups = await Service.FindSizeCandidatesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, groups.Status);
        Assert.Equal(saved.Snapshot, groups.Snapshot);
        var checkedSnapshot = Assert.IsType<VolumeFileIndexDescriptor>(groups.Snapshot);
        Assert.NotNull(checkedSnapshot.SnapshotChecksum);
        Assert.Equal(64, checkedSnapshot.SnapshotChecksum!.Length);
        Assert.Equal(3, groups.TrackedDistinctSizes);
        Assert.Equal(2, groups.CandidateGroupsInTrackedSizes);
        Assert.False(groups.DistinctSizeLimitReached);
        Assert.Equal(new[] { new VolumeFileIndexSizeCandidate(50, 3), new VolumeFileIndexSizeCandidate(1, 2) }, groups.Groups);
        var page = await Service.ReadSameSizePageAsync(Entry(), Mount, Inventory, 50, 2, 0);
        Assert.Equal(groups.Snapshot, page.Snapshot);
        Assert.Equal(3L, page.TotalMatches);
        Assert.True(page.MoreMatches);
        Assert.Equal(new[] { "Folder/a", "Folder/b" }, page.Matches.Select(x => x.RelativePath));
        var last = await Service.ReadSameSizePageAsync(Entry(), Mount, Inventory, 50, 2, 2);
        Assert.Equal(groups.Snapshot, last.Snapshot);
        Assert.Equal("Folder/c", Assert.Single(last.Matches).RelativePath);
        Assert.Equal(2L, last.Offset);
        Assert.False(last.MoreMatches);
        Assert.Empty((await Service.ReadSameSizePageAsync(Entry(), Mount, Inventory, 100)).Matches);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Service.ReadSameSizePageAsync(Entry(), Mount, Inventory, 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Service.ReadSameSizePageAsync(Entry(), Mount, Inventory, 50, 501); });
    }

    [Fact]
    public async Task SizeCandidates_RetainsExactLargestDistinctSizesAndReportsCoverageLimit()
    {
        int cap = VolumeFileIndexService.SizeCandidateDistinctLimit;
        var rows = Enumerable.Range(1, cap).Select(i => FileRow($"size-{i}", i)).ToList();
        rows.AddRange([FileRow("three-early", 3), FileRow("largest", cap + 1L), FileRow("larger", cap + 2L),
            FileRow("small-evicted", 1), FileRow("third-late", 3), FileRow("largest-repeat", cap + 1L)]);
        await Save(rows.ToArray());
        var groups = await Service.FindSizeCandidatesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, groups.Status);
        Assert.True(groups.DistinctSizeLimitReached);
        Assert.Equal(cap, groups.TrackedDistinctSizes);
        Assert.Equal(2, groups.CandidateGroupsInTrackedSizes);
        Assert.Equal(new[] { new VolumeFileIndexSizeCandidate(cap + 1L, 2), new VolumeFileIndexSizeCandidate(3, 3) }, groups.Groups);
    }

    [Fact]
    public async Task SizeCandidates_ReportsGroupDisplayLimitAndPartialWithoutByteSummation()
    {
        int count = VolumeFileIndexService.SizeCandidateGroupLimit + 5;
        var rows = Enumerable.Range(1, count).SelectMany(i =>
            new[] { FileRow($"left-{i}", i), FileRow($"right-{i}", i) }).ToList();
        rows.Add(FileRow("huge-1", long.MaxValue));
        rows.Add(FileRow("huge-2", long.MaxValue));
        await Save(rows.ToArray(), VolumeTraversalEndReason.EntryLimit);
        var groups = await Service.FindSizeCandidatesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, groups.Status);
        Assert.Equal(count + 1, groups.CandidateGroupsInTrackedSizes);
        Assert.Equal(VolumeFileIndexService.SizeCandidateGroupLimit, groups.Groups.Count);
        Assert.Equal(new VolumeFileIndexSizeCandidate(long.MaxValue, 2), groups.Groups[0]);
        Assert.False(groups.DistinctSizeLimitReached);
    }

    [Fact]
    public async Task SizeCandidates_ReplacementCancellationAndCorruptionDoNotReuseOldGroups()
    {
        await Save([FileRow("a", 9), FileRow("b", 9)]);
        var first = await Service.FindSizeCandidatesAsync(Entry(), Mount, Inventory);
        int reads = 0;
        var mismatch = await Service.FindSizeCandidatesAsync(Entry(), Mount,
            _ => new(DateTimeOffset.Now, [Entry(++reads == 1 ? VolumeA : VolumeB)], true));
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, mismatch.Status);
        Assert.Empty(mismatch.Groups);
        Assert.Null(mismatch.Snapshot);
        using var cts = new CancellationTokenSource();
        reads = 0;
        var cancelled = await Service.FindSizeCandidatesAsync(Entry(), Mount, _ =>
        {
            if (++reads == 2) cts.Cancel();
            return Inventory(CancellationToken.None);
        }, cts.Token);
        Assert.Equal(VolumeFileIndexStatus.Cancelled, cancelled.Status);
        Assert.Empty(cancelled.Groups);
        Assert.Equal(0, cancelled.TrackedDistinctSizes);

        await Save([FileRow("c", 9), FileRow("d", 9)]);
        var replacement = await Service.ReadSameSizePageAsync(Entry(), Mount, Inventory, 9);
        // Даже при совпадении остальных свойств дескриптора изменённое
        // содержимое пути меняет проверенный checksum, а сравнение не проходит.
        var firstSnapshot = Assert.IsType<VolumeFileIndexDescriptor>(first.Snapshot);
        var replacementSnapshot = Assert.IsType<VolumeFileIndexDescriptor>(replacement.Snapshot);
        Assert.NotEqual(firstSnapshot.SnapshotChecksum, replacementSnapshot.SnapshotChecksum);
        Assert.NotEqual(firstSnapshot, replacementSnapshot with { SavedAtUtc = firstSnapshot.SavedAtUtc });

        var bytes = File.ReadAllBytes(Primary);
        bytes[^1] ^= 0x80;
        File.WriteAllBytes(Primary, bytes);
        var corrupt = await Service.FindSizeCandidatesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.Corrupt, corrupt.Status);
        Assert.Empty(corrupt.Groups);
        Assert.Null(corrupt.Snapshot);
        var page = await Service.ReadSameSizePageAsync(Entry(), Mount, Inventory, 9);
        Assert.Equal(VolumeFileIndexStatus.Corrupt, page.Status);
        Assert.Empty(page.Matches);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
