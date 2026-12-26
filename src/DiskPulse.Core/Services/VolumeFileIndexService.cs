using System.Buffers.Binary;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace Cleaner;

public sealed record VolumeFileIndexLimits(
    long MaxRecords = 250_000, long MaxBytes = 64L * 1024 * 1024, int MaxRelativePathBytes = 4096)
{
    /// <summary>Предустановленные пределы явно выбранного снимка; неизвестный режим отклоняется.</summary>
    public static VolumeFileIndexLimits? ForPreset(VolumeFileIndexPreset preset) => preset switch
    {
        VolumeFileIndexPreset.Standard => new VolumeFileIndexLimits(),
        VolumeFileIndexPreset.Extended => new(
            MaxRecords: VolumeFileIndexService.HardMaxRecords, MaxBytes: VolumeFileIndexService.HardMaxBytes),
        _ => null
    };
}

public enum VolumeFileIndexPreset { Standard = 0, Extended = 1 }

/// <summary>Фильтр наблюдаемых записей снимка, размеры всегда логические.</summary>
public enum VolumeFileIndexSearchFilter
{
    Any = 0, Files = 1, Folders = 2,
    FilesAtLeast100MiB = 3, FilesAtLeast1GiB = 4, FilesAtLeast10GiB = 5
}

public enum VolumeFileIndexStatus
{
    SavedComplete, SavedPartial, AvailableComplete, AvailablePartial, Empty, IdentityUnavailable,
    VolumeMismatch, LimitReached, Cancelled, Busy, RecoveryRequired, Corrupt, Unavailable,
    ConsentRequired, UnsupportedPlatform, Cleared, ClearPartial,
    InvalidFolderPath, FolderNotObserved, FolderAmbiguous, SnapshotChanged
}

/// <summary>Only a relative path, entry kind and per-name logical length. No content/physical identity.</summary>
public sealed record VolumeFileIndexEntry(string RelativePath, VolumeTraversalEntryKind Kind, long? LogicalBytes);

public sealed record VolumeFileIndexDescriptor(
    string VolumeKey, long Records, VolumeTraversalEndReason EndReason, bool Complete, DateTimeOffset SavedAtUtc)
{
    /// <summary>Null for a legacy v1 snapshot; otherwise observed excluded directory-boundary entries.</summary>
    public long? SkippedExcludedDirectories { get; init; }
    /// <summary>Проверенный SHA-256 снимка для сверки страниц, не доказательство подлинности.</summary>
    public string? SnapshotChecksum { get; init; }
}

public sealed record VolumeFileIndexWriteResult(VolumeFileIndexStatus Status, VolumeFileIndexDescriptor? Snapshot = null);

public sealed record VolumeFileIndexSearchResult(
    VolumeFileIndexStatus Status, VolumeFileIndexDescriptor? Snapshot,
    IReadOnlyList<VolumeFileIndexEntry> Matches, long TotalMatches)
{
    public long Offset { get; init; }
    public bool MoreMatches => TotalMatches > Offset + Matches.Count;
}

/// <summary>
/// A single bounded local snapshot, not a database. The caller must provide a fresh inventory
/// resolver and a serial, awaited producer of traversal records. Only the explicit opt-in
/// BuildFromVolumeAsync invokes read-only traversal; no file content or cleanup authority.
/// </summary>
public sealed partial class VolumeFileIndexService
{
    internal const int HardMaxRecords = 1_000_000;
    internal const long HardMaxBytes = 128L * 1024 * 1024;
    internal const int HardMaxPathBytes = 8192;
    internal const int MaxSearchResults = 500;
    private const int LegacyFooterBytes = 1 + 8 + 1 + 1 + 8 + 32;
    private const int FooterBytes = LegacyFooterBytes + 8;
    private const byte DirectoryMarker = 1, FileMarker = 2, FooterMarker = 127;
    private static readonly byte[] LegacyMagic = "DPFI0001"u8.ToArray();
    private static readonly byte[] Magic = "DPFI0002"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly TimeSpan InventoryMaximumAge = TimeSpan.FromMinutes(2);
    private static readonly FileAttributes UnsafeAttributes =
        FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device |
        (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    private readonly string _directory;
    private string PrimaryPath => Path.Combine(_directory, "volume-file-index.v1");
    private string PendingPath => PrimaryPath + ".pending";
    private string LockPath => PrimaryPath + ".lock";

    private VolumeFileIndexService(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || !Path.IsPathFullyQualified(dataDirectory))
            throw new ArgumentException("An absolute application-owned local data directory is required.", nameof(dataDirectory));
        _directory = Path.GetFullPath(dataDirectory);
    }

