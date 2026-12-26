using Cleaner;
using Xunit;

namespace Cleaner.Tests;

public sealed class VolumeAnalysisServiceTests
{
    private static VolumeTraversalEntry File(string relative, long? bytes, string? identity = null) =>
        new(relative, VolumeTraversalEntryKind.File, bytes, null, identity, null, DateTimeOffset.UtcNow);

    private static VolumeTraversalEntry Dir(string relative) =>
        new(relative, VolumeTraversalEntryKind.Directory, null, null, null, null, DateTimeOffset.UtcNow);

    private static VolumeTraversalSummary Summary(long files = 0, long bytes = 0,
        VolumeTraversalEndReason reason = VolumeTraversalEndReason.Exhausted,
        long unavailable = 0, bool overflow = false) =>
        new(reason, files, files, 1, bytes, 0, 0, unavailable, 0, overflow,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    [Fact]
    public void Analysis_ClassifiesEachLogicalNameExactlyOnceAndDoesNotDeduplicateAsPhysicalBytes()
    {
        var a = new VolumeAnalysisAccumulator();
        a.Observe(Dir("Windows"));
        a.Observe(File(Path.Combine("Windows", "a.jpg"), 20));
        a.Observe(Dir("Program Files"));
        a.Observe(File(Path.Combine("Program Files", "a.pdf"), 30));
        a.Observe(Dir("project"));
        a.Observe(Dir(Path.Combine("project", "node_modules")));
        a.Observe(File(Path.Combine("project", "node_modules", "a.png"), 40));
        a.Observe(File(Path.Combine("project", "a.png"), 12, "same-hard-link-id"));
        a.Observe(File("second.png", 12, "same-hard-link-id"));
        a.Observe(File("book.pdf", 4));
        a.Observe(File("video.mp4", 5));
        a.Observe(File("music.mp3", 6));
        a.Observe(File("archive.tar.gz", 7));
        a.Observe(File("trace.LOG", 8));
        a.Observe(File("no_extension", 9));
        a.Observe(File("unknown.pdf", null));

        var result = a.Finish(Summary(12, 153));
        var categories = result.Categories.ToDictionary(c => c.Class);
        Assert.Equal(12L, categories.Values.Sum(c => c.ObservedFiles));
        Assert.Equal(11L, categories.Values.Sum(c => c.KnownLogicalFiles));
        Assert.Equal(153L, categories.Values.Sum(c => c.LogicalBytesByName));
        Assert.Equal(20L, categories[VolumeFileClass.SystemLocation].LogicalBytesByName);
        Assert.Equal(30L, categories[VolumeFileClass.ApplicationLocation].LogicalBytesByName);
        Assert.Equal(40L, categories[VolumeFileClass.DevelopmentLocation].LogicalBytesByName);
        Assert.Equal(24L, categories[VolumeFileClass.Images].LogicalBytesByName);
        Assert.Equal(1L, categories[VolumeFileClass.Unknown].ObservedFiles);
        Assert.Equal(0L, categories[VolumeFileClass.Unknown].KnownLogicalFiles);
        Assert.Equal(1L, result.UnknownLogicalFiles);
        Assert.Null(result.AllocatedBytes);
        Assert.True(result.IsPartial);
        Assert.Equal(11, result.LargestFiles.Count);
        Assert.DoesNotContain(result.LargestFiles, f => f.RelativePath == "unknown.pdf");
        Assert.Equal(2, result.LargestFiles.Count(f => f.LogicalBytesByName == 12));
    }

    [Theory]
    [InlineData("Program Files/Steam/steamapps/common/game/save.dat", VolumeFileClass.GameLocation)]
    [InlineData("SteamLibrary/steamapps/workshop/content/mod.zip", VolumeFileClass.GameLocation)]
    [InlineData("Windows/steamapps/common/file.bin", VolumeFileClass.SystemLocation)]
    [InlineData("Program Files/project/.git/objects/file.bin", VolumeFileClass.DevelopmentLocation)]
    [InlineData("project/node_modules/.cache/a.png", VolumeFileClass.DevelopmentLocation)]
    [InlineData("home/.cache/image.png", VolumeFileClass.CacheLocation)]
    [InlineData("home/.npm/_cacache/index", VolumeFileClass.CacheLocation)]
    [InlineData("home/steamapps-backup/common/file.bin", VolumeFileClass.Other)]
    [InlineData("home/.cache-notes/file.pdf", VolumeFileClass.Documents)]
    [InlineData("design/part.STEP", VolumeFileClass.CadModel)]
    [InlineData("project/Program.cs", VolumeFileClass.SourceCode)]
    [InlineData("machine/os.vhdx", VolumeFileClass.VirtualDisk)]
    [InlineData("data/item.sqlite3", VolumeFileClass.Database)]
    [InlineData("downloads/app.apk", VolumeFileClass.Installer)]
    [InlineData("backup/items.bak", VolumeFileClass.BackupType)]
    [InlineData("picture.jpeg", VolumeFileClass.Images)]
    [InlineData("file.iso", VolumeFileClass.Archives)]
    public void Analysis_AdditionalGroupsUseExplicitNamesAndExtensions(string relative, VolumeFileClass expected)
    {
        Assert.Equal(expected, VolumeAnalysisAccumulator.Classify(relative.Replace('/', Path.DirectorySeparatorChar)));
    }

    [Fact]
    public void Analysis_DoesNotMistakeLiteralLinuxBackslashForDirectorySeparator()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(VolumeFileClass.Other, VolumeAnalysisAccumulator.Classify(@"steamapps\common\file.bin"));
    }

