using System.Diagnostics;
using System.Security;

namespace Cleaner;

/// <summary>Limits the ordinary, read-only path traversal; no file contents are opened.</summary>
public sealed record VolumeTraversalLimits(
    long MaxEntries = 1_000_000,
    int MaxDepth = 64,
    TimeSpan? TimeLimit = null);

public enum VolumeTraversalEntryKind { Directory, File }
public enum VolumeTraversalEndReason { Exhausted, EntryLimit, TimeLimit, RootUnavailable, BoundaryUnavailable }

/// <summary>
/// A single observed path, relative to the selected volume. LogicalBytes is a
/// per-name length, not a physical allocation. Unknown metadata stays null.
/// </summary>
public sealed record VolumeTraversalEntry(
    string RelativePath,
    VolumeTraversalEntryKind Kind,
    long? LogicalBytes,
    long? AllocatedBytes,
    string? FileIdentity,
    DateTimeOffset? LastWriteUtc,
    DateTimeOffset ObservedAtUtc);

/// <summary>
/// Counts describe only the observed traversal, never the whole disk's used space.
/// LogicalBytesByName may count hard links more than once. Physical allocation
/// and unique file identity are not available in this ordinary traversal.
/// </summary>
public sealed record VolumeTraversalSummary(
    VolumeTraversalEndReason EndReason,
    long ExaminedEntries,
    long ObservedFiles,
    long ObservedDirectories,
    long LogicalBytesByName,
    long SkippedLinksOrOffline,
    long SkippedMounts,
    long UnavailableEntries,
    long DepthLimitSkips,
    bool LogicalSizeOverflow,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc)
{
    public long? AllocatedBytes => null;
    /// <summary>Entries deliberately omitted at the configured directory boundary, before reading attributes or children.</summary>
    public long SkippedExcludedDirectories { get; init; }
    public bool HasCompleteCoverage =>
        EndReason == VolumeTraversalEndReason.Exhausted &&
        SkippedLinksOrOffline == 0 && SkippedMounts == 0 &&
        UnavailableEntries == 0 && DepthLimitSkips == 0 && SkippedExcludedDirectories == 0 && !LogicalSizeOverflow;
}

internal interface IVolumeTraversalSource
{
    // Null means that the selected local volume or its boundaries cannot be verified.
    IReadOnlySet<string>? GetNestedMounts(string volumeRoot);
    FileAttributes GetAttributes(string path);
    IEnumerable<string> EnumerateChildren(string directory);
    (long Length, DateTimeOffset? LastWriteUtc)? ReadFileMetadata(string path);
}

/// <summary>
/// Streams a bounded depth-first walk of one explicitly selected, ready local
/// volume on a worker thread. The awaited consumer provides backpressure:
/// at most one entry is in flight, plus one enumerator per active directory.
/// A consumer must observe cancellation and must not treat a partial stream
/// as a complete index. No cleanup authority, writes, or content reads are used.
/// </summary>
public sealed class VolumeTraversalService
{
    private readonly IVolumeTraversalSource _source;
    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    // Windows recall-on-open / recall-on-data-access flags can be returned
    // even when not named by FileAttributes in the target framework.
    private const FileAttributes ExcludedAttributes =
        FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device |
        (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    public VolumeTraversalService() : this(new LocalVolumeTraversalSource()) { }

    internal VolumeTraversalService(IVolumeTraversalSource source) =>
        _source = source ?? throw new ArgumentNullException(nameof(source));

    public Task<VolumeTraversalSummary> ScanAsync(
        string volumeRoot,
        Func<VolumeTraversalEntry, CancellationToken, ValueTask> consume,
        VolumeTraversalLimits? limits = null,
        CancellationToken cancellationToken = default) =>
        ScanCoreAsync(volumeRoot, null, consume, limits, cancellationToken);

    // Used only by the explicitly opted-in persistent index. Ordinary ScanAsync
    // remains unchanged and receives no excluded directory.
    internal Task<VolumeTraversalSummary> ScanExcludingDirectoryAsync(
        string volumeRoot, string? excludedDirectory,
        Func<VolumeTraversalEntry, CancellationToken, ValueTask> consume,
        VolumeTraversalLimits? limits = null, CancellationToken cancellationToken = default) =>
        ScanCoreAsync(volumeRoot, excludedDirectory, consume, limits, cancellationToken);

    private Task<VolumeTraversalSummary> ScanCoreAsync(
        string volumeRoot, string? excludedDirectory,
        Func<VolumeTraversalEntry, CancellationToken, ValueTask> consume,
        VolumeTraversalLimits? limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consume);
        if (string.IsNullOrWhiteSpace(volumeRoot) || !Path.IsPathFullyQualified(volumeRoot))
            throw new ArgumentException("An absolute local volume root is required.", nameof(volumeRoot));
        string root = Normalize(volumeRoot);
        string? exclusion = null;
        if (excludedDirectory != null)
        {
            if (!Path.IsPathFullyQualified(excludedDirectory))
                throw new ArgumentException("The excluded directory must be absolute.", nameof(excludedDirectory));
            exclusion = Normalize(excludedDirectory);
            if (PathComparer.Equals(root, exclusion) || !IsAtOrBelow(root, exclusion))
                throw new ArgumentException("The excluded directory must be strictly below the selected root.", nameof(excludedDirectory));
        }
        limits ??= new VolumeTraversalLimits();
        TimeSpan duration = limits.TimeLimit ?? TimeSpan.FromMinutes(10);
        if (limits.MaxEntries is < 1 or > 5_000_000 ||
            limits.MaxDepth is < 1 or > 256 ||
            duration <= TimeSpan.Zero || duration > TimeSpan.FromMinutes(30))
            throw new ArgumentOutOfRangeException(nameof(limits), "Traversal limits are outside the supported range.");

        return Task.Run(() => WalkAsync(root, exclusion, consume, limits, duration, cancellationToken), cancellationToken);
    }

