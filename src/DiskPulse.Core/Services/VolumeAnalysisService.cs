namespace Cleaner;

/// <summary>Mutually exclusive display groups, not deletion advice or file ownership.</summary>
public enum VolumeFileClass
{
    SystemLocation,
    ApplicationLocation,
    DevelopmentLocation,
    Documents,
    Images,
    Video,
    Audio,
    Archives,
    TemporaryOrLogType,
    Other,
    Unknown
}

public sealed record VolumeAnalysisCategory(
    VolumeFileClass Class,
    long ObservedFiles,
    long KnownLogicalFiles,
    long LogicalBytesByName,
    bool LogicalSizeOverflow);

public sealed record VolumeAnalysisFile(string RelativePath, long LogicalBytesByName);
public sealed record VolumeAnalysisFolder(
    string RelativePath, long ObservedFiles, long KnownLogicalFiles,
    long LogicalBytesByName, bool LogicalSizeOverflow);

/// <summary>
/// A bounded display projection of this scan only. Path names are local.
/// Sizes are per-name logical lengths, not physical allocation or space
/// reclaimable by deletion. Folder statistics cover observed descendants only.
/// </summary>
public sealed record VolumeAnalysisResult(
    VolumeTraversalSummary Traversal,
    IReadOnlyList<VolumeAnalysisCategory> Categories,
    IReadOnlyList<VolumeAnalysisFile> LargestFiles,
    IReadOnlyList<VolumeAnalysisFolder> LargestDirectChildFolders,
    long UnknownLogicalFiles,
    bool LogicalSizeOverflow)
{
    public long? AllocatedBytes => null;
    public bool IsPartial => !Traversal.HasCompleteCoverage || UnknownLogicalFiles != 0 || LogicalSizeOverflow;
}

/// <summary>Actual observed counts only; no estimated percent or physical size.</summary>
public sealed record VolumeAnalysisProgress(long ObservedFiles, long ObservedDirectories,
    long LogicalBytesByName, bool LogicalSizeOverflow);

/// <summary>Another instance already owns the per-user analysis lease.</summary>
public sealed class VolumeAnalysisBusyException : InvalidOperationException
{
    public VolumeAnalysisBusyException() : base("A volume analysis is already running for this user.") { }
}

/// <summary>
/// Aggregates the existing bounded DFS stream without storing all file paths
/// or all folders. No contents are opened or writes performed.
/// </summary>
public sealed class VolumeAnalysisService
{
    private readonly VolumeTraversalService _traversal;
    private readonly Func<IDisposable?> _tryAcquire;

    public VolumeAnalysisService() : this(new VolumeTraversalService(),
        () => StandaloneInstanceLease.TryAcquire(StandaloneInstanceLease.InstanceName + ".VolumeAnalysis")) { }

    // Synthetic tests can supply an independent in-memory lease (no OS or user files).
    internal VolumeAnalysisService(VolumeTraversalService traversal, Func<IDisposable?>? tryAcquire = null)
    {
        _traversal = traversal ?? throw new ArgumentNullException(nameof(traversal));
        _tryAcquire = tryAcquire ?? (() => new NoopLease());
    }

    private sealed class NoopLease : IDisposable { public void Dispose() { } }