    [Theory]
    [InlineData(0, VolumeFileAge.Under30Days)]
    [InlineData(29, VolumeFileAge.Under30Days)]
    [InlineData(30, VolumeFileAge.From30To89Days)]
    [InlineData(90, VolumeFileAge.From90To179Days)]
    [InlineData(180, VolumeFileAge.AtLeast180Days)]
    [InlineData(-1, VolumeFileAge.Unknown)]
    public void Analysis_AgeBoundariesUseObservationTime(int days, VolumeFileAge expected)
    {
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, VolumeAnalysisAccumulator.ClassifyAge(now.AddDays(-days), now));
        Assert.Equal(VolumeFileAge.Unknown, VolumeAnalysisAccumulator.ClassifyAge(null, now));
        Assert.Equal(VolumeFileAge.Unknown, VolumeAnalysisAccumulator.ClassifyAge(
            new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero), now));
    }

    [Fact]
    public void Analysis_AgeGroupingDoesNotAddToCategoryBytesOrInventUnknownSize()
    {
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var a = new VolumeAnalysisAccumulator();
        a.Observe(File("recent.txt", 5) with { LastWriteUtc = now.AddDays(-2), ObservedAtUtc = now });
        a.Observe(File("old.txt", 12) with { LastWriteUtc = now.AddDays(-180), ObservedAtUtc = now });
        a.Observe(File("unknown.txt", null) with { LastWriteUtc = now.AddDays(-180), ObservedAtUtc = now });
        a.Observe(File("future.txt", 10) with { LastWriteUtc = now.AddDays(1), ObservedAtUtc = now });
        var result = a.Finish(Summary(4, 27));
        Assert.Equal(4L, result.Ages.Sum(age => age.ObservedFiles));
        Assert.Equal(27L, result.Ages.Sum(age => age.LogicalBytesByName));
        Assert.Equal(27L, result.Categories.Sum(category => category.LogicalBytesByName));
        var old = Assert.Single(result.Ages.Where(age => age.Age == VolumeFileAge.AtLeast180Days));
        Assert.Equal(2L, old.ObservedFiles);
        Assert.Equal(1L, old.KnownLogicalFiles);
        Assert.Equal(12L, old.LogicalBytesByName);
        Assert.Equal(10L, result.Ages.Single(age => age.Age == VolumeFileAge.Unknown).LogicalBytesByName);
    }

    [Fact]
    public void Analysis_TopFilesAndDirectChildrenAreBoundedAndTiesDeterministic()
    {
        var a = new VolumeAnalysisAccumulator();
        // Reverse alphabetical input and equal logical sizes: stable ordinal
        // tie-break must keep the earliest 100 rather than whichever arrive first.
        for (int i = 199; i >= 0; i--)
        {
            string folder = $"folder-{i:D3}";
            a.Observe(Dir(folder));
            a.Observe(Dir(Path.Combine(folder, "nested")));
            a.Observe(File(Path.Combine(folder, "nested", "sample.bin"), 10));
        }

        // A directory with only unknown lengths is not ranked as zero bytes.
        a.Observe(Dir("uncertain"));
        a.Observe(File(Path.Combine("uncertain", "unknown"), null));
        var result = a.Finish(Summary(201, 2_000));
        Assert.Equal(100, result.LargestFiles.Count);
        Assert.Equal(100, result.LargestDirectChildFolders.Count);
        Assert.Equal("folder-000", result.LargestDirectChildFolders[0].RelativePath);
        Assert.Equal("folder-099", result.LargestDirectChildFolders[^1].RelativePath);
        Assert.Equal(Path.Combine("folder-000", "nested", "sample.bin"), result.LargestFiles[0].RelativePath);
        Assert.All(result.LargestDirectChildFolders, folder =>
        {
            Assert.Equal(1L, folder.ObservedFiles);
            Assert.Equal(1L, folder.KnownLogicalFiles);
            Assert.Equal(10L, folder.LogicalBytesByName);
        });
    }

    [Fact]
    public void Analysis_FoldersCountOnlyTheirObservedDescendantsAndNotRootFiles()
    {
        var a = new VolumeAnalysisAccumulator();
        a.Observe(File("root-big.dat", 100));
        a.Observe(Dir("A"));
        a.Observe(File(Path.Combine("A", "first.bin"), 7));
        a.Observe(Dir(Path.Combine("A", "nested")));
        a.Observe(File(Path.Combine("A", "nested", "second.bin"), 9));
        a.Observe(File(Path.Combine("A", "unknown.bin"), null));
        a.Observe(File("root-last.dat", 200));
        a.Observe(Dir("B"));
        a.Observe(File(Path.Combine("B", "file.dat"), 2));
        var result = a.Finish(Summary(6, 318, unavailable: 1));
        Assert.True(result.IsPartial);
        Assert.Equal(2, result.LargestDirectChildFolders.Count);
        Assert.Equal(new VolumeAnalysisFolder("A", 3, 2, 16, false), result.LargestDirectChildFolders[0]);
        Assert.Equal(new VolumeAnalysisFolder("B", 1, 1, 2, false), result.LargestDirectChildFolders[1]);
        Assert.Equal("root-last.dat", result.LargestFiles[0].RelativePath);
        Assert.Equal(1L, result.Traversal.UnavailableEntries);
    }

    [Fact]
    public void Analysis_OverflowAndPartialTraversalStayExplicit()
    {
        var a = new VolumeAnalysisAccumulator();
        a.Observe(Dir("A"));
        a.Observe(File(Path.Combine("A", "a.bin"), long.MaxValue));
        a.Observe(File(Path.Combine("A", "b.bin"), 1));
        var result = a.Finish(Summary(2, long.MaxValue, VolumeTraversalEndReason.EntryLimit, overflow: true));
        Assert.True(result.IsPartial);
        Assert.True(result.LogicalSizeOverflow);
        Assert.True(Assert.Single(result.LargestDirectChildFolders).LogicalSizeOverflow);
        Assert.Equal(long.MaxValue, result.Categories.Single(c => c.Class == VolumeFileClass.Other).LogicalBytesByName);
        Assert.Null(result.AllocatedBytes);
    }

    private sealed class SyntheticSource : IVolumeTraversalSource
    {
        public string Root { get; } = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "virtual-analysis-volume"));
        public int Enumerated { get; private set; }

        public IReadOnlySet<string>? GetNestedMounts(string volumeRoot) =>
            volumeRoot == Root ? new HashSet<string>() : null;

        public FileAttributes GetAttributes(string path) =>
            path == Root ? FileAttributes.Directory : FileAttributes.Normal;

        public IEnumerable<string> EnumerateChildren(string directory)
        {
            for (int i = 0; i < 10; i++)
            {
                Enumerated++;
                yield return Path.Combine(directory, $"f-{i}.txt");
            }
        }

        public (long Length, DateTimeOffset? LastWriteUtc)? ReadFileMetadata(string path) => (10, null);
    }

    private sealed class ProgressCollector : IProgress<VolumeAnalysisProgress>
    {
        public List<VolumeAnalysisProgress> Reports { get; } = new();
        public void Report(VolumeAnalysisProgress value) => Reports.Add(value);
    }

    [Fact]
    public async Task Analysis_ProgressUsesActualObservedCountsWithoutPercent()
    {
        var source = new SyntheticSource();
        var progress = new ProgressCollector();
        var result = await new VolumeAnalysisService(new VolumeTraversalService(source))
            .AnalyzeAsync(source.Root, new VolumeTraversalLimits(MaxEntries: 3), progress: progress);
        Assert.NotEmpty(progress.Reports);
        Assert.All(progress.Reports, report => Assert.InRange(report.ObservedFiles, 0L, result.Traversal.ObservedFiles));
        Assert.Equal(result.Traversal.ObservedFiles, progress.Reports[^1].ObservedFiles);
        Assert.Equal(result.Traversal.LogicalBytesByName, progress.Reports[^1].LogicalBytesByName);
    }

    [Fact]
    public async Task Analysis_BusyLeaseRejectsBeforeAnyTraversal()
    {
        var source = new SyntheticSource();
        var service = new VolumeAnalysisService(new VolumeTraversalService(source), () => null);
        await Assert.ThrowsAsync<VolumeAnalysisBusyException>(() => service.AnalyzeAsync(source.Root));
        Assert.Equal(0, source.Enumerated);
    }

    [Fact]
    public async Task Analysis_UsesActualTraversalLimitsAndPropagatesCancellation()
    {
        var source = new SyntheticSource();
        var service = new VolumeAnalysisService(new VolumeTraversalService(source));
        var result = await service.AnalyzeAsync(source.Root, new VolumeTraversalLimits(MaxEntries: 3));
        Assert.True(result.IsPartial);
        Assert.Equal(VolumeTraversalEndReason.EntryLimit, result.Traversal.EndReason);
        Assert.Equal(3, source.Enumerated);
        Assert.Equal(30L, result.Traversal.LogicalBytesByName);
        Assert.Equal(3, result.LargestFiles.Count);
        Assert.Empty(result.LargestDirectChildFolders);

        var cancelled = new SyntheticSource();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new VolumeAnalysisService(new VolumeTraversalService(cancelled)).AnalyzeAsync(cancelled.Root, cancellationToken: cts.Token));
        Assert.Equal(0, cancelled.Enumerated);
    }
}