    private sealed record Frame(string Directory, int Depth, IEnumerator<string> Enumerator);

    private async Task<VolumeTraversalSummary> WalkAsync(
        string root, string? excludedDirectory, Func<VolumeTraversalEntry, CancellationToken, ValueTask> consume,
        VolumeTraversalLimits limits, TimeSpan duration, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        var frames = new Stack<Frame>();
        long examined = 0, files = 0, directories = 0, logical = 0;
        long links = 0, mounts = 0, unavailable = 0, depthSkips = 0, exclusions = 0;
        bool overflow = false;
        VolumeTraversalEndReason end = VolumeTraversalEndReason.Exhausted;

        VolumeTraversalSummary Summary() => new(end, examined, files, directories, logical,
            links, mounts, unavailable, depthSkips, overflow, started, DateTimeOffset.UtcNow)
            { SkippedExcludedDirectories = exclusions };

        bool TryAttributes(string path, out FileAttributes attributes)
        {
            try { attributes = _source.GetAttributes(path); return true; }
            catch (Exception ex) when (IsUnavailable(ex))
            {
                attributes = default;
                unavailable++;
                return false;
            }
        }

        bool TryOpen(string directory, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                frames.Push(new Frame(directory, depth, _source.EnumerateChildren(directory).GetEnumerator()));
                return true;
            }
            catch (Exception ex) when (IsUnavailable(ex))
            {
                unavailable++;
                return false;
            }
        }

        void Pop() => frames.Pop().Enumerator.Dispose();

