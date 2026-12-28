using Xunit;

namespace Cleaner.Tests;

public sealed class VolumeIndexReviewAdviceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "DiskPulse-review-" + Guid.NewGuid().ToString("N"));
    private const string Root = @"C:\";
    private const string Volume = @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\";
    public VolumeIndexReviewAdviceTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private VolumeFileIndexService Service => VolumeFileIndexService.FromDataDirectory(_directory);
    private static VolumeInventoryEntry Entry() => new(Volume, [Root], "test", "NTFS",
        VolumeInventoryKind.Fixed, VolumeInventoryAvailability.Available, 100000, 500, 500, "/fixture");
    private static VolumeInventorySnapshot Inventory(CancellationToken _) => new(DateTimeOffset.Now, [Entry()], true);
    private static VolumeTraversalEntry FileRow(string path, long length) =>
        new(path, VolumeTraversalEntryKind.File, length, null, null, null, DateTimeOffset.UtcNow);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExistingSnapshotCategoryQueryProducesActionableConservativeReview(bool complete)
    {
        // Только синтетические записи метаданных, файлы по этим именам не создаются.
        VolumeTraversalEntry[] rows =
        [
            FileRow("Windows/system.LOG", 400),
            FileRow("movies/m.mp4", 300),
            FileRow("project/.git/important", 200),
            FileRow("private/personal.pdf", 99),
            FileRow("app/.cache/cache.bin", 50),
            FileRow("records/current.log", 40),
            FileRow("backups/only.bak", 20),
            FileRow("random/stuff.unknown", 10)
        ];
        var service = Service;
        var written = await service.SaveAsync(Entry(), Root, Inventory, async (consume, token) =>
        {
            foreach (var row in rows) await consume(row, token);
            return new VolumeTraversalSummary(complete ? VolumeTraversalEndReason.Exhausted : VolumeTraversalEndReason.EntryLimit,
                rows.Length, rows.Length, 1, rows.Sum(r => r.LogicalBytes ?? 0), 0, 0, 0, 0, false,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        });
        Assert.Equal(complete ? VolumeFileIndexStatus.SavedComplete : VolumeFileIndexStatus.SavedPartial, written.Status);
        var categories = await service.FindCategoriesAsync(Entry(), Root, Inventory);
        var advice = VolumeIndexReviewAdvice.Build(categories);
        Assert.True(advice.Available);
        Assert.Equal(complete, advice.CompleteCoverage);
        Assert.Equal(!complete, advice.RankingLimited);
        Assert.Equal(new[]
        {
            VolumeFileClass.SystemLocation, VolumeFileClass.Video, VolumeFileClass.DevelopmentLocation,
            VolumeFileClass.CacheLocation, VolumeFileClass.TemporaryOrLogType, VolumeFileClass.BackupType
        }, advice.Items.Select(x => x.Observed.Class));
        Assert.Equal(new[]
        {
            VolumeReviewRisk.High, VolumeReviewRisk.High, VolumeReviewRisk.High,
            VolumeReviewRisk.Caution, VolumeReviewRisk.Caution, VolumeReviewRisk.High
        }, advice.Items.Select(x => x.Risk));
        Assert.All(advice.Items, item => Assert.Null(item.ReclaimablePhysicalBytes));

        // Ссылка карточки ведёт в тот же существующий read-only список категории
        // проверенного снимка; лог-файл Windows не становится рекомендацией кэш/лог.
        var cache = advice.Items.Single(x => x.Reason == VolumeReviewReason.CacheLocation);
        var page = await service.ReadCategoryPageAsync(Entry(), Root, Inventory, cache.Observed.Class);
        Assert.Equal(categories.Snapshot, page.Snapshot);
        Assert.Equal("app/.cache/cache.bin", Assert.Single(page.Matches).RelativePath);
        Assert.Equal(50L, cache.Observed.LogicalBytesByName);
    }

    private static VolumeFileIndexDescriptor Snapshot() =>
        new(new string('a', 64), 100, VolumeTraversalEndReason.Exhausted, true, DateTimeOffset.UtcNow)
        { SnapshotChecksum = new string('b', 64) };

    [Fact]
    public void UnknownSizesOverflowAndUnknownPurposeAreNotFalsePrecision()
    {
        var result = new VolumeFileIndexCategoryResult(VolumeFileIndexStatus.AvailableComplete, Snapshot(),
        [
            new(VolumeFileClass.Unknown, 5, 0, 0, false),
            new(VolumeFileClass.VirtualDisk, 2, 2, long.MaxValue, true),
            new(VolumeFileClass.Other, 1, 1, 5, false)
        ]);
        var advice = VolumeIndexReviewAdvice.Build(result);
        Assert.True(advice.Available);
        Assert.True(advice.RankingLimited);
        Assert.Equal(2, advice.Items.Count);
        Assert.True(advice.Items[0].Observed.LogicalSizeOverflow);
        Assert.Equal(VolumeReviewRisk.High, advice.Items[0].Risk);
        Assert.Equal(VolumeReviewRisk.Unassessed, advice.Items[1].Risk);
        Assert.All(advice.Items, item => Assert.Null(item.ReclaimablePhysicalBytes));
    }

    [Fact]
    public void InconsistentCategoryDataAndUnverifiedSnapshotFailClosed()
    {
        var snapshot = Snapshot();
        foreach (var result in new[]
        {
            new VolumeFileIndexCategoryResult(VolumeFileIndexStatus.AvailableComplete, snapshot with { SnapshotChecksum = null },
                [new(VolumeFileClass.CacheLocation, 1, 1, 20, false)]),
            new VolumeFileIndexCategoryResult(VolumeFileIndexStatus.AvailableComplete, snapshot,
                [new(VolumeFileClass.CacheLocation, 1, 1, 20, false), new(VolumeFileClass.CacheLocation, 1, 1, 20, false)]),
            new VolumeFileIndexCategoryResult(VolumeFileIndexStatus.AvailableComplete, snapshot,
                [new(VolumeFileClass.CacheLocation, 1, 2, 20, false)]),
            new VolumeFileIndexCategoryResult(VolumeFileIndexStatus.AvailableComplete, snapshot,
                [new(VolumeFileClass.BackupType, 100, 100, 10, true)]),
            new VolumeFileIndexCategoryResult(VolumeFileIndexStatus.AvailableComplete, snapshot,
                [new(VolumeFileClass.BackupType, 101, 100, 10, false)]),
            VolumeFileIndexCategoryResult.Unavailable(VolumeFileIndexStatus.Cancelled)
        })
        {
            var advice = VolumeIndexReviewAdvice.Build(result);
            Assert.False(advice.Available);
            Assert.Empty(advice.Items);
        }
    }

    [Fact]
    public void ZeroBytesAndUnknownLengthAreNotRecommendedByArtificialSize()
    {
        var result = new VolumeFileIndexCategoryResult(VolumeFileIndexStatus.AvailableComplete, Snapshot(),
            [new(VolumeFileClass.Unknown, 1, 0, 0, false), new(VolumeFileClass.CacheLocation, 1, 1, 0, false)]);
        var advice = VolumeIndexReviewAdvice.Build(result);
        Assert.True(advice.Available);
        Assert.True(advice.RankingLimited);
        Assert.Empty(advice.Items);
    }
}