    public Task<VolumeAnalysisResult> AnalyzeAsync(
        string volumeRoot, VolumeTraversalLimits? limits = null,
        CancellationToken cancellationToken = default, IProgress<VolumeAnalysisProgress>? progress = null) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Named mutex spans standalone/embedded processes for this user. Keep
            // acquisition and release on this same worker thread; traversal runs
            // asynchronously on its own worker, independent of the UI.
            using var lease = _tryAcquire() ?? throw new VolumeAnalysisBusyException();
            return AnalyzeCoreAsync(volumeRoot, limits, cancellationToken, progress).GetAwaiter().GetResult();
        }, cancellationToken);

    private async Task<VolumeAnalysisResult> AnalyzeCoreAsync(string volumeRoot,
        VolumeTraversalLimits? limits, CancellationToken cancellationToken, IProgress<VolumeAnalysisProgress>? progress)
    {
        var accumulator = new VolumeAnalysisAccumulator();
        // Throttle observed counts to avoid posting millions of UI events.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long files = 0, directories = 0, logical = 0;
        bool overflow = false;
        TimeSpan nextReport = TimeSpan.Zero;
        var summary = await _traversal.ScanAsync(volumeRoot, (entry, token) =>
        {
            token.ThrowIfCancellationRequested();
            accumulator.Observe(entry);
            if (entry.Kind == VolumeTraversalEntryKind.Directory) directories++;
            else
            {
                files++;
                if (entry.LogicalBytes is long bytes && bytes >= 0)
                {
                    if (bytes > long.MaxValue - logical) { logical = long.MaxValue; overflow = true; }
                    else logical += bytes;
                }
            }
            if (progress is not null && clock.Elapsed >= nextReport)
            {
                progress.Report(new(files, directories, logical, overflow));
                nextReport = clock.Elapsed + TimeSpan.FromMilliseconds(500);
            }
            return ValueTask.CompletedTask;
        }, limits, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        // Cancelled walks throw instead of publishing a complete result.
        progress?.Report(new(summary.ObservedFiles, Math.Max(0, summary.ObservedDirectories - 1),
            summary.LogicalBytesByName, summary.LogicalSizeOverflow));
        return accumulator.Finish(summary);
    }
}

internal sealed class VolumeAnalysisAccumulator
{
    private const int TopCount = 100;
    private static readonly StringComparer StablePathOrder = StringComparer.Ordinal;
    private static readonly StringComparison LocationComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed class Counter
    {
        public long ObservedFiles;
        public long KnownLogicalFiles;
        public long LogicalBytes;
        public bool Overflow;

        public void Add(long? logicalBytes)
        {
            ObservedFiles++;
            if (!logicalBytes.HasValue || logicalBytes.Value < 0) return;
            KnownLogicalFiles++;
            var length = logicalBytes.Value;
            if (length > long.MaxValue - LogicalBytes)
            {
                LogicalBytes = long.MaxValue;
                Overflow = true;
            }
            else LogicalBytes += length;
        }
    }

    /// <summary>
    /// The queue head is the least useful of the retained values. Prefer
    /// larger lengths; for equal lengths prefer ordinally earlier paths.
    /// </summary>
    private sealed class Top<T> where T : class
    {
        private readonly Func<T, long> _length;
        private readonly Func<T, string> _path;
        private readonly PriorityQueue<T, T> _queue;

        public Top(Func<T, long> length, Func<T, string> path)
        {
            _length = length;
            _path = path;
            _queue = new PriorityQueue<T, T>(Comparer<T>.Create(Compare));
        }

        private int Compare(T? left, T? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;
            int size = _length(left).CompareTo(_length(right));
            return size != 0 ? size : StablePathOrder.Compare(_path(right), _path(left));
        }

        public void Add(T item)
        {
            if (_queue.Count < TopCount) _queue.Enqueue(item, item);
            else _queue.EnqueueDequeue(item, item);
        }

        public T[] Sorted() => _queue.UnorderedItems.Select(x => x.Element)
            .OrderByDescending(_length).ThenBy(_path, StablePathOrder).ToArray();
    }

    private readonly Counter[] _categories = Enum.GetValues<VolumeFileClass>().Select(_ => new Counter()).ToArray();
    private readonly Top<VolumeAnalysisFile> _files = new(f => f.LogicalBytesByName, f => f.RelativePath);
    private readonly Top<VolumeAnalysisFolder> _folders = new(f => f.LogicalBytesByName, f => f.RelativePath);
    private string? _activeFolder;
    private Counter? _activeFolderCounts;
    private long _unknownFiles;
    private bool _finished;

    // Path.GetRelativePath emits the platform separator. On Linux a literal
    // backslash can be part of a filename; do not treat it as a separator.
    private static int Separator(ReadOnlySpan<char> path) =>
        path.IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private void FlushFolder()
    {
        if (_activeFolder is not null && _activeFolderCounts is { KnownLogicalFiles: > 0 } counts)
        {
            _folders.Add(new VolumeAnalysisFolder(_activeFolder, counts.ObservedFiles,
                counts.KnownLogicalFiles, counts.LogicalBytes, counts.Overflow));
        }
        _activeFolder = null;
        _activeFolderCounts = null;
    }

