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
    Unknown,
    GameLocation,
    CacheLocation,
    SourceCode,
    CadModel,
    VirtualDisk,
    Database,
    Installer,
    BackupType
}

public sealed record VolumeAnalysisCategory(
    VolumeFileClass Class,
    long ObservedFiles,
    long KnownLogicalFiles,
    long LogicalBytesByName,
    bool LogicalSizeOverflow);

// Возраст определяется по времени последней записи, а не последнего
// открытия. Метки из будущего и отсутствующие значения не угадываем.
public enum VolumeFileAge { Under30Days, From30To89Days, From90To179Days, AtLeast180Days, Unknown }

public sealed record VolumeAnalysisAge(VolumeFileAge Age, long ObservedFiles,
    long KnownLogicalFiles, long LogicalBytesByName, bool LogicalSizeOverflow);

public sealed record VolumeAnalysisFile(string RelativePath, long LogicalBytesByName,
    VolumeFileClass Class = VolumeFileClass.Other);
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
    // Независимая группировка тех же наблюдений: не складывается с категориями.
    public IReadOnlyList<VolumeAnalysisAge> Ages { get; init; } = Array.Empty<VolumeAnalysisAge>();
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
    private readonly Func<VolumeInventoryEntry, string, CancellationToken, VolumeRootAllocationResult> _observeRoot;

    public VolumeAnalysisService() : this(new VolumeTraversalService(),
        () => StandaloneInstanceLease.TryAcquire(StandaloneInstanceLease.InstanceName + ".VolumeAnalysis")) { }

    // Synthetic tests can supply an independent in-memory lease (no OS or user files).
    internal VolumeAnalysisService(VolumeTraversalService traversal, Func<IDisposable?>? tryAcquire = null,
        Func<VolumeInventoryEntry, string, CancellationToken, VolumeRootAllocationResult>? observeRoot = null)
    {
        _traversal = traversal ?? throw new ArgumentNullException(nameof(traversal));
        _tryAcquire = tryAcquire ?? (() => new NoopLease());
        _observeRoot = observeRoot ?? ObserveRootPlatform;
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

    /// <summary>
    /// Отдельный явно разрешённый запрос только AllocationSize файлов прямо
    /// в корне выбранного Fixed NTFS. Не подменяет логический анализ и не
    /// запускается автоматически; неизвестный объём остаётся неизвестным.
    /// </summary>
    public Task<VolumeRootAllocationResult> ObserveRootFileAllocationAsync(
        VolumeInventoryEntry selectedVolume, string selectedDriveRoot, bool explicitConsent,
        CancellationToken cancellationToken = default)
    {
        if (!explicitConsent)
            return Task.FromResult(new VolumeRootAllocationResult(VolumeRootAllocationStatus.ConsentRequired));
        ArgumentNullException.ThrowIfNull(selectedVolume);
        if (!OperatingSystem.IsWindows() ||
            !WindowsRootAllocationSelection.TryPlan(selectedVolume, selectedDriveRoot, out _, out _))
            return Task.FromResult(new VolumeRootAllocationResult(VolumeRootAllocationStatus.Unsupported));
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new VolumeRootAllocationResult(VolumeRootAllocationStatus.Cancelled));
        return Task.Run(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                return new VolumeRootAllocationResult(VolumeRootAllocationStatus.Cancelled);
            // Общая блокировка не допускает параллельного обхода или создания
            // снимка. Никаких запросов к Native API до явного согласия.
            using var lease = _tryAcquire();
            if (lease is null)
                return new VolumeRootAllocationResult(VolumeRootAllocationStatus.Busy);
            return _observeRoot(selectedVolume, selectedDriveRoot, cancellationToken);
        });
    }

    private static VolumeRootAllocationResult ObserveRootPlatform(VolumeInventoryEntry selected, string root, CancellationToken token) =>
        OperatingSystem.IsWindows() ? WindowsRootDirectoryAllocation.Observe(selected, root, token)
            : new(VolumeRootAllocationStatus.Unsupported);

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
    private static readonly DateTimeOffset MinimumMeaningfulWriteTime = new(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);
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
    private readonly Counter[] _ages = Enum.GetValues<VolumeFileAge>().Select(_ => new Counter()).ToArray();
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
        _ages[(int)ClassifyAge(entry.LastWriteUtc, entry.ObservedAtUtc)].Add(length);
        _activeFolderCounts?.Add(length);
        if (length.HasValue)
        {
            // A hard-linked name is still a separately observed logical path.
            // Neither file identity nor allocated bytes is used in this sum.
            _files.Add(new VolumeAnalysisFile(path, length.Value, category));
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
        var ages = Enum.GetValues<VolumeFileAge>().Select(a =>
        {
            var count = _ages[(int)a];
            return new VolumeAnalysisAge(a, count.ObservedFiles, count.KnownLogicalFiles,
                count.LogicalBytes, count.Overflow);
        }).ToArray();
        return new VolumeAnalysisResult(traversal, categories, _files.Sorted(), _folders.Sorted(),
            _unknownFiles, traversal.LogicalSizeOverflow || categories.Any(c => c.LogicalSizeOverflow))
        { Ages = ages };
    }

    /// <summary>
    /// One deterministic classification per path. Context locations have
    /// precedence over extensions; these are hints based on names only.
    /// </summary>
    internal static VolumeFileAge ClassifyAge(DateTimeOffset? lastWriteUtc, DateTimeOffset observedAtUtc)
    {
        if (lastWriteUtc is not { } last || last > observedAtUtc) return VolumeFileAge.Unknown;
        // Минимальная техническая метка не является временем пользовательской записи.
        if (last <= MinimumMeaningfulWriteTime) return VolumeFileAge.Unknown;
        TimeSpan age = observedAtUtc - last;
        if (age < TimeSpan.FromDays(30)) return VolumeFileAge.Under30Days;
        if (age < TimeSpan.FromDays(90)) return VolumeFileAge.From30To89Days;
        if (age < TimeSpan.FromDays(180)) return VolumeFileAge.From90To179Days;
        return VolumeFileAge.AtLeast180Days;
    }

    private static bool EqualsName(ReadOnlySpan<char> part, string name) =>
        part.Equals(name.AsSpan(), StringComparison.OrdinalIgnoreCase);

    internal static VolumeFileClass Classify(string relativePath)
    {
        ReadOnlySpan<char> remaining = relativePath.AsSpan();
        int split = Separator(remaining);
        bool applicationRoot = false;
        if (split >= 0)
        {
            var first = remaining[..split];
            if (EqualsName(first, "Windows"))
                return VolumeFileClass.SystemLocation;
            applicationRoot = EqualsName(first, "Program Files") ||
                EqualsName(first, "Program Files (x86)") || EqualsName(first, "ProgramData");
        }

        // Проверяем полные компоненты пути, а не произвольное совпадение
        // подстроки. Это лишь признаки назначения, а не доказательство
        // владельца файла или возможности безопасно его удалить.
        ReadOnlySpan<char> previous = default;
        bool development = false, cache = false, games = false;
        while ((split = Separator(remaining)) >= 0)
        {
            var part = remaining[..split];
            if (EqualsName(previous, "steamapps") &&
                (EqualsName(part, "common") || EqualsName(part, "workshop") || EqualsName(part, "shadercache")))
                games = true;
            if (EqualsName(part, ".git") || EqualsName(part, "node_modules") ||
                EqualsName(part, ".nuget") || EqualsName(part, ".gradle") ||
                EqualsName(part, ".cargo") || EqualsName(part, ".venv"))
                development = true;
            if (EqualsName(part, ".cache") || EqualsName(part, "__pycache__") ||
                (EqualsName(previous, ".npm") && EqualsName(part, "_cacache")))
                cache = true;
            previous = part;
            remaining = remaining[(split + 1)..];
        }

        // Признак более конкретного расположения уточняет общий каталог
        // программ. Системный корень всегда имеет наивысший приоритет.
        if (games) return VolumeFileClass.GameLocation;
        if (development) return VolumeFileClass.DevelopmentLocation;
        if (cache) return VolumeFileClass.CacheLocation;
        if (applicationRoot) return VolumeFileClass.ApplicationLocation;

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
            ".cs" or ".fs" or ".rs" or ".go" or ".py" or ".js" or ".ts" or ".jsx" or ".tsx" or
            ".java" or ".kt" or ".cpp" or ".c" or ".h" or ".hpp" or ".sln" or ".csproj" or
            ".html" or ".css" or ".swift" or ".rb" or ".php" => VolumeFileClass.SourceCode,
            ".stl" or ".step" or ".stp" or ".iges" or ".igs" or ".3mf" or ".dwg" or ".dxf" or
            ".sldprt" or ".sldasm" or ".f3d" or ".fcstd" => VolumeFileClass.CadModel,
            ".vhd" or ".vhdx" or ".vmdk" or ".vdi" or ".qcow" or ".qcow2" => VolumeFileClass.VirtualDisk,
            ".db" or ".sqlite" or ".sqlite3" or ".mdb" or ".accdb" => VolumeFileClass.Database,
            ".msi" or ".msix" or ".appx" or ".deb" or ".rpm" or ".apk" or ".appimage" => VolumeFileClass.Installer,
            ".bak" or ".backup" or ".bkp" => VolumeFileClass.BackupType,
            _ => VolumeFileClass.Other
        };
    }
}
