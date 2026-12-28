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
        VolumeTraversalEndReason reason = VolumeTraversalEndReason.Exhausted, long skippedLinks = 0) =>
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
            return new VolumeTraversalSummary(reason, rows.LongLength + skippedLinks, files, directories, total,
                skippedLinks, 0, 0, 0, overflow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        });

    private Task<VolumeFileIndexBrowseResult> Browse(string folder, int page = 100, long offset = 0) =>
        Service.BrowsePageAsync(Entry(), Mount, Inventory, folder, page, offset);

    [Fact]
    public async Task ChildFolderSummariesAreBoundedToPageAndCountOnlyObservedDescendants()
    {
        // Большое синтетическое дерево; потомки могут предшествовать записи
        // папки, поэтому проверяется полный второй проход, а не DFS-догадка.
        var records = Enumerable.Range(0, 1000)
            .SelectMany(n => new[] { FileRow($"Group{n:D4}/nested/item", n),
                Dir($"Group{n:D4}"), Dir($"Group{n:D4}/nested"), FileRow($"Group{n:D4}/zero", 0) })
            .Concat([Dir("Empty"), FileRow("Group0000ish/no", 9000L), FileRow("root", 1)])
            .ToArray();
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, (await Save(records)).Status);
        var first = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, Inventory, "", 3);
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, first.Status);
        Assert.Equal(1002L, first.TotalMatches);
        Assert.Equal(3, first.ChildFolders.Count);
        Assert.Equal(new[] { "Group0000", "Group0001", "Group0002" }, first.ChildFolders.Select(c => c.RelativePath));
        Assert.All(first.ChildFolders, c =>
        {
            Assert.False(c.Ambiguous);
            Assert.Equal<long?>(2L, c.ObservedFiles);
            Assert.Equal<long?>(1L, c.ObservedDirectories);
        });
        Assert.Equal(new long?[] { 0, 1, 2 }, first.ChildFolders.Select(c => c.LogicalBytesByName));
        var last = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, Inventory, "", 3, 1000);
        var empty = Assert.Single(last.ChildFolders);
        Assert.Equal("Empty", empty.RelativePath);
        Assert.Equal<long?>(0L, empty.ObservedFiles);
        Assert.Equal<long?>(0L, empty.ObservedDirectories);
        Assert.Equal<long?>(0L, empty.LogicalBytesByName);
        Assert.Equal(first.Snapshot, last.Snapshot);
        var nested = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, Inventory, "group0001");
        var child = Assert.Single(nested.ChildFolders);
        Assert.Equal("Group0001/nested", child.RelativePath);
        Assert.Equal<long?>(1L, child.ObservedFiles);
        Assert.Equal<long?>(1L, child.LogicalBytesByName);
    }

    [Fact]
    public async Task ChildFolderSummariesPreserveAmbiguityOverflowAndPartialStatus()
    {
        Assert.Equal(VolumeFileIndexStatus.SavedPartial, (await Save([
            Dir("A"), FileRow("A/one", 1), Dir("a"), FileRow("a/two", 2),
            Dir("Mixed"), FileRow("Mixed", 5), Dir("Spelling"), FileRow("spelling/child", 6),
            Dir("Huge"), FileRow("Huge/one", long.MaxValue), FileRow("Huge/two", 1),
            Dir("Empty")
        ])).Status);
        var result = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, Inventory, "");
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, result.Status);
        Assert.False(result.Snapshot!.Complete);
        var byPath = result.ChildFolders.ToDictionary(c => c.RelativePath, StringComparer.Ordinal);
        foreach (var name in new[] { "A", "a", "Mixed", "Spelling" })
        {
            var c = byPath[name];
            Assert.True(c.Ambiguous);
            Assert.Null(c.ObservedFiles);
            Assert.Null(c.ObservedDirectories);
            Assert.Null(c.LogicalBytesByName);
        }
        Assert.False(byPath["Huge"].Ambiguous);
        Assert.Equal<long?>(2L, byPath["Huge"].ObservedFiles);
        Assert.Null(byPath["Huge"].LogicalBytesByName);
        Assert.Equal<long?>(0L, byPath["Empty"].LogicalBytesByName);
        // Коллизия имени с папкой ДРУГОЙ страницы всё равно выявляется.
        var lone = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, Inventory, "", 1);
        Assert.True(Assert.Single(lone.ChildFolders).Ambiguous);
    }

    [Fact]
    public async Task ChildFolderSummariesNeverMergeTwoSnapshotsOrLeakAfterCorruptSecondPass()
    {
        await Save([Dir("A"), FileRow("A/old", 1)]);
        var old = File.ReadAllBytes(Primary);
        await Save([Dir("A"), FileRow("A/new", 42)]);
        var replacement = File.ReadAllBytes(Primary);
        File.WriteAllBytes(Primary, old);
        int reads = 0;
        var changed = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, token =>
        {
            if (++reads == 3) File.WriteAllBytes(Primary, replacement);
            return Inventory(token);
        }, "");
        Assert.Equal(4, reads);
        Assert.Equal(VolumeFileIndexStatus.SnapshotChanged, changed.Status);
        Assert.Null(changed.Snapshot);
        Assert.Empty(changed.Entries);
        Assert.Empty(changed.ChildFolders);
        Assert.Null(changed.RecursiveObservedLogicalBytes);

        File.WriteAllBytes(Primary, old);
        var corrupt = old.ToArray();
        corrupt[^1] ^= 0xFF;
        reads = 0;
        var damaged = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, token =>
        {
            if (++reads == 3) File.WriteAllBytes(Primary, corrupt);
            return Inventory(token);
        }, "");
        Assert.Equal(VolumeFileIndexStatus.Corrupt, damaged.Status);
        Assert.Null(damaged.Snapshot);
        Assert.Empty(damaged.Entries);
        Assert.Empty(damaged.ChildFolders);
    }

    [Fact]
    public async Task ChildFolderSummariesDiscardFirstPageIfSecondPassIsCancelledOrVolumeChanged()
    {
        await Save([Dir("A"), FileRow("A/old", 1)]);
        using var cts = new CancellationTokenSource();
        int reads = 0;
        var cancelled = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, token =>
        {
            if (++reads == 3) cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Inventory(token);
        }, "", cancellationToken: cts.Token);
        Assert.Equal(VolumeFileIndexStatus.Cancelled, cancelled.Status);
        Assert.Null(cancelled.Snapshot);
        Assert.Empty(cancelled.Entries);
        Assert.Empty(cancelled.ChildFolders);
        reads = 0;
        var mismatch = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount,
            _ => new(DateTimeOffset.Now, [Entry(++reads <= 2 ? VolumeA : VolumeB)], true), "");
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, mismatch.Status);
        Assert.Null(mismatch.Snapshot);
        Assert.Empty(mismatch.Entries);
        Assert.Empty(mismatch.ChildFolders);

        reads = 0;
        var filesOnly = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount,
            token => { reads++; return Inventory(token); }, "A");
        Assert.Equal(2, reads); // Второй проход не нужен, если папок в странице нет.
        Assert.Single(filesOnly.Entries);
        Assert.Empty(filesOnly.ChildFolders);
    }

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

    [Fact]
    public async Task ContentPairPlan_RequiresConsentAndExactCanonicalUniqueObservedRecords()
    {
        await Save([Dir("Folder"), FileRow("Folder/a", 7), FileRow("Folder/b", 7), Dir("Folder/dir"),
            FileRow("Folder/wrong-size", 9)]);
        var snapshot = Assert.IsType<VolumeFileIndexDescriptor>((await Browse("Folder")).Snapshot);
        int reads = 0;
        VolumeInventorySnapshot CountReads(CancellationToken token)
        {
            reads++;
            return Inventory(token);
        }
        Task<ContentPairPlanResult> Plan(string first, string second, long length, bool consent = true) =>
            Service.PlanContentPairAsync(Entry(), Mount, CountReads, snapshot, first, second, length, consent);

        Assert.Equal(ContentPairPlanStatus.ConsentRequired, (await Plan("Folder/a", "Folder/b", 7, false)).Status);
        Assert.Equal(ContentPairPlanStatus.InvalidSelection, (await Plan("Folder/a", "folder/A", 7)).Status);
        Assert.Equal(ContentPairPlanStatus.InvalidSelection, (await Plan("../escape", "Folder/b", 7)).Status);
        Assert.Equal(ContentPairPlanStatus.InvalidSelection, (await Plan("C:/absolute", "Folder/b", 7)).Status);
        Assert.Equal(ContentPairPlanStatus.InvalidSelection, (await Plan(@"Folder\a", "Folder/b", 7)).Status);
        Assert.Equal(ContentPairPlanStatus.InvalidSelection, (await Plan("Folder/a", "Folder/b", 0)).Status);
        Assert.Equal(ContentPairPlanStatus.LimitReached, (await Plan("Folder/a", "Folder/b",
            BoundedContentStreamComparer.MaxLogicalBytes + 1)).Status);
        Assert.Equal(0, reads);

        var valid = await Plan("Folder/a", "Folder/b", 7);
        Assert.Equal(ContentPairPlanStatus.Ready, valid.Status);
        Assert.Equal(2, reads);
        var pair = Assert.IsType<SavedContentPairPlan>(valid.Pair);
        Assert.Equal("Folder/a", pair.FirstRelativePath);
        Assert.Equal("Folder/b", pair.SecondRelativePath);
        Assert.Equal(7L, pair.ExpectedLength);
        Assert.Equal(snapshot, pair.Snapshot);
        Assert.Equal(ContentPairPlanStatus.AmbiguousPath, (await Plan("folder/A", "Folder/b", 7)).Status);
        Assert.Equal(ContentPairPlanStatus.PathNotObserved, (await Plan("Folder/missing", "Folder/b", 7)).Status);
        Assert.Equal(ContentPairPlanStatus.MetadataMismatch, (await Plan("Folder/dir", "Folder/b", 7)).Status);
        Assert.Equal(ContentPairPlanStatus.MetadataMismatch, (await Plan("Folder/wrong-size", "Folder/b", 7)).Status);
    }

    [Fact]
    public async Task ContentPairPlan_DuplicateOrCaseCollidingRecordsAreAmbiguous()
    {
        await Save([FileRow("same", 7), FileRow("same", 7), FileRow("Case", 7),
            FileRow("case", 7), FileRow("other", 7)]);
        var snapshot = Assert.IsType<VolumeFileIndexDescriptor>((await Browse("")).Snapshot);
        foreach (var first in new[] { "same", "Case" })
        {
            var result = await Service.PlanContentPairAsync(Entry(), Mount, Inventory, snapshot, first, "other", 7, true);
            Assert.Equal(ContentPairPlanStatus.AmbiguousPath, result.Status);
            Assert.Null(result.Pair);
        }
    }

    [Fact]
    public async Task ContentPairPlan_PartialSnapshotCannotInventSkippedLinkOrReparseDescendant()
    {
        // Синтетическая запись обхода: reparse/symlink пропущен до открытия.
        // В индексе нет соответствующего пути, нет и прав на его разрешение.
        await Save([FileRow("safe-a", 7), FileRow("safe-b", 7)], skippedLinks: 1);
        var snapshot = Assert.IsType<VolumeFileIndexDescriptor>((await Browse("")).Snapshot);
        Assert.False(snapshot.Complete);
        var missing = await Service.PlanContentPairAsync(Entry(), Mount, Inventory, snapshot, "link/target", "safe-a", 7, true);
        Assert.Equal(ContentPairPlanStatus.PathNotObserved, missing.Status);
        Assert.Null(missing.Pair);
        var observed = await Service.PlanContentPairAsync(Entry(), Mount, Inventory, snapshot, "safe-a", "safe-b", 7, true);
        Assert.Equal(ContentPairPlanStatus.Ready, observed.Status);
        Assert.False(observed.Pair!.Snapshot.Complete);
        Assert.Equal<VolumeFileIndexStatus?>(VolumeFileIndexStatus.AvailablePartial, observed.SnapshotStatus);
    }

    [Fact]
    public async Task ContentPairPlan_RejectsStaleSnapshotOrVolumeAndWithholdsCancelledCorruptResult()
    {
        await Save([FileRow("a", 7), FileRow("b", 7)]);
        var snapshot = Assert.IsType<VolumeFileIndexDescriptor>((await Browse("")).Snapshot);
        int reads = 0;
        var mismatch = await Service.PlanContentPairAsync(Entry(), Mount, _ =>
            new(DateTimeOffset.Now, [Entry(++reads == 1 ? VolumeA : VolumeB)], true), snapshot, "a", "b", 7, true);
        Assert.Equal(ContentPairPlanStatus.IndexUnavailable, mismatch.Status);
        Assert.Equal<VolumeFileIndexStatus?>(VolumeFileIndexStatus.VolumeMismatch, mismatch.SnapshotStatus);
        Assert.Null(mismatch.Pair);

        using var cts = new CancellationTokenSource();
        reads = 0;
        var cancelled = await Service.PlanContentPairAsync(Entry(), Mount, _ =>
        {
            if (++reads == 2) cts.Cancel();
            return Inventory(CancellationToken.None);
        }, snapshot, "a", "b", 7, true, cts.Token);
        Assert.Equal(ContentPairPlanStatus.IndexUnavailable, cancelled.Status);
        Assert.Equal<VolumeFileIndexStatus?>(VolumeFileIndexStatus.Cancelled, cancelled.SnapshotStatus);
        Assert.Null(cancelled.Pair);

        await Save([FileRow("a", 7), FileRow("c", 7)]);
        var changed = await Service.PlanContentPairAsync(Entry(), Mount, Inventory, snapshot, "a", "b", 7, true);
        Assert.Equal(ContentPairPlanStatus.SnapshotChanged, changed.Status);
        Assert.Null(changed.Pair);

        var bytes = File.ReadAllBytes(Primary);
        bytes[^1] ^= 0x80;
        File.WriteAllBytes(Primary, bytes);
        var corrupt = await Service.PlanContentPairAsync(Entry(), Mount, Inventory, snapshot, "a", "b", 7, true);
        Assert.Equal(ContentPairPlanStatus.IndexUnavailable, corrupt.Status);
        Assert.Equal<VolumeFileIndexStatus?>(VolumeFileIndexStatus.Corrupt, corrupt.SnapshotStatus);
        Assert.Null(corrupt.Pair);
    }

    [Fact]
    public async Task FilteredSearchCombinesTextKindAndInclusiveBinarySizeLimits()
    {
        const long mib = 1024L * 1024;
        const long gib = 1024 * mib;
        await Save([Dir("Data"), Dir("Data/sub"), Dir("other"),
            FileRow("Data/zero.bin", 0), FileRow("Data/small.bin", 100 * mib - 1),
            FileRow("Data/100.bin", 100 * mib), FileRow("Data/1g-under.bin", gib - 1),
            FileRow("Data/1g.bin", gib), FileRow("Data/10g-under.bin", 10 * gib - 1),
            FileRow("Data/10g.bin", 10 * gib), FileRow("other/huge.bin", 20 * gib)]);
        Task<VolumeFileIndexSearchResult> Query(VolumeFileIndexSearchFilter filter, string text = "data/") =>
            Service.SearchFilteredPageAsync(Entry(), Mount, Inventory, text, filter, 100, 0);
        var folders = await Query(VolumeFileIndexSearchFilter.Folders);
        Assert.Equal("Data/sub", Assert.Single(folders.Matches).RelativePath);
        var files = await Query(VolumeFileIndexSearchFilter.Files);
        Assert.Equal(7L, files.TotalMatches);
        Assert.Contains(files.Matches, item => item.LogicalBytes == 0);
        Assert.Equal(5L, (await Query(VolumeFileIndexSearchFilter.FilesAtLeast100MiB)).TotalMatches);
        var big = await Query(VolumeFileIndexSearchFilter.FilesAtLeast1GiB, @"DATA\");
        Assert.Equal(3L, big.TotalMatches);
        Assert.Equal(new[] { "Data/1g.bin", "Data/10g-under.bin", "Data/10g.bin" },
            big.Matches.Select(x => x.RelativePath));
        Assert.Equal("Data/10g.bin", Assert.Single(
            (await Query(VolumeFileIndexSearchFilter.FilesAtLeast10GiB)).Matches).RelativePath);
        Assert.Equal(2L, (await Query(VolumeFileIndexSearchFilter.FilesAtLeast10GiB, "")).TotalMatches);
        var unchanged = await Service.SearchPageAsync(Entry(), Mount, Inventory, "data/", 100, 0);
        var all = await Query(VolumeFileIndexSearchFilter.Any);
        Assert.Equal(unchanged.TotalMatches, all.TotalMatches);
        Assert.Equal(unchanged.Snapshot, all.Snapshot);
        Assert.Equal(unchanged.Matches.ToArray(), all.Matches.ToArray());
    }

    [Fact]
    public async Task FilteredSearchCountsAllObservedMatchesAcrossPagesAndKeepsPartialStatus()
    {
        const long gib = 1024L * 1024 * 1024;
        await Save([Dir("Files"), FileRow("Files/a", gib), FileRow("Files/small", 10),
            FileRow("Files/b", 2 * gib), FileRow("Files/c", 3 * gib)], VolumeTraversalEndReason.EntryLimit);
        var first = await Service.SearchFilteredPageAsync(Entry(), Mount, Inventory, "files/",
            VolumeFileIndexSearchFilter.FilesAtLeast1GiB, 2, 0);
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, first.Status);
        Assert.False(first.Snapshot!.Complete);
        Assert.Equal(3L, first.TotalMatches);
        Assert.True(first.MoreMatches);
        Assert.Equal(new[] { "Files/a", "Files/b" }, first.Matches.Select(x => x.RelativePath));
        var last = await Service.SearchFilteredPageAsync(Entry(), Mount, Inventory, "files/",
            VolumeFileIndexSearchFilter.FilesAtLeast1GiB, 2, 2);
        Assert.Equal(first.Snapshot, last.Snapshot);
        Assert.Equal(2L, last.Offset);
        Assert.Equal(3L, last.TotalMatches);
        Assert.Equal("Files/c", Assert.Single(last.Matches).RelativePath);
        Assert.False(last.MoreMatches);
        var none = await Service.SearchFilteredPageAsync(Entry(), Mount, Inventory, "",
            VolumeFileIndexSearchFilter.FilesAtLeast10GiB, 2, 0);
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, none.Status);
        Assert.Empty(none.Matches);
        Assert.Equal(0L, none.TotalMatches);
    }

    [Fact]
    public async Task FilteredSearchRejectsInvalidFilterBeforeReadAndWithholdsCancelledOrCorruptMatches()
    {
        const long gib = 1024L * 1024 * 1024;
        int reads = 0;
        VolumeInventorySnapshot CountReads(CancellationToken token)
        {
            reads++;
            return Inventory(token);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = Service.SearchFilteredPageAsync(Entry(), Mount,
                CountReads, "", (VolumeFileIndexSearchFilter)99, 100, 0);
        });
        Assert.Equal(0, reads);
        await Save([FileRow("a", gib), FileRow("b", 2 * gib)]);
        var mismatch = await Service.SearchFilteredPageAsync(Entry(), Mount, _ =>
            new(DateTimeOffset.Now, [Entry(++reads == 1 ? VolumeA : VolumeB)], true), "",
            VolumeFileIndexSearchFilter.FilesAtLeast1GiB, 100, 0);
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, mismatch.Status);
        Assert.Empty(mismatch.Matches);
        Assert.Null(mismatch.Snapshot);
        using var cts = new CancellationTokenSource();
        reads = 0;
        var cancelled = await Service.SearchFilteredPageAsync(Entry(), Mount, _ =>
        {
            if (++reads == 2) cts.Cancel();
            return Inventory(CancellationToken.None);
        }, "", VolumeFileIndexSearchFilter.FilesAtLeast1GiB, 100, 0, cts.Token);
        Assert.Equal(VolumeFileIndexStatus.Cancelled, cancelled.Status);
        Assert.Empty(cancelled.Matches);
        Assert.Null(cancelled.Snapshot);
        var data = File.ReadAllBytes(Primary);
        data[^1] ^= 0x80;
        File.WriteAllBytes(Primary, data);
        var corrupt = await Service.SearchFilteredPageAsync(Entry(), Mount, Inventory, "",
            VolumeFileIndexSearchFilter.FilesAtLeast1GiB, 100, 0);
        Assert.Equal(VolumeFileIndexStatus.Corrupt, corrupt.Status);
        Assert.Empty(corrupt.Matches);
        Assert.Null(corrupt.Snapshot);
    }

    [Fact]
    public async Task LinkedNavigationProjectsVerifiedPageAndChecksAncestorOnExplicitOpen()
    {
        await Save([Dir("a"), Dir("a/b"), Dir("a/b/c"), FileRow("a/b/c/f", 4),
            Dir("a/b/d"), FileRow("a/b/x", 2), Dir("sibling")]);
        byte[] before = File.ReadAllBytes(Primary);
        var page = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, Inventory, "a/b", 2);
        var navigation = Assert.IsType<VolumeFileIndexNavigation>(VolumeFileIndexNavigation.Project(page));
        Assert.Equal(new[] { "", "a", "a/b" }, navigation.Branch.Select(node => node.RelativePath));
        Assert.True(navigation.Branch[^1].IsCurrent);
        Assert.False(navigation.Branch[^1].IsNavigable);
        Assert.All(navigation.Branch.Take(2), node => Assert.True(node.IsNavigable));
        Assert.Equal(new[] { "a/b/c", "a/b/d" }, navigation.Children.Select(node => node.RelativePath));
        Assert.All(navigation.Children, node => Assert.True(node.IsNavigable));
        var selected = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, Inventory, navigation.Children[0].RelativePath);
        Assert.Equal(page.Snapshot, selected.Snapshot);
        Assert.Equal(4L, selected.DirectObservedLogicalBytes);
        Assert.Equal("a/b/c/f", Assert.Single(selected.Entries).RelativePath);
        var ancestor = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, Inventory, navigation.Branch[1].RelativePath);
        Assert.Equal(page.Snapshot, ancestor.Snapshot);
        Assert.Equal("a", ancestor.CanonicalFolderPath);
        Assert.Equal(before, File.ReadAllBytes(Primary));
        var secondPage = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, Inventory, "a/b", 2, 2);
        Assert.Empty(VolumeFileIndexNavigation.Project(secondPage)!.Children);
        Assert.Equal("a/b/x", Assert.Single(secondPage.Entries).RelativePath);
    }

    [Fact]
    public async Task LinkedNavigationDoesNotEnableAmbiguousOrUnverifiedFolders()
    {
        await Save([Dir("Case"), Dir("case"), Dir("Unique")], VolumeTraversalEndReason.EntryLimit);
        var page = await Service.BrowsePageWithChildFoldersAsync(Entry(), Mount, Inventory, "");
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, page.Status);
        var nav = Assert.IsType<VolumeFileIndexNavigation>(VolumeFileIndexNavigation.Project(page));
        Assert.False(Assert.Single(nav.Children, node => node.RelativePath == "Case").IsNavigable);
        Assert.False(Assert.Single(nav.Children, node => node.RelativePath == "case").IsNavigable);
        Assert.True(Assert.Single(nav.Children, node => node.RelativePath == "Unique").IsNavigable);
        Assert.Null(VolumeFileIndexNavigation.Project(VolumeFileIndexBrowseResult.Unavailable(VolumeFileIndexStatus.Corrupt)));
        Assert.False(VolumeFileIndexNavigation.Project(page with { ChildFolders = [] })!.Children.Any(node => node.IsNavigable));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
