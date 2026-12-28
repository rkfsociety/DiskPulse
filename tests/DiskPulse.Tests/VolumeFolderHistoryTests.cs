using System.Buffers.Binary;
using System.Security.Cryptography;
using Cleaner;
using DiskPulse.PulseModule.Views;
using Xunit;

namespace Cleaner.Tests;

public sealed class VolumeFolderHistoryTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), "DiskPulse-folder-history-" + Guid.NewGuid().ToString("N"));
    private string DirectoryPath => Path.Combine(_parent, "file-index");
    private string HistoryPath => Path.Combine(DirectoryPath, "folder-history.v1.json");
    private string IndexPath => Path.Combine(DirectoryPath, "volume-file-index.v1");
    private VolumeFileIndexService Service => VolumeFileIndexService.FromDataDirectory(DirectoryPath);
    private const string Mount = @"C:\";
    private const string VolumeA = @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\";
    private const string VolumeB = @"\\?\Volume{12345678-9abc-def0-1234-56789abcdef0}\";
    private static readonly VolumeFolderHistorySettings LongRetention = new(90, 128);
    public VolumeFolderHistoryTests() => Directory.CreateDirectory(DirectoryPath);

    private static VolumeInventoryEntry Entry(string id = VolumeA) =>
        new(id, [Mount], "Synthetic volume", "NTFS", VolumeInventoryKind.Fixed,
            VolumeInventoryAvailability.Available, 1000, 500, 500, null);
    private static Func<CancellationToken, VolumeInventorySnapshot> Inventory(VolumeInventoryEntry entry) =>
        _ => new(DateTimeOffset.Now, [entry], true);
    private static VolumeTraversalEntry FileRow(string path, long length) =>
        new(path, VolumeTraversalEntryKind.File, length, null, null, null, DateTimeOffset.UtcNow);
    private static VolumeTraversalEntry Dir(string path) =>
        new(path, VolumeTraversalEntryKind.Directory, null, null, null, null, DateTimeOffset.UtcNow);

    private async Task<VolumeFileIndexDescriptor> Save(VolumeInventoryEntry entry, DateTimeOffset observed,
        VolumeTraversalEntry[] records, bool partial = false)
    {
        var result = await Service.SaveAsync(entry, Mount, Inventory(entry), async (consume, token) =>
        {
            foreach (var row in records) await consume(row, token);
            return new VolumeTraversalSummary(partial ? VolumeTraversalEndReason.EntryLimit : VolumeTraversalEndReason.Exhausted,
                records.LongLength, records.LongCount(r => r.Kind == VolumeTraversalEntryKind.File),
                records.LongCount(r => r.Kind == VolumeTraversalEntryKind.Directory) + 1,
                records.Sum(r => r.LogicalBytes ?? 0), 0, 0, 0, 0, false, observed, observed);
        });
        Assert.Equal(partial ? VolumeFileIndexStatus.SavedPartial : VolumeFileIndexStatus.SavedComplete, result.Status);
        // Фиксируем даты чисто синтетических снимков, чтобы не зависеть от
        // скорости runner. DPFI0002: UTC миллисекунды перед SHA-256.
        byte[] snapshot = File.ReadAllBytes(IndexPath);
        BinaryPrimitives.WriteInt64LittleEndian(snapshot.AsSpan(snapshot.Length - 40, 8), observed.ToUnixTimeMilliseconds());
        SHA256.HashData(snapshot.AsSpan(0, snapshot.Length - 32)).AsSpan().CopyTo(snapshot.AsSpan(snapshot.Length - 32));
        File.WriteAllBytes(IndexPath, snapshot);
        var verified = await Service.SearchAsync(entry, Mount, Inventory(entry), "");
        return Assert.IsType<VolumeFileIndexDescriptor>(verified.Snapshot);
    }

    private Task<VolumeFolderHistoryResult> Record(VolumeInventoryEntry entry, string folder,
        VolumeFileIndexDescriptor descriptor, VolumeFolderHistorySettings? settings = null, bool confirmed = true) =>
        Service.RecordFolderHistoryAsync(entry, Mount, Inventory(entry), folder, descriptor, settings ?? LongRetention, confirmed);
    private Task<VolumeFolderHistoryResult> Read(VolumeInventoryEntry entry, string folder) =>
        Service.ReadFolderHistoryAsync(entry, Mount, Inventory(entry), folder);

    [Fact]
    public async Task HistoryUsesVerifiedSnapshotDatesAndDoesNotRescanOrReplaceBaseline()
    {
        var entry = Entry();
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(VolumeFileIndexStatus.Empty, (await Read(entry, "assets")).Status);
        Assert.Empty(Directory.GetFiles(DirectoryPath));
        var first = await Save(entry, now.AddDays(-3), [Dir("assets"), FileRow("assets/a", 10)]);
        await Service.PinBaselineAsync(entry, Mount, Inventory(entry), true);
        byte[] baseline = File.ReadAllBytes(IndexPath + ".baseline");
        byte[] index = File.ReadAllBytes(IndexPath);
        Assert.Equal(VolumeFileIndexStatus.ConsentRequired, (await Record(entry, "assets", first, confirmed: false)).Status);
        Assert.False(File.Exists(HistoryPath));
        var recorded = await Record(entry, "assets", first);
        Assert.True(recorded.Recorded);
        Assert.Equal(first.SavedAtUtc, Assert.Single(recorded.Points!).ObservedAtUtc);
        Assert.Equal(10L, Assert.Single(recorded.Points!).LogicalBytes);
        Assert.Equal(index, File.ReadAllBytes(IndexPath));
        byte[] original = File.ReadAllBytes(HistoryPath);
        Assert.False((await Record(entry, "assets", first)).Recorded);
        Assert.Equal(original, File.ReadAllBytes(HistoryPath));
        var second = await Save(entry, now.AddDays(-2), [Dir("assets"), FileRow("assets/a", 25)]);
        Assert.Equal(VolumeFileIndexStatus.SnapshotChanged, (await Record(entry, "assets", first)).Status);
        Assert.Equal(original, File.ReadAllBytes(HistoryPath));
        var next = await Record(entry, "assets", second);
        Assert.Equal(new long?[] { 10, 25 }, next.Points!.Select(p => p.LogicalBytes));
        var partial = await Save(entry, now.AddDays(-1), [Dir("assets"), FileRow("assets/a", 5)], partial: true);
        var last = await Record(entry, "assets", partial);
        Assert.Equal(VolumeFileIndexStatus.AvailablePartial, last.Status);
        Assert.False(last.Points![^1].CompleteCoverage);
        Assert.Equal(3, last.Points.Count);
        Assert.Equal(baseline, File.ReadAllBytes(IndexPath + ".baseline"));
        // Папка исчезла из текущего снимка: сохранённая история остаётся доступной.
        await Save(entry, now.AddHours(-1), [FileRow("other", 1)]);
        var archived = await Read(entry, "assets");
        Assert.Equal(3, archived.Points!.Count);
        Assert.Contains("assets", archived.AvailableFolders!);
        Assert.Equal(VolumeFileIndexStatus.FolderNotObserved,
            (await Record(entry, "assets", (await Service.SearchAsync(entry, Mount, Inventory(entry), "")).Snapshot!)).Status);
    }

    [Fact]
    public async Task ExplicitRetentionPrunesOldPointsAndIsolatesSameFolderNamesOnDifferentVolumes()
    {
        var a = Entry(); var b = Entry(VolumeB);
        var now = DateTimeOffset.UtcNow;
        var old = await Save(a, now.AddDays(-8), [Dir("same"), FileRow("same/a", 12)]);
        await Record(a, "same", old);
        var bPoint = await Save(b, now.AddDays(-2), [Dir("same"), FileRow("same/b", 33)]);
        var separate = await Record(b, "same", bPoint);
        Assert.Equal(33L, Assert.Single(separate.Points!).LogicalBytes);
        Assert.Equal(12L, Assert.Single((await Read(a, "same")).Points!).LogicalBytes);
        var before = File.ReadAllBytes(HistoryPath);
        var recent = await Save(b, now.AddDays(-1), [Dir("same"), FileRow("same/c", 44)]);
        await Record(b, "same", recent, new(7, 128), confirmed: false);
        Assert.Equal(before, File.ReadAllBytes(HistoryPath));
        var changed = await Record(b, "same", recent, new(7, 128));
        Assert.Equal(new VolumeFolderHistorySettings(7, 128), changed.Settings);
        Assert.Equal(2, changed.Points!.Count);
        Assert.Empty((await Read(a, "same")).Points!);
        // Физическая обрезка: старой контрольной суммы больше нет в файле агрегатов.
        Assert.DoesNotContain(old.SnapshotChecksum!, File.ReadAllText(HistoryPath));
        Assert.All(changed.Points, p => Assert.Equal(bPoint.VolumeKey, p.VolumeKey));
    }

    [Fact]
    public async Task RetentionPointLimitKeepsNewestPointsWithinFixedStorage()
    {
        var entry = Entry();
        var now = DateTimeOffset.UtcNow.AddDays(-1);
        for (int i = 0; i < 130; i++)
        {
            var descriptor = await Save(entry, now.AddMinutes(i), [FileRow("file", i)]);
            var result = await Record(entry, "", descriptor, new(7, 128));
            Assert.True(result.Recorded);
        }
        var history = await Read(entry, "");
        Assert.Equal(128, history.Points!.Count);
        Assert.Equal(2L, history.Points[0].LogicalBytes);
        Assert.Equal(129L, history.Points[^1].LogicalBytes);
        Assert.True(new FileInfo(HistoryPath).Length <= VolumeFileIndexService.FolderHistoryMaxBytes);
    }

    [Fact]
    public async Task CorruptOrForeignStorageIsPreservedAndClearRemovesOnlyRecognizedData()
    {
        var entry = Entry();
        var descriptor = await Save(entry, DateTimeOffset.UtcNow.AddMinutes(-1), [FileRow("synthetic", 4)]);
        await Record(entry, "", descriptor);
        byte[] known = File.ReadAllBytes(HistoryPath);
        string pending = HistoryPath + ".pending";
        File.WriteAllText(pending, "foreign synthetic file");
        Assert.Equal(VolumeFileIndexStatus.RecoveryRequired, (await Record(entry, "", descriptor)).Status);
        Assert.Equal(known, File.ReadAllBytes(HistoryPath));
        Assert.Equal(VolumeFileIndexStatus.RecoveryRequired, (await Service.ClearAsync(true)).Status);
        Assert.True(File.Exists(IndexPath));
        Assert.Equal("foreign synthetic file", File.ReadAllText(pending));
        File.Copy(HistoryPath, pending, true);
        File.WriteAllText(HistoryPath, "{}");
        Assert.Equal(VolumeFileIndexStatus.Corrupt, (await Read(entry, "")).Status);
        Assert.Equal(VolumeFileIndexStatus.RecoveryRequired, (await Service.ClearAsync(true)).Status);
        Assert.Equal("{}", File.ReadAllText(HistoryPath));
        File.WriteAllBytes(HistoryPath, known);
        Assert.Equal(VolumeFileIndexStatus.Cleared, (await Service.ClearAsync(true)).Status);
        Assert.False(File.Exists(HistoryPath));
        Assert.False(File.Exists(pending));
        Assert.False(File.Exists(IndexPath));
    }

    [Fact]
    public void ChartConnectsOnlyAdjacentCompleteKnownPointsAndDoesNotInventValues()
    {
        var now = DateTimeOffset.UtcNow;
        VolumeFolderHistoryPoint Point(int day, long? bytes, bool complete, string key = "a") =>
            new(key, "folder", new string('A', 64), now.AddDays(day), complete, 1, 0, bytes);
        var result = new VolumeFolderHistoryResult(VolumeFileIndexStatus.AvailablePartial, LongRetention,
            [Point(-6, 10, true), Point(-5, 15, true), Point(-4, 20, false), Point(-3, null, true),
             Point(-2, 20, true), Point(-1, 22, true), Point(0, 99, true, "b")], []);
        var chart = VolumeFolderHistoryView.Project(result, "a", "folder");
        Assert.Equal(6, chart.Samples.Count);
        Assert.Equal(5, chart.Points.Count);
        Assert.Equal(new[] { false, true, false, false, true }, chart.Points.Select(p => p.ConnectToPrevious));
        Assert.True(chart.Points[2].Partial);
        Assert.Equal(2L, chart.LastObservedDelta);
        Assert.Equal(10L, chart.Minimum);
        Assert.Equal(22L, chart.Maximum);
        var partialLatest = result with { Points = result.Points!.Take(3).ToArray() };
        Assert.Null(VolumeFolderHistoryView.Project(partialLatest, "a", "folder").LastObservedDelta);
    }

    public void Dispose()
    {
        if (Directory.Exists(_parent)) Directory.Delete(_parent, recursive: true);
    }
}