    /// <summary>The directory must already exist and belong to the application, not the selected scan root.</summary>
    public static VolumeFileIndexService FromDataDirectory(string dataDirectory) => new(dataDirectory);

    public Task<VolumeFileIndexWriteResult> SaveAsync(
        VolumeInventoryEntry selectedVolume,
        string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        Func<Func<VolumeTraversalEntry, CancellationToken, ValueTask>, CancellationToken, Task<VolumeTraversalSummary>> produce,
        VolumeFileIndexLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedVolume);
        ArgumentNullException.ThrowIfNull(readFreshInventory);
        ArgumentNullException.ThrowIfNull(produce);
        limits ??= new();
        if (limits.MaxRecords is < 1 or > HardMaxRecords ||
            limits.MaxBytes is < 128 or > HardMaxBytes ||
            limits.MaxRelativePathBytes is < 1 or > HardMaxPathBytes)
            throw new ArgumentOutOfRangeException(nameof(limits));

        return Task.Run(() => SaveCoreAsync(selectedVolume, selectedMountPath, readFreshInventory,
            produce, limits, cancellationToken));
    }

    public Task<VolumeFileIndexSearchResult> SearchAsync(
        VolumeInventoryEntry selectedVolume,
        string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        string query,
        int maxResults = 100,
        CancellationToken cancellationToken = default) =>
        SearchPageAsync(selectedVolume, selectedMountPath, readFreshInventory, query, maxResults, 0, cancellationToken);

    /// <summary>A bounded page, still validated against every record and the integrity trailer.</summary>
    public Task<VolumeFileIndexSearchResult> SearchPageAsync(
        VolumeInventoryEntry selectedVolume,
        string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        string query,
        int maxResults,
        long offset,
        CancellationToken cancellationToken = default) =>
        SearchFilteredPageAsync(selectedVolume, selectedMountPath, readFreshInventory, query,
            VolumeFileIndexSearchFilter.Any, maxResults, offset, cancellationToken);

    /// <summary>Поиск по тексту и типу/минимальной логической длине записи в том же проверенном снимке.
    /// Выборка не меняет порядок обхода, не открывает реальные пути.</summary>
    public Task<VolumeFileIndexSearchResult> SearchFilteredPageAsync(
        VolumeInventoryEntry selectedVolume,
        string selectedMountPath,
        Func<CancellationToken, VolumeInventorySnapshot> readFreshInventory,
        string query,
        VolumeFileIndexSearchFilter filter,
        int maxResults,
        long offset,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedVolume);
        ArgumentNullException.ThrowIfNull(readFreshInventory);
        ValidateSearch(query, filter, maxResults, offset);
        string normalizedQuery = query.Replace('\\', '/');
        return Task.Run(() => QueryCore(selectedVolume, selectedMountPath, readFreshInventory,
            (path, kind, logicalBytes) => MatchesSearchFilter(filter, kind, logicalBytes) &&
                path.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase),
            maxResults, offset, cancellationToken));
    }

    private static void ValidateSearch(string query, VolumeFileIndexSearchFilter filter, int maxResults, long offset)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!Enum.IsDefined(filter)) throw new ArgumentOutOfRangeException(nameof(filter));
        if (query.Length > 256 || query.Any(char.IsControl) || maxResults is < 1 or > MaxSearchResults || offset is < 0 or > HardMaxRecords)
            throw new ArgumentOutOfRangeException(nameof(query), "The query or result limit is too large or invalid.");
    }

    private static bool MatchesSearchFilter(VolumeFileIndexSearchFilter filter, VolumeTraversalEntryKind kind,
        long? logicalBytes) => filter switch
    {
        VolumeFileIndexSearchFilter.Any => true,
        VolumeFileIndexSearchFilter.Files => kind == VolumeTraversalEntryKind.File,
        VolumeFileIndexSearchFilter.Folders => kind == VolumeTraversalEntryKind.Directory,
        VolumeFileIndexSearchFilter.FilesAtLeast100MiB => kind == VolumeTraversalEntryKind.File && logicalBytes.HasValue && logicalBytes.Value >= 100L * 1024 * 1024,
        VolumeFileIndexSearchFilter.FilesAtLeast1GiB => kind == VolumeTraversalEntryKind.File && logicalBytes.HasValue && logicalBytes.Value >= 1024L * 1024 * 1024,
        VolumeFileIndexSearchFilter.FilesAtLeast10GiB => kind == VolumeTraversalEntryKind.File && logicalBytes.HasValue && logicalBytes.Value >= 10L * 1024 * 1024 * 1024,
        _ => false
    };

    private async Task<VolumeFileIndexWriteResult> SaveCoreAsync(
        VolumeInventoryEntry selectedVolume, string mountPath,
        Func<CancellationToken, VolumeInventorySnapshot> inventory,
        Func<Func<VolumeTraversalEntry, CancellationToken, ValueTask>, CancellationToken, Task<VolumeTraversalSummary>> produce,
        VolumeFileIndexLimits limits, CancellationToken token)
    {
        bool ownsPending = false;
        FileStream? lease = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!TrySelection(selectedVolume, mountPath, out var key, out var mount))
                return new(VolumeFileIndexStatus.IdentityUnavailable);
            var identity = VerifyIdentity(key, mount, inventory, token);
            if (identity != null) return new(identity.Value);
            var lockStatus = TryLease(out lease);
            if (lockStatus != null) return new(lockStatus.Value);
            if (PathState(PendingPath) != FileState.Missing)
                return new(VolumeFileIndexStatus.RecoveryRequired);
            if (PathState(PrimaryPath) == FileState.Unsafe)
                return new(VolumeFileIndexStatus.Unavailable);

            VolumeFileIndexDescriptor descriptor;
            using (var stream = new FileStream(PendingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsPending = true;
                using var writer = new PendingWriter(stream, key, limits);
                var summary = await produce(writer.Append, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (summary == null ||
                    summary.EndReason is VolumeTraversalEndReason.RootUnavailable or VolumeTraversalEndReason.BoundaryUnavailable ||
                    !Enum.IsDefined(summary.EndReason) ||
                    summary.ObservedDirectories < 1 ||
                    summary.ObservedFiles != writer.Files ||
                    summary.ObservedDirectories - 1 != writer.Directories ||
                    summary.ExaminedEntries < writer.Count || (summary.SkippedExcludedDirectories is < 0 or > 5_000_000) ||
                    summary.SkippedExcludedDirectories > summary.ExaminedEntries - writer.Count)
                    return new(VolumeFileIndexStatus.Unavailable);

                descriptor = writer.Finish(summary);
                stream.Flush(flushToDisk: true);
            }

            // Do not publish a stream from a replaced/remapped volume or unsafe data path.
            identity = VerifyIdentity(key, mount, inventory, token);
            if (identity != null) return new(identity.Value);
            if (!IsSafeDirectory() || PathState(PendingPath) != FileState.Regular ||
                PathState(PrimaryPath) == FileState.Unsafe)
                return new(VolumeFileIndexStatus.Unavailable);
            token.ThrowIfCancellationRequested();
            // The pending file lives beside the primary; a single same-directory rename
            // publishes it only after the producer, trailer and disk flush are complete.
            File.Move(PendingPath, PrimaryPath, overwrite: true);
            ownsPending = false;
            return new(descriptor.Complete ? VolumeFileIndexStatus.SavedComplete : VolumeFileIndexStatus.SavedPartial, descriptor);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(VolumeFileIndexStatus.Cancelled);
        }
        catch (IndexLimitException) { return new(VolumeFileIndexStatus.LimitReached); }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return new(VolumeFileIndexStatus.Unavailable);
        }
        finally
        {
            // Only our own transient candidate is removed, never the existing index
            // or a pre-existing pending/foreign file. A crash leaves bounded pending
            // storage requiring explicit recovery; it is not replayed automatically.
            if (ownsPending) TryDiscardOwnedPending();
            lease?.Dispose();
        }
    }

    private VolumeFileIndexSearchResult QueryCore(VolumeInventoryEntry selectedVolume, string mountPath,
        Func<CancellationToken, VolumeInventorySnapshot> inventory,
        Func<string, VolumeTraversalEntryKind, long?, bool> match,
        int maxResults, long offset, CancellationToken token)
    {
        FileStream? lease = null;
        static VolumeFileIndexSearchResult NoResult(VolumeFileIndexStatus status) => new(status, null, [], 0);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!TrySelection(selectedVolume, mountPath, out var key, out var mount))
                return NoResult(VolumeFileIndexStatus.IdentityUnavailable);
            var identity = VerifyIdentity(key, mount, inventory, token);
            if (identity != null) return NoResult(identity.Value);
            var lockStatus = TryLease(out lease);
            if (lockStatus != null) return NoResult(lockStatus.Value);
            var state = PathState(PrimaryPath);
            if (state == FileState.Missing)
                return NoResult(PathState(PendingPath) == FileState.Missing
                    ? VolumeFileIndexStatus.Empty : VolumeFileIndexStatus.RecoveryRequired);
            if (state != FileState.Regular) return NoResult(VolumeFileIndexStatus.Unavailable);

            VolumeFileIndexSearchResult result;
            using (var stream = new FileStream(PrimaryPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                result = ReadSnapshot(stream, key, match, maxResults, offset, token);
            }

            // Do not hand over results from a stale or substituted volume.
            identity = VerifyIdentity(key, mount, inventory, token);
            return identity != null ? NoResult(identity.Value) : result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return NoResult(VolumeFileIndexStatus.Cancelled);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or DecoderFallbackException)
        {
            return NoResult(VolumeFileIndexStatus.Corrupt);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return NoResult(VolumeFileIndexStatus.Unavailable);
        }
        finally { lease?.Dispose(); }
    }

    private sealed class PendingWriter : IDisposable
    {
        private readonly FileStream _stream;
        private readonly string _key;
        private readonly VolumeFileIndexLimits _limits;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private bool _finished;
        private int _writing;
        public long Count => Files + Directories;
        public long Files { get; private set; }
        public long Directories { get; private set; }

        public PendingWriter(FileStream stream, string key, VolumeFileIndexLimits limits)
        {
            _stream = stream; _key = key; _limits = limits;
            WriteHashed(_stream, _hash, Magic);
            WriteHashed(_stream, _hash, Convert.FromHexString(key));
        }

        public ValueTask Append(VolumeTraversalEntry entry, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref _writing, 1) != 0)
                throw new InvalidDataException("Index producer must await each record before supplying the next.");
            try
            {
                if (_finished) throw new InvalidDataException("Index producer already finished.");
                if (Count >= _limits.MaxRecords) throw new IndexLimitException();
                if (entry.RelativePath is string candidate &&
                    (candidate.Length > _limits.MaxRelativePathBytes ||
                     StrictUtf8.GetByteCount(candidate) > _limits.MaxRelativePathBytes))
                    throw new IndexLimitException();
                if (!TryNormalizeRelativePath(entry.RelativePath, out var path))
                    throw new InvalidDataException("Unsafe relative index path.");
                int length = StrictUtf8.GetByteCount(path);
                bool isFile = entry.Kind == VolumeTraversalEntryKind.File;
                if ((!isFile && entry.Kind != VolumeTraversalEntryKind.Directory) ||
                    (isFile && (!entry.LogicalBytes.HasValue || entry.LogicalBytes.Value < 0)) || (!isFile && entry.LogicalBytes.HasValue))
                    throw new InvalidDataException("Invalid logical entry metadata.");
                if (_stream.Position + 1 + 4 + 8 + length + FooterBytes > _limits.MaxBytes)
                    throw new IndexLimitException();
                WriteMarker(_stream, _hash, isFile ? FileMarker : DirectoryMarker);
                WriteInt32(_stream, _hash, length);
                WriteInt64(_stream, _hash, entry.LogicalBytes ?? -1);
                WriteHashed(_stream, _hash, StrictUtf8.GetBytes(path));
                if (isFile) Files++; else Directories++;
                return ValueTask.CompletedTask;
            }
            finally { Volatile.Write(ref _writing, 0); }
        }

        public VolumeFileIndexDescriptor Finish(VolumeTraversalSummary summary)
        {
            if (_finished || Volatile.Read(ref _writing) != 0)
                throw new InvalidDataException("Incomplete producer.");
            _finished = true;
            DateTimeOffset savedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            WriteMarker(_stream, _hash, FooterMarker);
            WriteInt64(_stream, _hash, Count);
            WriteMarker(_stream, _hash, (byte)summary.EndReason);
            WriteMarker(_stream, _hash, summary.HasCompleteCoverage ? (byte)1 : (byte)0);
            WriteInt64(_stream, _hash, summary.SkippedExcludedDirectories);
            WriteInt64(_stream, _hash, savedAt.ToUnixTimeMilliseconds());
            byte[] checksum = _hash.GetHashAndReset();
            _stream.Write(checksum);
            return new(_key, Count, summary.EndReason, summary.HasCompleteCoverage, savedAt)
                { SkippedExcludedDirectories = summary.SkippedExcludedDirectories, SnapshotChecksum = Convert.ToHexString(checksum) };
        }

        public void Dispose() => _hash.Dispose();
    }

    private static VolumeFileIndexSearchResult ReadSnapshot(FileStream stream, string expectedKey,
        Func<string, VolumeTraversalEntryKind, long?, bool> match,
        int maxResults, long offset, CancellationToken token)
    {
        long initialLength = stream.Length;
        if (initialLength < Magic.Length + 32 + LegacyFooterBytes || initialLength > HardMaxBytes)
            throw new InvalidDataException("Invalid index length.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[8];
        ReadHashed(stream, hash, header);
        bool legacy = header.SequenceEqual(LegacyMagic);
        if (!legacy && !header.SequenceEqual(Magic)) throw new InvalidDataException("Unknown index schema.");
        int footerBytes = legacy ? LegacyFooterBytes : FooterBytes;
        Span<byte> storedKey = stackalloc byte[32];
        ReadHashed(stream, hash, storedKey);
        if (!storedKey.SequenceEqual(Convert.FromHexString(expectedKey)))
            return new(VolumeFileIndexStatus.VolumeMismatch, null, [], 0);

        var matches = new List<VolumeFileIndexEntry>(maxResults);
        byte[] pathBuffer = new byte[HardMaxPathBytes];
        long records = 0, totalMatches = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (stream.Position > initialLength - footerBytes)
                throw new InvalidDataException("Missing index footer.");
            byte marker = ReadMarker(stream, hash);
            if (marker == FooterMarker) break;
            if (marker is not (DirectoryMarker or FileMarker) || ++records > HardMaxRecords)
                throw new InvalidDataException("Invalid index record.");
            int length = ReadInt32(stream, hash);
            long logical = ReadInt64(stream, hash);
            if (length is < 1 or > HardMaxPathBytes || stream.Position + length + footerBytes > initialLength ||
                (marker == DirectoryMarker && logical != -1) || (marker == FileMarker && logical < 0))
                throw new InvalidDataException("Invalid index entry length.");
            Span<byte> bytes = pathBuffer.AsSpan(0, length);
            ReadHashed(stream, hash, bytes);
            string path = StrictUtf8.GetString(bytes);
            if (!TryNormalizeRelativePath(path, out var normalized) || normalized != path)
                throw new InvalidDataException("Non-canonical relative index path.");
            var kind = marker == FileMarker ? VolumeTraversalEntryKind.File : VolumeTraversalEntryKind.Directory;
            long? logicalBytes = marker == FileMarker ? logical : null;
            if (!match(path, kind, logicalBytes)) continue;
            totalMatches++;
            if (totalMatches > offset && matches.Count < maxResults)
                matches.Add(new(path, kind, logicalBytes));
        }
        long storedCount = ReadInt64(stream, hash);
        var reason = (VolumeTraversalEndReason)ReadMarker(stream, hash);
        byte complete = ReadMarker(stream, hash);
        long? excluded = legacy ? null : ReadInt64(stream, hash);
        long timestamp = ReadInt64(stream, hash);
        if (storedCount != records || complete > 1 || !Enum.IsDefined(reason) ||
            reason is VolumeTraversalEndReason.RootUnavailable or VolumeTraversalEndReason.BoundaryUnavailable ||
            (complete == 1 && (reason != VolumeTraversalEndReason.Exhausted || excluded is > 0)) ||
            (excluded is < 0 or > 5_000_000) ||
            timestamp is < 0 or > 253402300799999L)
            throw new InvalidDataException("Invalid index footer.");
        Span<byte> expectedHash = stackalloc byte[32];
        stream.ReadExactly(expectedHash);
        if (stream.Position != initialLength || stream.Length != initialLength ||
            !CryptographicOperations.FixedTimeEquals(expectedHash, hash.GetHashAndReset()))
            throw new InvalidDataException("Index checksum mismatch.");
        token.ThrowIfCancellationRequested();
        var descriptor = new VolumeFileIndexDescriptor(expectedKey, records, reason, complete == 1,
            DateTimeOffset.FromUnixTimeMilliseconds(timestamp))
            { SkippedExcludedDirectories = excluded, SnapshotChecksum = Convert.ToHexString(expectedHash) };
        return new(descriptor.Complete ? VolumeFileIndexStatus.AvailableComplete : VolumeFileIndexStatus.AvailablePartial,
            descriptor, matches, totalMatches) { Offset = offset };
    }

    internal static bool TryNormalizeRelativePath(string? candidate, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrEmpty(candidate) || candidate.Length > HardMaxPathBytes ||
            candidate.Any(c => char.IsControl(c) || c is ':' or '<' or '>' or '"' or '|' or '?' or '*'))
            return false;
        string path = candidate.Replace('\\', '/');
        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith('.') || segment.EndsWith(' '))
                return false;
            string name = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
                (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
                    name[3] is >= '1' and <= '9' or '¹' or '²' or '³'))
                return false;
        }
        try { if (StrictUtf8.GetByteCount(path) > HardMaxPathBytes) return false; }
        catch (EncoderFallbackException) { return false; }
        normalized = path;
        return true;
    }

    // The persistent identity contract is currently Windows volume GUID, not drive
    // letter, Linux mount ID, label or guessed physical disk. The first release
    // deliberately refuses Linux persistence until a stable identity is implemented.
    private static bool TrySelection(VolumeInventoryEntry selected, string path, out string key, out string mount)
    {
        mount = "";
        return VolumeCapacityHistoryService.TryGetVolumeKey(selected, out key) &&
            TryNormalizeWindowsMount(path, out mount);
    }

    private static bool TryNormalizeWindowsMount(string? path, out string result)
    {
        result = "";
        if (string.IsNullOrEmpty(path) || path.Length < 3 ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/'))
            return false;
        string remainder = path[3..];
        if (remainder.Length == 0)
        {
            result = char.ToUpperInvariant(path[0]) + ":/";
            return true;
        }
        if (remainder.EndsWith('/') || remainder.EndsWith('\\')) remainder = remainder[..^1];
        if (!TryNormalizeRelativePath(remainder, out string relative)) return false;
        result = char.ToUpperInvariant(path[0]) + ":/" + relative;
        return true;
    }

    private static VolumeFileIndexStatus? VerifyIdentity(string key, string mount,
        Func<CancellationToken, VolumeInventorySnapshot> inventory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var snapshot = inventory(token);
        token.ThrowIfCancellationRequested();
        if (snapshot == null || !snapshot.Complete ||
            DateTimeOffset.UtcNow - snapshot.ObservedAt > InventoryMaximumAge ||
            snapshot.ObservedAt - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(1))
            return VolumeFileIndexStatus.IdentityUnavailable;

        int matchingMounts = 0;
        bool sameKey = false;
        foreach (var entry in snapshot.Volumes)
        {
            if (!entry.MountPaths.Any(path => TryNormalizeWindowsMount(path, out var candidate) &&
                candidate.Equals(mount, StringComparison.OrdinalIgnoreCase))) continue;
            matchingMounts++;
            sameKey = entry.Availability == VolumeInventoryAvailability.Available &&
                VolumeCapacityHistoryService.TryGetVolumeKey(entry, out var observedKey) && observedKey == key;
        }
        return matchingMounts == 1 && sameKey ? null : VolumeFileIndexStatus.VolumeMismatch;
    }

    private enum FileState { Missing, Regular, Unsafe }

    private bool IsSafeDirectory()
    {
        // App-owned directory only. Reject known path indirection and cloud recall.
        for (DirectoryInfo? directory = new(_directory); directory != null; directory = directory.Parent)
        {
            if (directory.LinkTarget != null) return false;
            FileAttributes attributes = File.GetAttributes(directory.FullName);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & UnsafeAttributes) != 0) return false;
        }
        if (OperatingSystem.IsWindows())
        {
            var root = Path.GetPathRoot(_directory);
            if (!TryNormalizeWindowsMount(root, out _)) return false;
            var kind = new DriveInfo(root!).DriveType;
            if (kind is not (DriveType.Fixed or DriveType.Removable)) return false;
        }
        return true;
    }

    private static FileState PathState(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget != null) return FileState.Unsafe;
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | UnsafeAttributes)) != 0
                ? FileState.Unsafe : FileState.Regular;
        }
        catch (FileNotFoundException) { return FileState.Missing; }
    }

    private VolumeFileIndexStatus? TryLease(out FileStream? lease)
    {
        lease = null;
        if (!IsSafeDirectory() || PathState(LockPath) == FileState.Unsafe)
            return VolumeFileIndexStatus.Unavailable;
        try
        {
            lease = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            // Do not write to the lock file and reject any already visible unsafe path.
            if (PathState(LockPath) != FileState.Regular || lease.Length != 0)
            {
                lease.Dispose();
                lease = null;
                return VolumeFileIndexStatus.Unavailable;
            }
            return null;
        }
        catch (IOException) { return VolumeFileIndexStatus.Busy; }
    }

    private void TryDiscardOwnedPending()
    {
        try
        {
            if (IsSafeDirectory() && PathState(PendingPath) == FileState.Regular)
                File.Delete(PendingPath);
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { }
    }

    private static bool IsStorageFailure(Exception ex) =>
        ex is InvalidDataException || ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException or InvalidOperationException;

    private sealed class IndexLimitException : Exception { }

    private static void WriteHashed(Stream stream, IncrementalHash hash, ReadOnlySpan<byte> bytes)
    {
        stream.Write(bytes); hash.AppendData(bytes);
    }

    private static void ReadHashed(Stream stream, IncrementalHash hash, Span<byte> bytes)
    {
        stream.ReadExactly(bytes); hash.AppendData(bytes);
    }

    private static void WriteMarker(Stream stream, IncrementalHash hash, byte value)
    {
        Span<byte> bytes = stackalloc byte[1]; bytes[0] = value; WriteHashed(stream, hash, bytes);
    }

    private static byte ReadMarker(Stream stream, IncrementalHash hash)
    {
        Span<byte> bytes = stackalloc byte[1]; ReadHashed(stream, hash, bytes); return bytes[0];
    }

    private static void WriteInt32(Stream stream, IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, value); WriteHashed(stream, hash, bytes);
    }

    private static int ReadInt32(Stream stream, IncrementalHash hash)
    {
        Span<byte> bytes = stackalloc byte[4]; ReadHashed(stream, hash, bytes); return BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }

    private static void WriteInt64(Stream stream, IncrementalHash hash, long value)
    {
        Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(bytes, value); WriteHashed(stream, hash, bytes);
    }

    private static long ReadInt64(Stream stream, IncrementalHash hash)
    {
        Span<byte> bytes = stackalloc byte[8]; ReadHashed(stream, hash, bytes); return BinaryPrimitives.ReadInt64LittleEndian(bytes);
    }
}
