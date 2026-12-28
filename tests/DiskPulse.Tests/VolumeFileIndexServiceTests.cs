using Xunit;

namespace Cleaner.Tests;

public sealed class VolumeFileIndexServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "DiskPulse-file-index-" + Guid.NewGuid().ToString("N"));
    private const string VolumeA = @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\";
    private const string VolumeB = @"\\?\Volume{12345678-9abc-def0-1234-56789abcdef0}\";
    private const string Mount = @"C:\";

    private string Primary => Path.Combine(_directory, "volume-file-index.v1");
    private string Pending => Primary + ".pending";
    private VolumeFileIndexService Service => VolumeFileIndexService.FromDataDirectory(_directory);

    public VolumeFileIndexServiceTests() => Directory.CreateDirectory(_directory);

    private static VolumeInventoryEntry Entry(string id = VolumeA, string mount = Mount) =>
        new(id, [mount], "Private volume label", "NTFS", VolumeInventoryKind.Fixed,
            VolumeInventoryAvailability.Available, 1000, 500, 500, "/private/source");

    private static VolumeInventorySnapshot Inventory(CancellationToken _) =>
        new(DateTimeOffset.Now, [Entry()], true);

    private static VolumeTraversalEntry FileRow(string path, long length) =>
        new(path, VolumeTraversalEntryKind.File, length, 777, "private-file-id",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static VolumeTraversalEntry DirectoryRow(string path) =>
        new(path, VolumeTraversalEntryKind.Directory, null, null, null, null, DateTimeOffset.UtcNow);

    private static VolumeTraversalSummary Summary(IReadOnlyCollection<VolumeTraversalEntry> entries,
        VolumeTraversalEndReason reason = VolumeTraversalEndReason.Exhausted,
        long unavailable = 0)
    {
        long files = entries.LongCount(entry => entry.Kind == VolumeTraversalEntryKind.File);
        long directories = entries.Count - files + 1; // traversal counts root but never emits it
        return new(reason, entries.Count, files, directories, entries.Sum(entry => entry.LogicalBytes ?? 0),
            0, 0, unavailable, 0, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }

    private static Func<Func<VolumeTraversalEntry, CancellationToken, ValueTask>, CancellationToken, Task<VolumeTraversalSummary>>
        Producer(VolumeTraversalEntry[] records, VolumeTraversalEndReason reason = VolumeTraversalEndReason.Exhausted,
            long unavailable = 0) => async (consume, token) =>
        {
            foreach (var record in records) await consume(record, token);
            return Summary(records, reason, unavailable);
        };

    private Task<VolumeFileIndexWriteResult> Save(VolumeTraversalEntry[] records, VolumeFileIndexLimits? limits = null) =>
        Service.SaveAsync(Entry(), Mount, Inventory, Producer(records), limits);

    private Task<VolumeFileIndexSearchResult> Search(string query = "", int maxResults = 100) =>
        Service.SearchAsync(Entry(), Mount, Inventory, query, maxResults);

    [Fact]
    public async Task CategoriesAreExclusiveByExistingPathClassifierAndPagesHaveExactCounts()
    {
        VolumeTraversalEntry[] records =
        [
            DirectoryRow("Windows"), FileRow("Windows/steamapps/common/a.jpg", 5),
            FileRow("Program Files/Steam/steamapps/common/a.jpg", 7),
            FileRow("projects/.git/photo.jpg", 9), FileRow("projects/.cache/code.cs", 11),
            FileRow("ProgramData/folder/report.pdf", 13),
            FileRow("my/Windowsish.txt", 17), FileRow("my/other.pdf", 19),
            FileRow("my/other2.pdf", 0), FileRow("my/nocode.dat", 23),
            FileRow("my/other2.pdf", 0), FileRow("my/part.stl", 31)
        ];
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, (await Save(records)).Status);
        var summary = await Service.FindCategoriesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, summary.Status);
        Assert.Equal(records.LongCount(r => r.Kind == VolumeTraversalEntryKind.File),
            summary.Categories.Sum(c => c.ObservedFiles));
        Assert.Equal(records.Sum(r => r.LogicalBytes ?? 0), summary.Categories.Sum(c => c.LogicalBytesByName));
        var categories = summary.Categories.ToDictionary(c => c.Class);
        Assert.Equal(5L, categories[VolumeFileClass.SystemLocation].LogicalBytesByName);
        Assert.Equal(7L, categories[VolumeFileClass.GameLocation].LogicalBytesByName);
        Assert.Equal(9L, categories[VolumeFileClass.DevelopmentLocation].LogicalBytesByName);
        Assert.Equal(11L, categories[VolumeFileClass.CacheLocation].LogicalBytesByName);
        Assert.Equal(13L, categories[VolumeFileClass.ApplicationLocation].LogicalBytesByName);
        Assert.Equal(31L, categories[VolumeFileClass.CadModel].LogicalBytesByName);
        Assert.Equal(4L, categories[VolumeFileClass.Documents].ObservedFiles);
        Assert.Equal(36L, categories[VolumeFileClass.Documents].LogicalBytesByName);
        Assert.Equal(4L, categories[VolumeFileClass.Documents].KnownLogicalFiles);
        Assert.DoesNotContain(VolumeFileClass.Images, categories.Keys);
        Assert.DoesNotContain(VolumeFileClass.Unknown, categories.Keys);

        var first = await Service.ReadCategoryPageAsync(Entry(), Mount, Inventory, VolumeFileClass.Documents, 2);
        var next = await Service.ReadCategoryPageAsync(Entry(), Mount, Inventory, VolumeFileClass.Documents, 2, 2);
        Assert.Equal(summary.Snapshot, first.Snapshot);
        Assert.Equal(summary.Snapshot, next.Snapshot);
        Assert.Equal(4L, first.TotalMatches);
        Assert.True(first.MoreMatches);
        Assert.Equal(4L, next.TotalMatches);
        Assert.False(next.MoreMatches);
        Assert.Equal(new[] { "my/Windowsish.txt", "my/other.pdf" }, first.Matches.Select(r => r.RelativePath));
        Assert.Equal(new[] { "my/other2.pdf", "my/other2.pdf" }, next.Matches.Select(r => r.RelativePath));
    }

    [Fact]
    public async Task CategorySumOverflowSaturatesAndPartialStatusIsPreserved()
    {
        var written = await Service.SaveAsync(Entry(), Mount, Inventory, async (consume, token) =>
        {
            await consume(FileRow("huge.vhd", long.MaxValue), token);
            await consume(FileRow("small.vhd", 1), token);
            return new VolumeTraversalSummary(VolumeTraversalEndReason.Exhausted, 2, 2, 1, long.MaxValue,
                0, 0, 0, 0, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        });
        Assert.Equal(VolumeFileIndexStatus.SavedPartial, written.Status);
        var result = await Service.FindCategoriesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, result.Status);
        Assert.False(result.Snapshot!.Complete);
        var category = Assert.Single(result.Categories);
        Assert.Equal(VolumeFileClass.VirtualDisk, category.Class);
        Assert.Equal(2L, category.ObservedFiles);
        Assert.Equal(2L, category.KnownLogicalFiles);
        Assert.Equal(long.MaxValue, category.LogicalBytesByName);
        Assert.True(category.LogicalSizeOverflow);
    }

    [Fact]
    public async Task CategoryQueriesRejectInvalidInputAndNeverLeakUnverifiedResults()
    {
        await Save([FileRow("synthetic.txt", 42)]);
        int reads = 0;
        VolumeInventorySnapshot Replaced(CancellationToken _) =>
            new(DateTimeOffset.Now, [Entry(++reads == 1 ? VolumeA : VolumeB)], true);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = Service.ReadCategoryPageAsync(Entry(), Mount, Replaced, (VolumeFileClass)999);
        });
        Assert.Equal(0, reads);

        var changed = await Service.FindCategoriesAsync(Entry(), Mount, Replaced);
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, changed.Status);
        Assert.Null(changed.Snapshot);
        Assert.Empty(changed.Categories);
        Assert.Equal(2, reads);
        reads = 0;
        var changedPage = await Service.ReadCategoryPageAsync(Entry(), Mount, Replaced, VolumeFileClass.Documents);
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, changedPage.Status);
        Assert.Null(changedPage.Snapshot);
        Assert.Empty(changedPage.Matches);

        using var cts = new CancellationTokenSource();
        reads = 0;
        var cancelled = await Service.FindCategoriesAsync(Entry(), Mount, token =>
        {
            if (++reads == 2) cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Inventory(token);
        }, cts.Token);
        Assert.Equal(VolumeFileIndexStatus.Cancelled, cancelled.Status);
        Assert.Null(cancelled.Snapshot);
        Assert.Empty(cancelled.Categories);

        var bytes = File.ReadAllBytes(Primary);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(Primary, bytes);
        var corrupt = await Service.FindCategoriesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.Corrupt, corrupt.Status);
        Assert.Null(corrupt.Snapshot);
        Assert.Empty(corrupt.Categories);
        var corruptPage = await Service.ReadCategoryPageAsync(Entry(), Mount, Inventory, VolumeFileClass.Documents);
        Assert.Equal(VolumeFileIndexStatus.Corrupt, corruptPage.Status);
        Assert.Null(corruptPage.Snapshot);
        Assert.Empty(corruptPage.Matches);
        Assert.Equal(0L, corruptPage.TotalMatches);
    }

    [Fact]
    public async Task LargestFilesKeepsExactTop100AcrossWholeSnapshotWithOrdinalTies()
    {
        var records = Enumerable.Range(0, 900).Select(n => FileRow($"small/{n:D4}.bin", n))
            .Concat(Enumerable.Range(0, 130).Reverse().Select(n => FileRow($"big/{n:D3}.bin", 10_000)))
            .Concat([DirectoryRow("folder"), FileRow("Zero", 0), FileRow("big/A.bin", 10_000),
                FileRow("big/a.bin", 10_000), FileRow("largest.bin", 99_999),
                FileRow("big/001.bin", 10_000)])
            .ToArray();
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, (await Save(records)).Status);
        var result = await Service.FindLargestFilesAsync(Entry(), Mount, Inventory);
        var second = await Service.FindLargestFilesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, result.Status);
        Assert.Equal(records.LongCount(r => r.Kind == VolumeTraversalEntryKind.File), result.ObservedFileRecords);
        Assert.Equal(100, result.Files.Count);
        Assert.Equal(records.Where(r => r.Kind == VolumeTraversalEntryKind.File)
            .OrderByDescending(r => r.LogicalBytes).ThenBy(r => r.RelativePath, StringComparer.Ordinal)
            .Take(100).Select(r => r.RelativePath), result.Files.Select(r => r.RelativePath));
        Assert.Equal("largest.bin", result.Files[0].RelativePath);
        Assert.Equal(2, result.Files.Count(r => r.RelativePath == "big/001.bin"));
        Assert.Equal(result.Snapshot, second.Snapshot);
        Assert.Equal(result.Files.ToArray(), second.Files.ToArray());
    }

    [Fact]
    public async Task LargestFilesRetainsPartialStatusZeroLengthAndExactCaseOrder()
    {
        var written = await Service.SaveAsync(Entry(), Mount, Inventory,
            Producer([DirectoryRow("folder"), FileRow("a", 9), FileRow("A", 9), FileRow("empty", 0)],
                VolumeTraversalEndReason.EntryLimit));
        Assert.Equal(VolumeFileIndexStatus.SavedPartial, written.Status);
        var result = await Service.FindLargestFilesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, result.Status);
        Assert.False(result.Snapshot!.Complete);
        Assert.Equal(3L, result.ObservedFileRecords);
        Assert.Equal(new[] { "A", "a", "empty" }, result.Files.Select(f => f.RelativePath));
        Assert.Equal<long?>(0, result.Files[^1].LogicalBytes);
    }

    [Fact]
    public async Task LargestFilesDoesNotPublishBeforeIntegrityAndFreshIdentityChecks()
    {
        await Save([FileRow("synthetic-large", 9)]);
        int reads = 0;
        var mismatch = await Service.FindLargestFilesAsync(Entry(), Mount,
            _ => new(DateTimeOffset.Now, [Entry(++reads == 1 ? VolumeA : VolumeB)], true));
        Assert.Equal(2, reads);
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, mismatch.Status);
        Assert.Empty(mismatch.Files);
        Assert.Null(mismatch.Snapshot);
        Assert.Equal(0L, mismatch.ObservedFileRecords);

        using var cts = new CancellationTokenSource();
        reads = 0;
        var cancelled = await Service.FindLargestFilesAsync(Entry(), Mount, token =>
        {
            if (++reads == 2) cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Inventory(token);
        }, cts.Token);
        Assert.Equal(2, reads);
        Assert.Equal(VolumeFileIndexStatus.Cancelled, cancelled.Status);
        Assert.Null(cancelled.Snapshot);
        Assert.Empty(cancelled.Files);
        Assert.Equal(0L, cancelled.ObservedFileRecords);

        var bytes = File.ReadAllBytes(Primary);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(Primary, bytes);
        var corrupt = await Service.FindLargestFilesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.Corrupt, corrupt.Status);
        Assert.Null(corrupt.Snapshot);
        Assert.Empty(corrupt.Files);
        Assert.Equal(0L, corrupt.ObservedFileRecords);
    }

    [Fact]
    public async Task LargestFilesDistinguishesEmptySnapshotFromNoSnapshot()
    {
        var missing = await Service.FindLargestFilesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.Empty, missing.Status);
        Assert.Null(missing.Snapshot);
        await Save([DirectoryRow("folder")]);
        var folders = await Service.FindLargestFilesAsync(Entry(), Mount, Inventory);
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, folders.Status);
        Assert.NotNull(folders.Snapshot);
        Assert.Empty(folders.Files);
        Assert.Equal(0L, folders.ObservedFileRecords);
    }

    [Fact]
    public async Task PersistsOnlyCanonicalRelativePathsAndLogicalMetadataAndReturnsBoundedMatches()
    {
        var entries = new[] { DirectoryRow("Folder"), FileRow(@"Folder\Item.txt", 12), FileRow("Folder/Second.txt", 30) };
        var saved = await Save(entries);
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, saved.Status);
        Assert.Equal(3L, saved.Snapshot!.Records);
        Assert.False(File.Exists(Pending));

        var result = await Search("folder", maxResults: 2);
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, result.Status);
        Assert.Equal(3L, result.TotalMatches);
        Assert.True(result.MoreMatches);
        Assert.Equal(2, result.Matches.Count);
        Assert.Equal("Folder", result.Matches[0].RelativePath);
        Assert.Null(result.Matches[0].LogicalBytes);
        Assert.Equal("Folder/Item.txt", result.Matches[1].RelativePath);
        Assert.Equal<long?>(12, result.Matches[1].LogicalBytes);
        // No root, volume label, source, physical/file identity or timestamps from records.
        string payload = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Primary));
        Assert.DoesNotContain("private-file-id", payload);
        Assert.DoesNotContain("Private volume label", payload);
        Assert.DoesNotContain("/private/source", payload);
        Assert.DoesNotContain(VolumeA, payload);
    }

    [Fact]
    public async Task StreamingProducerAndSearchKeepOnlyBoundedResultPage()
    {
        const int count = 10_000;
        var written = await Service.SaveAsync(Entry(), Mount, Inventory, async (consume, token) =>
        {
            for (int i = 0; i < count; i++) await consume(FileRow($"test/{i}.bin", i), token);
            return new VolumeTraversalSummary(VolumeTraversalEndReason.Exhausted, count, count, 1,
                (long)count * (count - 1) / 2, 0, 0, 0, 0, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        });
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, written.Status);
        Assert.Equal((long)count, written.Snapshot!.Records);
        var page = await Search(".bin", 5);
        Assert.Equal((long)count, page.TotalMatches);
        Assert.Equal(5, page.Matches.Count);
        Assert.True(page.MoreMatches);
    }

    [Fact]
    public async Task NormalBoundedTraversalCanPublishAnExplicitPartialSnapshot()
    {
        var result = await Service.SaveAsync(Entry(), Mount, Inventory,
            Producer([FileRow("one.bin", 50)], VolumeTraversalEndReason.EntryLimit));
        Assert.Equal(VolumeFileIndexStatus.SavedPartial, result.Status);
        var read = await Search("one.bin");
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, read.Status);
        Assert.False(read.Snapshot!.Complete);
        Assert.Equal(VolumeTraversalEndReason.EntryLimit, read.Snapshot.EndReason);
        Assert.Single(read.Matches);
    }

    [Fact]
    public async Task UnavailableEntriesMakeEvenExhaustedTraversalPartial()
    {
        var result = await Service.SaveAsync(Entry(), Mount, Inventory,
            Producer([FileRow("one.bin", 1)], unavailable: 1));
        Assert.Equal(VolumeFileIndexStatus.SavedPartial, result.Status);
        Assert.Equal(VolumeTraversalEndReason.Exhausted, result.Snapshot!.EndReason);
        Assert.False(result.Snapshot.Complete);
    }

    [Fact]
    public async Task CancellationPreservesPriorSnapshotAndNeverPublishesIntermediateEntries()
    {
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, (await Save([FileRow("old", 3)])).Status);
        byte[] before = File.ReadAllBytes(Primary);
        using var cts = new CancellationTokenSource();
        var interrupted = await Service.SaveAsync(Entry(), Mount, Inventory, async (consume, token) =>
        {
            var entry = FileRow("new", 99);
            await consume(entry, token);
            Assert.Equal(before, File.ReadAllBytes(Primary));
            cts.Cancel();
            return Summary([entry]);
        }, cancellationToken: cts.Token);
        Assert.Equal(VolumeFileIndexStatus.Cancelled, interrupted.Status);
        Assert.Equal(before, File.ReadAllBytes(Primary));
        Assert.False(File.Exists(Pending));
        Assert.Equal("old", Assert.Single((await Search()).Matches).RelativePath);
    }

    [Fact]
    public async Task IndexRecordByteAndPathLimitsFailWithoutReplacingPriorSnapshot()
    {
        await Save([FileRow("old", 1)]);
        var before = File.ReadAllBytes(Primary);
        Assert.Equal(VolumeFileIndexStatus.LimitReached, (await Save(
            [FileRow("new1", 1), FileRow("new2", 2)], new(MaxRecords: 1))).Status);
        Assert.Equal(VolumeFileIndexStatus.LimitReached, (await Save(
            [FileRow(new string('a', 100), 0)], new(MaxBytes: 128))).Status);
        Assert.Equal(VolumeFileIndexStatus.LimitReached, (await Save(
            [FileRow("nested/item", 0)], new(MaxRelativePathBytes: 4))).Status);
        Assert.Equal(before, File.ReadAllBytes(Primary));
        Assert.False(File.Exists(Pending));
    }

    [Fact]
    public async Task ReidentificationStricterThanDriveLetterAndRecheckedBeforePublishAndRead()
    {
        await Save([FileRow("old", 1)]);
        var before = File.ReadAllBytes(Primary);
        int reads = 0;
        VolumeInventorySnapshot Replaced(CancellationToken _) =>
            new(DateTimeOffset.Now, [Entry(++reads == 1 ? VolumeA : VolumeB)], true);
        var failed = await Service.SaveAsync(Entry(), Mount, Replaced, Producer([FileRow("new", 2)]));
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, failed.Status);
        Assert.Equal(2, reads);
        Assert.Equal(before, File.ReadAllBytes(Primary));

        reads = 0;
        var search = await Service.SearchAsync(Entry(), Mount, Replaced, "");
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, search.Status);
        Assert.Empty(search.Matches);

        var wrong = await Service.SearchAsync(Entry(VolumeB), Mount,
            _ => new(DateTimeOffset.Now, [Entry(VolumeB)], true), "");
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, wrong.Status);
        Assert.Empty(wrong.Matches);
    }

    [Fact]
    public async Task UnknownOrAmbiguousIdentityDoesNotStartProducer()
    {
        bool called = false;
        Task<VolumeTraversalSummary> Unexpected(Func<VolumeTraversalEntry, CancellationToken, ValueTask> _, CancellationToken __)
        { called = true; throw new InvalidOperationException(); }
        var unresolved = await Service.SaveAsync(Entry("42"), Mount, Inventory, Unexpected);
        Assert.Equal(VolumeFileIndexStatus.IdentityUnavailable, unresolved.Status);
        var stale = await Service.SaveAsync(Entry(), Mount,
            _ => new(DateTimeOffset.Now.AddMinutes(-5), [Entry()], true), Unexpected);
        Assert.Equal(VolumeFileIndexStatus.IdentityUnavailable, stale.Status);
        var ambiguous = await Service.SaveAsync(Entry(), Mount,
            _ => new(DateTimeOffset.Now, [Entry(), Entry(VolumeB)], true), Unexpected);
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, ambiguous.Status);
        Assert.False(called);
        Assert.False(File.Exists(Primary));
    }

    [Fact]
    public async Task UnsafePathAndUncertainBoundaryDoNotPublishAndNeverTouchOldSnapshot()
    {
        await Save([FileRow("old", 1)]);
        var before = File.ReadAllBytes(Primary);
        Assert.Equal(VolumeFileIndexStatus.Unavailable, (await Save([FileRow(@"..\outside", 9)])).Status);
        var boundary = await Service.SaveAsync(Entry(), Mount, Inventory,
            Producer([FileRow("partial", 1)], VolumeTraversalEndReason.BoundaryUnavailable));
        Assert.Equal(VolumeFileIndexStatus.Unavailable, boundary.Status);
        Assert.Equal(before, File.ReadAllBytes(Primary));
    }

    [Fact]
    public async Task StalePendingIsNotPublishedOrDeletedAndConcurrentWriterIsBlocked()
    {
        await Save([FileRow("old", 1)]);
        var old = File.ReadAllBytes(Primary);
        byte[] orphan = [1, 2, 3];
        File.WriteAllBytes(Pending, orphan);
        Assert.Equal(VolumeFileIndexStatus.RecoveryRequired, (await Save([FileRow("new", 2)])).Status);
        Assert.Equal(orphan, File.ReadAllBytes(Pending));
        Assert.Equal(old, File.ReadAllBytes(Primary));
        Assert.Equal("old", Assert.Single((await Search()).Matches).RelativePath);
        File.Delete(Pending);

        using var lease = new FileStream(Primary + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(VolumeFileIndexStatus.Busy, (await Save([FileRow("new", 2)])).Status);
        Assert.Equal(VolumeFileIndexStatus.Busy, (await Search()).Status);
    }

    [Fact]
    public async Task CorruptOrOversizedRecordLengthNeverLeaksPartiallyReadMatches()
    {
        await Save([FileRow("one", 1), FileRow("two", 2)]);
        byte[] bytes = File.ReadAllBytes(Primary);
        File.WriteAllBytes(Primary, bytes[..^1]); // truncated integrity trailer
        var truncated = await Search();
        Assert.Equal(VolumeFileIndexStatus.Corrupt, truncated.Status);
        Assert.Empty(truncated.Matches);

        bytes[41] = 0xFF; bytes[42] = 0xFF; bytes[43] = 0xFF; bytes[44] = 0x7F;
        File.WriteAllBytes(Primary, bytes); // 2 GiB purported first path length
        var invalid = await Search();
        Assert.Equal(VolumeFileIndexStatus.Corrupt, invalid.Status);
        Assert.Empty(invalid.Matches);
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"C:\absolute")]
    [InlineData(@"\absolute")]
    [InlineData("../outside")]
    [InlineData("a/../outside")]
    [InlineData("a//b")]
    [InlineData("a/./b")]
    [InlineData("a/b:stream")]
    [InlineData("a/b.")]
    [InlineData("a/b ")]
    [InlineData("a/NUL.txt")]
    [InlineData("a/COM1")]
    [InlineData("a/CONOUT$")]
    [InlineData("a/\nsecret")]
    public void UnsafeRelativePathsAreRejected(string path) =>
        Assert.False(VolumeFileIndexService.TryNormalizeRelativePath(path, out _));

    [Fact]
    public void RelativePathsNormalizeSeparatorsWithoutResolvingAgainstDisk()
    {
        Assert.True(VolumeFileIndexService.TryNormalizeRelativePath(@"Folder\файл.txt", out var path));
        Assert.Equal("Folder/файл.txt", path);
    }

    [Fact]
    public async Task SearchPageReturnsStableBoundedOffsetsAndExactMatchCount()
    {
        await Save(Enumerable.Range(0, 7).Select(n => FileRow($"item-{n}.bin", n)).ToArray());
        var first = await Service.SearchPageAsync(Entry(), Mount, Inventory, ".bin", 3, 0);
        var next = await Service.SearchPageAsync(Entry(), Mount, Inventory, ".bin", 3, 3);
        var last = await Service.SearchPageAsync(Entry(), Mount, Inventory, ".bin", 3, 6);
        var beyond = await Service.SearchPageAsync(Entry(), Mount, Inventory, ".bin", 3, 7);
        Assert.Equal(new[] { "item-0.bin", "item-1.bin", "item-2.bin" }, first.Matches.Select(x => x.RelativePath));
        Assert.Equal(new[] { "item-3.bin", "item-4.bin", "item-5.bin" }, next.Matches.Select(x => x.RelativePath));
        Assert.Equal("item-6.bin", Assert.Single(last.Matches).RelativePath);
        Assert.Equal(7L, beyond.TotalMatches);
        Assert.Empty(beyond.Matches);
        Assert.True(next.MoreMatches);
        Assert.False(last.MoreMatches);
        Assert.False(beyond.MoreMatches);
        Assert.Equal(3L, next.Offset);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        { _ = Service.SearchPageAsync(Entry(), Mount, Inventory, "", 3, -1); });
    }

    [Fact]
    public async Task ExclusionCountIsPersistedAsPartialAndLegacyV1StillReads()
    {
        var row = FileRow("public.txt", 1);
        var written = await Service.SaveAsync(Entry(), Mount, Inventory, async (consume, token) =>
        {
            await consume(row, token);
            return Summary([row]) with { ExaminedEntries = 2, SkippedExcludedDirectories = 1 };
        });
        Assert.Equal(VolumeFileIndexStatus.SavedPartial, written.Status);
        Assert.Equal<long?>(1L, written.Snapshot!.SkippedExcludedDirectories);
        var searched = await Search();
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, searched.Status);
        Assert.Equal<long?>(1L, searched.Snapshot!.SkippedExcludedDirectories);

        // Manufacture the previous v1 framing from the same synthetic snapshot:
        // remove the new 8-byte count immediately before timestamp+digest.
        var v2 = File.ReadAllBytes(Primary);
        int start = v2.Length - 48;
        byte[] v1Body = v2[..start].Concat(v2[(start + 8)..^32]).ToArray();
        "DPFI0001"u8.CopyTo(v1Body);
        File.WriteAllBytes(Primary, v1Body.Concat(System.Security.Cryptography.SHA256.HashData(v1Body)).ToArray());
        var legacy = await Search();
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, legacy.Status);
        Assert.Null(legacy.Snapshot!.SkippedExcludedDirectories);
        Assert.Equal("public.txt", Assert.Single(legacy.Matches).RelativePath);
    }

    [Fact]
    public void PlanUsesVerifiedVolumeKeyNotDriveLetterForDirectoryExclusion()
    {
        var alias = Entry() with { MountPaths = [@"C:\", @"D:\"] };
        var snapshot = new VolumeInventorySnapshot(DateTimeOffset.Now, [alias], true);
        Assert.True(VolumeFileIndexService.TryPlan(alias, @"C:\", @"D:\Long Name\file-index",
            snapshot, out var plan));
        Assert.Equal(@"C:\Long Name\file-index", plan!.ExcludedDirectory);
        Assert.Equal(plan.SelectedKey, plan.DataKey);

        var distinct = new VolumeInventorySnapshot(DateTimeOffset.Now,
            [Entry(), Entry(VolumeB, @"D:\")], true);
        Assert.True(VolumeFileIndexService.TryPlan(Entry(), Mount, @"D:\Data\file-index",
            distinct, out var other));
        Assert.Null(other!.ExcludedDirectory);
        Assert.NotEqual(other.SelectedKey, other.DataKey);
        Assert.False(VolumeFileIndexService.TryPlan(Entry(), @"C:\Folder", @"D:\Data\file-index",
            distinct, out _));
        Assert.False(VolumeFileIndexService.TryPlan(Entry(), Mount, @"D:\", distinct, out _));
        Assert.False(VolumeFileIndexService.TryPlan(Entry(), Mount, @"E:\Data\file-index", distinct, out _));
        Assert.False(VolumeFileIndexService.TryPlan(Entry(VolumeB), Mount, @"D:\Data\file-index", distinct, out _));
        Assert.False(VolumeFileIndexService.TryPlan(Entry(), Mount, @"D:\Data\file-index",
            distinct with { Complete = false }, out _));
        Assert.False(VolumeFileIndexService.TryPlan(Entry(), Mount, @"D:\Data\file-index",
            new(DateTimeOffset.Now, [Entry(), Entry(VolumeB, @"D:\"), Entry(VolumeA, @"D:\")], true), out _));
    }

    [Fact]
    public async Task NoOptInDoesNotTouchStorageOrStartRealTraversal()
    {
        var denied = await Service.BuildFromVolumeAsync(Entry(), Mount, consentToPersistRelativePaths: false);
        Assert.Equal(VolumeFileIndexStatus.ConsentRequired, denied.Status);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task ConfirmedClearOnlyRemovesRecognizableDedicatedFilesAndLeavesForeignFiles()
    {
        string dedicated = Path.Combine(_directory, "file-index");
        Directory.CreateDirectory(dedicated);
        var service = VolumeFileIndexService.FromDataDirectory(dedicated);
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, (await service.SaveAsync(
            Entry(), Mount, Inventory, Producer([FileRow("synthetic", 1)]))).Status);
        string primary = Path.Combine(dedicated, "volume-file-index.v1");
        string pending = primary + ".pending";
        string sentinel = Path.Combine(dedicated, "user.txt");
        File.WriteAllText(sentinel, "not part of the index");
        Assert.Equal(VolumeFileIndexStatus.ConsentRequired, (await service.ClearAsync(false)).Status);
        Assert.True(File.Exists(primary));

        File.WriteAllBytes(pending, [1, 2, 3]);
        Assert.Equal(VolumeFileIndexStatus.RecoveryRequired, (await service.ClearAsync(true)).Status);
        Assert.True(File.Exists(primary));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(pending));

        File.Copy(primary, pending, overwrite: true);
        Assert.Equal(VolumeFileIndexStatus.Cleared, (await service.ClearAsync(true)).Status);
        Assert.False(File.Exists(primary));
        Assert.False(File.Exists(pending));
        Assert.Equal("not part of the index", File.ReadAllText(sentinel));
        Assert.True(File.Exists(primary + ".lock"));
        Assert.Equal(VolumeFileIndexStatus.Empty, (await service.ClearAsync(true)).Status);
    }

    [Fact]
    public async Task PinnedBaselineComparesOnlyObservedNamesAndLogicalMetadataWithoutRescan()
    {
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, (await Save([
            DirectoryRow("photos"), FileRow("photos/old.png", 9),
            FileRow("photos/growing.png", 5), FileRow("photos/Same.txt", 3)
        ])).Status);
        string baseline = Primary + ".baseline";
        Assert.Equal(VolumeFileIndexStatus.ConsentRequired,
            (await Service.PinBaselineAsync(Entry(), Mount, Inventory, false)).Status);
        Assert.False(File.Exists(baseline));
        var pin = await Service.PinBaselineAsync(Entry(), Mount, Inventory, true);
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, pin.Status);
        byte[] retained = File.ReadAllBytes(baseline);
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, (await Save([
            DirectoryRow("photos"), FileRow("photos/new.png", 11),
            FileRow("photos/growing.png", 15), FileRow("photos/Same.txt", 3)
        ])).Status);
        var result = await Service.CompareBaselineAsync(Entry(), Mount, Inventory, 30);
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete, result.Status);
        Assert.True(result.CompleteCoverage);
        Assert.Equal(1L, result.OnlyBefore);
        Assert.Equal(1L, result.OnlyAfter);
        Assert.Equal(1L, result.Changed);
        Assert.Equal("photos/old.png", Assert.Single(result.Changes!, r => r.Change == VolumeFileIndexChangeKind.OnlyBefore).RelativePath);
        Assert.Equal("photos/new.png", Assert.Single(result.Changes!, r => r.Change == VolumeFileIndexChangeKind.OnlyAfter).RelativePath);
        Assert.Equal("photos/growing.png", Assert.Single(result.Changes!, r => r.Change == VolumeFileIndexChangeKind.SizeOrKindChanged).RelativePath);
        var growth = Assert.Single(result.FolderChanges!);
        Assert.Equal("photos", growth.Folder);
        Assert.Equal(17L, growth.BeforeLogicalBytes);
        Assert.Equal(29L, growth.AfterLogicalBytes);
        Assert.Equal(12L, growth.Delta);
        Assert.Equal(pin.Snapshot, result.Baseline);
        Assert.Equal(retained, File.ReadAllBytes(baseline));
    }

    [Fact]
    public async Task ComparisonDoesNotTreatPartialCoverageOrCaseSensitiveNamesAsDeletionOrIdentity()
    {
        Assert.Equal(VolumeFileIndexStatus.SavedComplete, (await Save([
            FileRow("folder/A", 9), FileRow("folder/a", 4)
        ])).Status);
        await Service.PinBaselineAsync(Entry(), Mount, Inventory, true);
        Assert.Equal(VolumeFileIndexStatus.SavedPartial,
            (await Service.SaveAsync(Entry(), Mount, Inventory, Producer([
                FileRow("folder/A", 9), DirectoryRow("folder/a")
            ], VolumeTraversalEndReason.EntryLimit))).Status);
        var partial = await Service.CompareBaselineAsync(Entry(), Mount, Inventory, 7);
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, partial.Status);
        Assert.False(partial.CompleteCoverage);
        Assert.Equal(1L, partial.Changed);
        Assert.Equal("folder/a", Assert.Single(partial.Changes!).RelativePath);
        Assert.Equal(0L, partial.OnlyBefore);
        Assert.Equal(0L, partial.OnlyAfter);
        Assert.Equal(-4L, Assert.Single(partial.FolderChanges!).Delta);
    }

    [Fact]
    public async Task ComparisonRefusesDifferentVolumeCorruptionAmbiguousPathsAndCancellation()
    {
        await Save([FileRow("same", 1)]);
        await Service.PinBaselineAsync(Entry(), Mount, Inventory, true);
        var other = Entry(VolumeB);
        VolumeInventorySnapshot OtherInventory(CancellationToken _) => new(DateTimeOffset.Now, [other], true);
        await Service.SaveAsync(other, Mount, OtherInventory, Producer([FileRow("same", 2)]));
        var mismatch = await Service.CompareBaselineAsync(other, Mount, OtherInventory, 30);
        Assert.Equal(VolumeFileIndexStatus.VolumeMismatch, mismatch.Status);
        Assert.Null(mismatch.Changes);
        await Save([FileRow("same", 2), FileRow("same", 3)]);
        var ambiguous = await Service.CompareBaselineAsync(Entry(), Mount, Inventory, 30);
        Assert.Equal(VolumeFileIndexStatus.Corrupt, ambiguous.Status);
        Assert.Null(ambiguous.Changes);
        await Save([FileRow("same", 2)]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(VolumeFileIndexStatus.Cancelled,
            (await Service.CompareBaselineAsync(Entry(), Mount, Inventory, 30, cts.Token)).Status);
        string baseline = Primary + ".baseline";
        byte[] corrupted = File.ReadAllBytes(baseline);
        corrupted[^1] ^= 1;
        File.WriteAllBytes(baseline, corrupted);
        Assert.Equal(VolumeFileIndexStatus.Corrupt,
            (await Service.CompareBaselineAsync(Entry(), Mount, Inventory, 90)).Status);
    }

    [Fact]
    public async Task ComparisonHonorsSelectedAgeWithoutDeletingBaseline()
    {
        await Save([FileRow("same", 1)]);
        await Service.PinBaselineAsync(Entry(), Mount, Inventory, true);
        string baseline = Primary + ".baseline";
        byte[] aged = File.ReadAllBytes(baseline);
        // DPFI0002: последние восемь проверяемых байтов перед SHA-256 — время UTC снимка.
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(
            aged.AsSpan(aged.Length - 40, 8), DateTimeOffset.UtcNow.AddDays(-8).ToUnixTimeMilliseconds());
        System.Security.Cryptography.SHA256.HashData(aged.AsSpan(0, aged.Length - 32))
            .AsSpan().CopyTo(aged.AsSpan(aged.Length - 32));
        File.WriteAllBytes(baseline, aged);
        Assert.Equal(VolumeFileIndexStatus.SnapshotChanged,
            (await Service.CompareBaselineAsync(Entry(), Mount, Inventory, 7)).Status);
        Assert.Equal(VolumeFileIndexStatus.AvailableComplete,
            (await Service.CompareBaselineAsync(Entry(), Mount, Inventory, 30)).Status);
        Assert.Equal(aged, File.ReadAllBytes(baseline));
    }

    [Fact]
    public async Task BaselineRecoveryAndExplicitClearPreserveForeignFilesAndDoNotTouchCurrentOnFailure()
    {
        string dedicated = Path.Combine(_directory, "file-index");
        Directory.CreateDirectory(dedicated);
        var service = VolumeFileIndexService.FromDataDirectory(dedicated);
        await service.SaveAsync(Entry(), Mount, Inventory, Producer([FileRow("one", 1)]));
        await service.PinBaselineAsync(Entry(), Mount, Inventory, true);
        string primary = Path.Combine(dedicated, "volume-file-index.v1");
        string baseline = primary + ".baseline";
        byte[] before = File.ReadAllBytes(baseline);
        string pending = baseline + ".pending";
        File.WriteAllText(pending, "foreign");
        await service.SaveAsync(Entry(), Mount, Inventory, Producer([FileRow("two", 2)]));
        Assert.Equal(VolumeFileIndexStatus.RecoveryRequired,
            (await service.PinBaselineAsync(Entry(), Mount, Inventory, true)).Status);
        Assert.Equal(before, File.ReadAllBytes(baseline));
        Assert.Equal(VolumeFileIndexStatus.RecoveryRequired, (await service.ClearAsync(true)).Status);
        Assert.Equal("foreign", File.ReadAllText(pending));
        Assert.True(File.Exists(primary));
        File.Copy(baseline, pending, true);
        Assert.Equal(VolumeFileIndexStatus.Cleared, (await service.ClearAsync(true)).Status);
        Assert.False(File.Exists(primary));
        Assert.False(File.Exists(baseline));
        Assert.False(File.Exists(pending));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