        bool SafeDirectoryChain()
        {
            // Path-based metadata traversal is best-effort, not a handle-based
            // atomic boundary. Recheck all ancestors before reading child paths;
            // this narrows (but does not eliminate) concurrent replacement races.
            foreach (var frame in frames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryAttributes(frame.Directory, out var attributes))
                    return false;
                if ((attributes & ExcludedAttributes) != 0)
                {
                    links++;
                    return false;
                }
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    unavailable++;
                    return false;
                }
            }
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlySet<string>? nestedMounts;
        try { nestedMounts = _source.GetNestedMounts(root); }
        catch (Exception ex) when (IsUnavailable(ex)) { nestedMounts = null; }
        if (nestedMounts is null)
        {
            unavailable++;
            end = VolumeTraversalEndReason.RootUnavailable;
            return Summary();
        }
        if (!TryAttributes(root, out var rootAttributes) ||
            (rootAttributes & FileAttributes.Directory) == 0 ||
            (rootAttributes & ExcludedAttributes) != 0)
        {
            end = VolumeTraversalEndReason.RootUnavailable;
            if ((rootAttributes & ExcludedAttributes) != 0) links++;
            return Summary();
        }

        try
        {
            if (!TryOpen(root, 0))
            {
                end = VolumeTraversalEndReason.RootUnavailable;
                return Summary();
            }
            // Count the root as a directory; it is not emitted as a child entry.
            directories++;
            while (frames.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (clock.Elapsed >= duration)
                {
                    end = VolumeTraversalEndReason.TimeLimit;
                    break;
                }
                if (examined >= limits.MaxEntries)
                {
                    end = VolumeTraversalEndReason.EntryLimit;
                    break;
                }
                if (!SafeDirectoryChain())
                {
                    // A parent was replaced/unavailable; don't continue through
                    // any path in that uncertain chain. A new scan is needed.
                    end = VolumeTraversalEndReason.BoundaryUnavailable;
                    break;
                }

                var frame = frames.Peek();
                string path;
                try
                {
                    if (!frame.Enumerator.MoveNext())
                    {
                        Pop();
                        continue;
                    }
                    path = Normalize(frame.Enumerator.Current);
                }
                catch (Exception ex) when (IsUnavailable(ex))
                {
                    unavailable++;
                    Pop();
                    if (frame.Depth == 0) end = VolumeTraversalEndReason.RootUnavailable;
                    continue;
                }
                examined++;
                // Enumeration is non-recursive and every record must be an
                // immediate child. Never trust a malformed source path.
                if (!PathComparer.Equals(Path.GetDirectoryName(path), frame.Directory) ||
                    PathComparer.Equals(path, frame.Directory))
                {
                    unavailable++;
                    continue;
                }
                // Skip the complete approved exclusion boundary before even probing
                // attributes, metadata, or opening its child enumerator. The parent
                // directory necessarily reports the excluded name as one child.
                if (excludedDirectory != null && IsAtOrBelow(excludedDirectory, path))
                {
                    exclusions++;
                    continue;
                }
                if (nestedMounts.Contains(path))
                {
                    mounts++;
                    continue;
                }
                if (!TryAttributes(path, out var attributes)) continue;
                if ((attributes & ExcludedAttributes) != 0)
                {
                    links++;
                    continue;
                }
                string relative = Path.GetRelativePath(root, path);
                if (Path.IsPathRooted(relative) || relative == ".." ||
                    relative.StartsWith(".." + Path.DirectorySeparatorChar, PathComparison) ||
                    relative.StartsWith(".." + Path.AltDirectorySeparatorChar, PathComparison))
                {
                    unavailable++;
                    continue;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    directories++;
                    await consume(new VolumeTraversalEntry(relative, VolumeTraversalEntryKind.Directory,
                        null, null, null, null, DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (clock.Elapsed >= duration)
                    {
                        end = VolumeTraversalEndReason.TimeLimit;
                        break;
                    }
                    if (frame.Depth + 1 >= limits.MaxDepth)
                    {
                        depthSkips++;
                        continue;
                    }
                    // Recheck the target after consumer backpressure (during
                    // which a directory may have changed into a junction).
                    if (!TryAttributes(path, out var current)) continue;
                    if ((current & ExcludedAttributes) != 0) { links++; continue; }
                    if ((current & FileAttributes.Directory) == 0) { unavailable++; continue; }
                    TryOpen(path, frame.Depth + 1);
                    continue;
                }

                (long Length, DateTimeOffset? LastWriteUtc)? metadata;
                try { metadata = _source.ReadFileMetadata(path); }
                catch (Exception ex) when (IsUnavailable(ex)) { metadata = null; }
                if (!metadata.HasValue || metadata.Value.Length < 0)
                {
                    unavailable++;
                    continue;
                }
                var file = metadata.Value;
                // A disappearance or type change between observations cannot
                // produce a fabricated zero-length or directory-as-file record.
                if (!TryAttributes(path, out var lastAttributes)) continue;
                if ((lastAttributes & ExcludedAttributes) != 0) { links++; continue; }
                if ((lastAttributes & FileAttributes.Directory) != 0) { unavailable++; continue; }

                files++;
                if (file.Length > long.MaxValue - logical)
                {
                    logical = long.MaxValue;
                    overflow = true;
                }
                else logical += file.Length;
                await consume(new VolumeTraversalEntry(relative, VolumeTraversalEntryKind.File,
                    file.Length, null, null, file.LastWriteUtc, DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return Summary();
        }
        finally
        {
            while (frames.Count > 0) Pop();
        }
    }

    private static bool IsAtOrBelow(string root, string path)
    {
        if (PathComparer.Equals(root, path)) return true;
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, PathComparison);
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsUnavailable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;

    internal static bool IsVerifiedLinuxSource(string source, string fileSystem) =>
        source.StartsWith("/dev/", StringComparison.Ordinal) &&
        !VolumeInventoryService.IsNetworkFileSystem(fileSystem) &&
        !fileSystem.Equals("fuse", StringComparison.OrdinalIgnoreCase) &&
        !fileSystem.StartsWith("fuse.", StringComparison.OrdinalIgnoreCase);

    private sealed class LocalVolumeTraversalSource : IVolumeTraversalSource
    {
        public IReadOnlySet<string>? GetNestedMounts(string volumeRoot)
        {
            // Resolve only exact, ready local roots from the platform inventory;
            // arbitrary subdirectories and network/unknown devices are rejected.
            var drives = DriveInfo.GetDrives();
            var selected = drives.FirstOrDefault(d => PathComparer.Equals(Normalize(d.RootDirectory.FullName), volumeRoot));
            if (selected is null) return null;
            if (OperatingSystem.IsWindows() &&
                (selected.DriveType is not (DriveType.Fixed or DriveType.Removable) || !selected.IsReady))
                return null;

            var result = new HashSet<string>(PathComparer);
            if (OperatingSystem.IsLinux())
            {
                // Linux bind mounts need not have the reparse/symlink bit.
                // Snapshot the process's own mount namespace, exclude all
                // nested mount roots, and fail closed on invalid/missing data.
                int matches = 0;
                int count = 0;
                foreach (string line in File.ReadLines("/proc/self/mountinfo"))
                {
                    if (++count > 65_536) return null;
                    string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    int separator = Array.IndexOf(parts, "-");
                    if (parts.Length < 10 || separator < 6 || separator + 3 >= parts.Length ||
                        !TryDecodeMountPath(parts[4], out var decoded) || !Path.IsPathFullyQualified(decoded))
                        return null;
                    string mount = Normalize(decoded);
                    if (PathComparer.Equals(mount, volumeRoot))
                    {
                        // A stacked mount or an unverified FUSE/network backend is not an
                        // explicit local block-device root. Reject rather than guessing.
                        if (++matches > 1 || !TryDecodeMountPath(parts[separator + 2], out var source)
                            || !IsVerifiedLinuxSource(source, parts[separator + 1])) return null;
                    }
                    if (IsNested(volumeRoot, mount)) result.Add(mount);
                }
                if (matches != 1 || !selected.IsReady) return null;
            }
            else if (!OperatingSystem.IsWindows())
            {
                // No verified mount-boundary mechanism for another OS yet.
                return null;
            }
            // Reject a verified local mounted path that resolves through a symlink.
            // Do not probe arbitrary/network paths before checking mount metadata.
            for (DirectoryInfo? dir = new(volumeRoot); dir is not null; dir = dir.Parent)
                if ((File.GetAttributes(dir.FullName) & ExcludedAttributes) != 0) return null;

            foreach (var drive in drives)
            {
                string mount = Normalize(drive.RootDirectory.FullName);
                if (IsNested(volumeRoot, mount)) result.Add(mount);
            }
            return result;
        }

        private static bool IsNested(string root, string path)
        {
            string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            return !PathComparer.Equals(path, root) && path.StartsWith(prefix, PathComparison);
        }

        // /proc/self/mountinfo uses octal escaping for spaces, tabs,
        // newlines and backslashes. Decode exactly once.
        private static bool TryDecodeMountPath(string encoded, out string decoded)
        {
            var result = new System.Text.StringBuilder(encoded.Length);
            for (int i = 0; i < encoded.Length; i++)
            {
                if (encoded[i] != '\\') { result.Append(encoded[i]); continue; }
                if (i + 3 >= encoded.Length) { decoded = ""; return false; }
                string escape = encoded.Substring(i + 1, 3);
                char value = escape switch { "040" => ' ', "011" => '\t', "012" => '\n', "134" => '\\', _ => '\0' };
                if (value == '\0') { decoded = ""; return false; }
                result.Append(value);
                i += 3;
            }
            decoded = result.ToString();
            return decoded.Length > 0;
        }

        public FileAttributes GetAttributes(string path) => File.GetAttributes(path);

        public IEnumerable<string> EnumerateChildren(string directory) =>
            Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = false,
                AttributesToSkip = 0,
                ReturnSpecialDirectories = false,
                MatchType = MatchType.Simple
            });

        public (long Length, DateTimeOffset? LastWriteUtc)? ReadFileMetadata(string path)
        {
            // Read only directory-entry metadata. No stream/content is opened,
            // so this does not hydrate cloud placeholders or read special files.
            var info = new FileInfo(path);
            info.Refresh();
            if (!info.Exists || (info.Attributes & (ExcludedAttributes | FileAttributes.Directory)) != 0)
                return null;
            return (info.Length, new DateTimeOffset(info.LastWriteTimeUtc));
        }
    }
}