    internal void Observe(VolumeTraversalEntry entry)
    {
        if (_finished) throw new InvalidOperationException("Analysis is already finished.");
        string path = entry.RelativePath;
        int split = Separator(path.AsSpan());
        // The traversal emits one direct-child directory before all of its
        // descendants. When the next top-level entry arrives, its predecessor
        // can be finalized. Only one folder accumulator is ever retained.
        if (split < 0)
        {
            FlushFolder();
            if (entry.Kind == VolumeTraversalEntryKind.Directory)
            {
                _activeFolder = path;
                _activeFolderCounts = new Counter();
            }
        }
        else if (_activeFolder is not null &&
                 !path.AsSpan(0, split).Equals(_activeFolder.AsSpan(), LocationComparison))
        {
            // Defensive boundary: never merge a different subtree into the
            // currently observed direct-child directory.
            FlushFolder();
        }

        if (entry.Kind != VolumeTraversalEntryKind.File) return;
        long? length = entry.LogicalBytes is >= 0 ? entry.LogicalBytes : null;
        var category = length.HasValue ? Classify(path) : VolumeFileClass.Unknown;
        _categories[(int)category].Add(length);
        _activeFolderCounts?.Add(length);
        if (length.HasValue)
        {
            // A hard-linked name is still a separately observed logical path.
            // Neither file identity nor allocated bytes is used in this sum.
            _files.Add(new VolumeAnalysisFile(path, length.Value));
        }
        else _unknownFiles++;
    }

    internal VolumeAnalysisResult Finish(VolumeTraversalSummary traversal)
    {
        if (_finished) throw new InvalidOperationException("Analysis is already finished.");
        _finished = true;
        FlushFolder();
        var categories = Enum.GetValues<VolumeFileClass>().Select(c =>
        {
            var count = _categories[(int)c];
            return new VolumeAnalysisCategory(c, count.ObservedFiles, count.KnownLogicalFiles,
                count.LogicalBytes, count.Overflow);
        }).ToArray();
        return new VolumeAnalysisResult(traversal, categories, _files.Sorted(), _folders.Sorted(),
            _unknownFiles, traversal.LogicalSizeOverflow || categories.Any(c => c.LogicalSizeOverflow));
    }

    /// <summary>
    /// One deterministic classification per path. Context locations have
    /// precedence over extensions; these are hints based on names only.
    /// </summary>
    internal static VolumeFileClass Classify(string relativePath)
    {
        ReadOnlySpan<char> remaining = relativePath.AsSpan();
        int split = Separator(remaining);
        if (split >= 0)
        {
            var first = remaining[..split];
            if (first.Equals("Windows".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return VolumeFileClass.SystemLocation;
            if (first.Equals("Program Files".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                first.Equals("Program Files (x86)".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                first.Equals("ProgramData".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return VolumeFileClass.ApplicationLocation;
        }
        // Specific development directory names, never generic "bin" or "obj".
        while ((split = Separator(remaining)) >= 0)
        {
            var part = remaining[..split];
            if (part.Equals(".git".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                part.Equals("node_modules".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".nuget".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".gradle".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return VolumeFileClass.DevelopmentLocation;
            remaining = remaining[(split + 1)..];
        }

        return Path.GetExtension(remaining).ToString().ToLowerInvariant() switch
        {
            ".txt" or ".md" or ".pdf" or ".doc" or ".docx" or ".odt" or ".rtf" or
            ".xls" or ".xlsx" or ".ods" or ".csv" or ".ppt" or ".pptx" => VolumeFileClass.Documents,
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".tif" or ".tiff" or
            ".svg" or ".heic" => VolumeFileClass.Images,
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".mpeg" or ".mpg" => VolumeFileClass.Video,
            ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" or ".aac" => VolumeFileClass.Audio,
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".xz" or ".bz2" or ".iso" => VolumeFileClass.Archives,
            ".tmp" or ".log" or ".dmp" => VolumeFileClass.TemporaryOrLogType,
            _ => VolumeFileClass.Other
        };
    }
}
