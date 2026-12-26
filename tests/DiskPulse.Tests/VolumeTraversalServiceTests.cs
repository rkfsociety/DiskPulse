using Cleaner;
using Xunit;

namespace Cleaner.Tests;

public sealed class VolumeTraversalServiceTests
{
    // Pure in-memory source: no temp directory or real disk is traversed.
    private sealed class FakeSource : IVolumeTraversalSource
    {
        private readonly Dictionary<string, FileAttributes> _attributes = new();
        private readonly Dictionary<string, List<string>> _children = new();
        private readonly Dictionary<string, long> _lengths = new();
        public string Root { get; } = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "virtual-volume"));
        public HashSet<string> Mounts { get; } = new();
        public HashSet<string> DeniedDirectories { get; } = new();
        public HashSet<string> DisappearingFiles { get; } = new();
        public List<string> Opened { get; } = new();
        public List<string> AttributesRead { get; } = new();
        public List<string> MetadataRead { get; } = new();
        public int Enumerated { get; private set; }
        public int ActiveEnumerators { get; private set; }
        public int PeakEnumerators { get; private set; }
        public bool Available { get; set; } = true;

        public FakeSource()
        {
            _attributes[Root] = FileAttributes.Directory;
            _children[Root] = new();
        }

        public string Add(string parent, string name, FileAttributes attributes, long length = 0)
        {
            string path = Path.Combine(parent, name);
            _children[parent].Add(path);
            _attributes[path] = attributes;
            if ((attributes & FileAttributes.Directory) != 0) _children[path] = new();
            else _lengths[path] = length;
            return path;
        }

        public void ReplaceAttributes(string path, FileAttributes attributes) => _attributes[path] = attributes;
        public void InjectChild(string parent, string path) => _children[parent].Add(path);

        public IReadOnlySet<string>? GetNestedMounts(string volumeRoot) =>
            Available && volumeRoot == Root ? Mounts : null;

        public FileAttributes GetAttributes(string path)
        {
            AttributesRead.Add(path);
            return _attributes.TryGetValue(path, out var value) ? value : throw new FileNotFoundException();
        }

        public IEnumerable<string> EnumerateChildren(string directory)
        {
            Opened.Add(directory);
            ActiveEnumerators++;
            PeakEnumerators = Math.Max(PeakEnumerators, ActiveEnumerators);
            try
            {
                if (DeniedDirectories.Contains(directory)) throw new UnauthorizedAccessException();
                foreach (string child in _children[directory])
                {
                    Enumerated++;
                    yield return child;
                }
            }
            finally { ActiveEnumerators--; }
        }

        public (long Length, DateTimeOffset? LastWriteUtc)? ReadFileMetadata(string path)
        {
            MetadataRead.Add(path);
            if (DisappearingFiles.Contains(path))
            {
                _attributes.Remove(path);
                return null;
            }
            return _lengths.TryGetValue(path, out long length) ? (length, null) : null;
        }
    }

    private static Func<VolumeTraversalEntry, CancellationToken, ValueTask> Collect(List<VolumeTraversalEntry> entries) =>
        (entry, _) => { entries.Add(entry); return ValueTask.CompletedTask; };

    [Fact]
    public async Task IndexExclusion_SkipsEntireDirectoryBeforeAttributesOrEnumerationWithoutPrefixFalsePositive()
    {
        var source = new FakeSource();
        var parent = source.Add(source.Root, "app", FileAttributes.Directory);
        var excluded = source.Add(parent, "file-index", FileAttributes.Directory);
        var child = source.Add(excluded, "index.pending", FileAttributes.Normal, 50);
        var sibling = source.Add(parent, "file-index-other", FileAttributes.Directory);
        var allowed = source.Add(sibling, "real.txt", FileAttributes.Normal, 12);
        var entries = new List<VolumeTraversalEntry>();
        var service = new VolumeTraversalService(source);
        var summary = await service.ScanExcludingDirectoryAsync(source.Root, excluded, Collect(entries));

        Assert.Equal(VolumeTraversalEndReason.Exhausted, summary.EndReason);
        Assert.Equal(1L, summary.SkippedExcludedDirectories);
        Assert.False(summary.HasCompleteCoverage);
        Assert.DoesNotContain(excluded, source.AttributesRead);
        Assert.DoesNotContain(excluded, source.Opened);
        Assert.DoesNotContain(child, source.AttributesRead);
        Assert.DoesNotContain(child, source.MetadataRead);
        Assert.Contains(allowed, source.MetadataRead);
        Assert.Equal(12L, summary.LogicalBytesByName);
        Assert.DoesNotContain(entries, entry => entry.RelativePath == Path.GetRelativePath(source.Root, excluded));
        Assert.DoesNotContain(entries, entry => entry.RelativePath == Path.GetRelativePath(source.Root, child));

        // Existing ordinary analysis remains unchanged with default API.
        entries.Clear();
        var ordinary = await service.ScanAsync(source.Root, Collect(entries));
        Assert.Equal(0L, ordinary.SkippedExcludedDirectories);
        Assert.True(ordinary.HasCompleteCoverage);
        Assert.Contains(child, source.MetadataRead);
        Assert.Equal(62L, ordinary.LogicalBytesByName);
    }

    [Fact]
    public void IndexExclusion_RejectsRootAndOutsideBoundary()
    {
        var source = new FakeSource();
        var service = new VolumeTraversalService(source);
        Assert.Throws<ArgumentException>(() =>
        { _ = service.ScanExcludingDirectoryAsync(source.Root, source.Root, (_, _) => ValueTask.CompletedTask); });
        Assert.Throws<ArgumentException>(() =>
        { _ = service.ScanExcludingDirectoryAsync(source.Root, source.Root + "-other", (_, _) => ValueTask.CompletedTask); });
        Assert.Empty(source.Opened);
    }

    [Fact]
    public void LinuxTraversal_SourceMustBeExplicitLocalBlockDevice()
    {
        Assert.True(VolumeTraversalService.IsVerifiedLinuxSource("/dev/sda1", "ext4"));
        Assert.False(VolumeTraversalService.IsVerifiedLinuxSource("server:/share", "nfs"));
        Assert.False(VolumeTraversalService.IsVerifiedLinuxSource("//server/share", "cifs"));
        Assert.False(VolumeTraversalService.IsVerifiedLinuxSource("/dev/fuse", "fuse.sshfs"));
        Assert.False(VolumeTraversalService.IsVerifiedLinuxSource("overlay", "overlay"));
    }

    [Fact]
    public async Task Scan_StreamsLogicalNamesButNeverClaimsPhysicalSpaceOrIdentity()
    {
        var source = new FakeSource();
        var folder = source.Add(source.Root, "folder", FileAttributes.Directory);
        source.Add(folder, "empty.dat", FileAttributes.Normal, 0);
        source.Add(folder, "one.dat", FileAttributes.Normal, 30);
        source.Add(source.Root, "second-name.dat", FileAttributes.Normal, 30);
        var entries = new List<VolumeTraversalEntry>();

        var summary = await new VolumeTraversalService(source).ScanAsync(source.Root, Collect(entries));

        Assert.Equal(VolumeTraversalEndReason.Exhausted, summary.EndReason);
        Assert.True(summary.HasCompleteCoverage);
        Assert.Equal(4L, summary.ExaminedEntries);
        Assert.Equal(2L, summary.ObservedDirectories);
        Assert.Equal(3L, summary.ObservedFiles);
        Assert.Equal(60L, summary.LogicalBytesByName);
        Assert.Null(summary.AllocatedBytes);
        Assert.Equal(4, entries.Count);
        Assert.All(entries, e => { Assert.Null(e.FileIdentity); Assert.Null(e.AllocatedBytes); Assert.False(Path.IsPathRooted(e.RelativePath)); });
        Assert.Equal(0L, entries.Single(e => e.RelativePath.EndsWith("empty.dat")).LogicalBytes);
        Assert.Equal(0, source.ActiveEnumerators);
    }

    [Fact]
    public async Task Scan_SkipsLinksOfflineNestedMountsAndInaccessibleOrGoneEntries()
    {
        var source = new FakeSource();
        var junction = source.Add(source.Root, "junction", FileAttributes.Directory | FileAttributes.ReparsePoint);
        source.Add(junction, "never.txt", FileAttributes.Normal, 1000);
        var mount = source.Add(source.Root, "mount", FileAttributes.Directory);
        source.Add(mount, "never.txt", FileAttributes.Normal, 1000);
        source.Mounts.Add(mount);
        source.Add(source.Root, "offline.dat", FileAttributes.Offline, 1000);
        var denied = source.Add(source.Root, "denied", FileAttributes.Directory);
        source.DeniedDirectories.Add(denied);
        var gone = source.Add(source.Root, "gone.dat", FileAttributes.Normal, 30);
        source.DisappearingFiles.Add(gone);
        source.Add(source.Root, "ok.dat", FileAttributes.Normal, 7);
        // An invalid source entry outside the root must never be opened.
        source.InjectChild(source.Root, Path.Combine(Path.GetDirectoryName(source.Root)!, "outside.dat"));
        var entries = new List<VolumeTraversalEntry>();

        var summary = await new VolumeTraversalService(source).ScanAsync(source.Root, Collect(entries));

        Assert.Equal(VolumeTraversalEndReason.Exhausted, summary.EndReason);
        Assert.False(summary.HasCompleteCoverage);
        Assert.Equal(2L, summary.SkippedLinksOrOffline);
        Assert.Equal(1L, summary.SkippedMounts);
        Assert.Equal(3L, summary.UnavailableEntries);
        Assert.Equal(7L, summary.LogicalBytesByName);
        Assert.Equal(1L, summary.ObservedFiles);
        Assert.DoesNotContain(junction, source.Opened);
        Assert.DoesNotContain(mount, source.Opened);
        Assert.Equal(0, source.ActiveEnumerators);
    }

    [Fact]
    public async Task Scan_BoundsWideDirectoriesAndDoesNotBufferBeforeConsumer()
    {
        var source = new FakeSource();
        for (int i = 0; i < 10_000; i++) source.Add(source.Root, $"f-{i}.dat", FileAttributes.Normal, 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int consumed = 0;
        var service = new VolumeTraversalService(source);
        var scan = service.ScanAsync(source.Root, async (_, ct) =>
        {
            if (Interlocked.Increment(ref consumed) == 1)
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct);
            }
        }, new VolumeTraversalLimits(MaxEntries: 4));

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try { Assert.Equal(1, source.Enumerated); }
        finally { release.TrySetResult(); }
        var summary = await scan.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(VolumeTraversalEndReason.EntryLimit, summary.EndReason);
        Assert.False(summary.HasCompleteCoverage);
        Assert.Equal(4L, summary.ExaminedEntries);
        Assert.Equal(4, consumed);
        Assert.Equal(4, source.Enumerated);
        Assert.Equal(1, source.PeakEnumerators);
        Assert.Equal(0, source.ActiveEnumerators);
    }

    [Fact]
    public async Task Scan_DepthLimitAndReplacedDirectoryAreNotFollowed()
    {
        var source = new FakeSource();
        var deep = source.Add(source.Root, "deep", FileAttributes.Directory);
        source.Add(deep, "never.dat", FileAttributes.Normal, 1000);
        var result = await new VolumeTraversalService(source).ScanAsync(source.Root, (_, _) =>
            ValueTask.CompletedTask, new VolumeTraversalLimits(MaxDepth: 1));
        Assert.Equal(1L, result.DepthLimitSkips);
        Assert.Equal(0L, result.ObservedFiles);
        Assert.False(result.HasCompleteCoverage);
        Assert.DoesNotContain(deep, source.Opened);

        var changed = new FakeSource();
        var replaced = changed.Add(changed.Root, "replace", FileAttributes.Directory);
        changed.Add(replaced, "never.dat", FileAttributes.Normal, 1000);
        var changedResult = await new VolumeTraversalService(changed).ScanAsync(changed.Root, (entry, _) =>
        {
            if (entry.Kind == VolumeTraversalEntryKind.Directory)
                changed.ReplaceAttributes(replaced, FileAttributes.Directory | FileAttributes.ReparsePoint);
            return ValueTask.CompletedTask;
        });
        Assert.Equal(1L, changedResult.SkippedLinksOrOffline);
        Assert.Equal(0L, changedResult.ObservedFiles);
        Assert.DoesNotContain(replaced, changed.Opened);
    }

    [Fact]
    public async Task Scan_CancellationStopsBeforeOpeningAndDisposesActiveEnumerator()
    {
        var source = new FakeSource();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new VolumeTraversalService(source).ScanAsync(source.Root, (_, _) => ValueTask.CompletedTask, cancellationToken: cts.Token));
        Assert.Empty(source.Opened);

        var active = new FakeSource();
        active.Add(active.Root, "first", FileAttributes.Normal, 1);
        active.Add(active.Root, "second", FileAttributes.Normal, 1);
        using var during = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new VolumeTraversalService(active).ScanAsync(active.Root, (_, _) =>
            {
                during.Cancel();
                return ValueTask.CompletedTask;
            }, cancellationToken: during.Token));
        Assert.Equal(1, active.Enumerated);
        Assert.Equal(0, active.ActiveEnumerators);
    }

    [Fact]
    public async Task Scan_RefusesUnverifiedRootAndKeepsOverflowExplicit()
    {
        var unavailable = new FakeSource { Available = false };
        var result = await new VolumeTraversalService(unavailable).ScanAsync(unavailable.Root, (_, _) => ValueTask.CompletedTask);
        Assert.Equal(VolumeTraversalEndReason.RootUnavailable, result.EndReason);
        Assert.False(result.HasCompleteCoverage);
        Assert.Empty(unavailable.Opened);

        var source = new FakeSource();
        source.Add(source.Root, "big-a", FileAttributes.Normal, long.MaxValue);
        source.Add(source.Root, "big-b", FileAttributes.Normal, 1);
        var overflow = await new VolumeTraversalService(source).ScanAsync(source.Root, (_, _) => ValueTask.CompletedTask);
        Assert.Equal(long.MaxValue, overflow.LogicalBytesByName);
        Assert.True(overflow.LogicalSizeOverflow);
        Assert.False(overflow.HasCompleteCoverage);
        Assert.Null(overflow.AllocatedBytes);
    }
}
