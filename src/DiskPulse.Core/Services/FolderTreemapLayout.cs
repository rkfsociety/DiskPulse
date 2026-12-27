namespace Cleaner;

/// <summary>One observed, positive, non-overflowing logical folder weight.</summary>
public sealed record FolderTreemapEntry(string RelativePath, long LogicalBytes);

/// <summary>
/// A bounded projection of the analyzer's top direct-child folders only.
/// Unknown/overflowed sizes are not converted into weights or estimated.
/// </summary>
public sealed record FolderTreemapProjection(
    IReadOnlyList<FolderTreemapEntry> Entries,
    int SourceCount,
    int UnknownCount,
    int OverflowCount,
    int ZeroCount,
    int InvalidCount,
    int BeyondDisplayLimitCount,
    bool AggregateOverflow,
    long? ObservedKnownLogicalBytes,
    bool PartialScan);

public sealed record FolderTreemapTile(FolderTreemapEntry Entry,
    double X, double Y, double Width, double Height);

public sealed record FolderTreemapLayoutResult(
    IReadOnlyList<FolderTreemapTile> Tiles,
    int OmittedSmallCount,
    long DisplayedLogicalBytes,
    double? ObservedKnownCoveragePercent);

/// <summary>
/// Deterministic binary treemap of observed logical bytes by name, never
/// physical allocation. Splits share exact edges and don't overlap.
/// </summary>
public static class FolderTreemapLayout
{
    public const int MaximumDisplayedFolders = 32;
    public const double MinimumVisibleSide = 18;
    private const double MaximumCanvasSide = 1_000_000;

    public static FolderTreemapProjection Project(VolumeAnalysisResult? result)
    {
        if (result is null)
            return new([], 0, 0, 0, 0, 0, 0, false, null, false);

        var source = result.LargestDirectChildFolders;
        var entries = new List<FolderTreemapEntry>(Math.Min(source.Count, MaximumDisplayedFolders));
        var duplicatePaths = source.GroupBy(folder => folder.RelativePath, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);

        int unknown = 0, overflow = 0, zero = 0, invalid = 0;
        foreach (var folder in source)
        {
            if (string.IsNullOrEmpty(folder.RelativePath) || folder.RelativePath.Contains('\0') ||
                duplicatePaths.Contains(folder.RelativePath) ||
                folder.ObservedFiles < 0 || folder.KnownLogicalFiles < 0 ||
                folder.KnownLogicalFiles > folder.ObservedFiles || folder.LogicalBytesByName < 0 ||
                (folder.KnownLogicalFiles == 0 && folder.LogicalBytesByName > 0))
            {
                invalid++;
                continue;
            }

            if (folder.LogicalSizeOverflow) { overflow++; continue; }
            if (folder.KnownLogicalFiles != folder.ObservedFiles) { unknown++; continue; }
            if (folder.LogicalBytesByName == 0) { zero++; continue; }
            entries.Add(new(folder.RelativePath, folder.LogicalBytesByName));
        }

        // Stable tie order uses the exact relative path, not locale or OS case rules.
        var sorted = entries.OrderByDescending(item => item.LogicalBytes)
            .ThenBy(item => item.RelativePath, StringComparer.Ordinal)
            .Take(MaximumDisplayedFolders).ToArray();
        int beyondLimit = entries.Count - sorted.Length;
        bool aggregateOverflow = !TrySum(sorted, out long total);
        if (aggregateOverflow) sorted = [];

        long? observed = result.Traversal.LogicalBytesByName;
        if (result.LogicalSizeOverflow || result.Traversal.LogicalSizeOverflow ||
            observed is null or < 0 || aggregateOverflow || observed < total)
            observed = null;

        return new(sorted, source.Count, unknown, overflow, zero, invalid, beyondLimit,
            aggregateOverflow, observed, result.IsPartial);
    }

    /// <summary>
    /// Map only the direct folder records on one already verified browse page.
    /// No filesystem access, extra query or inference about folders on other pages.
    /// </summary>
    public static FolderTreemapProjection ProjectBrowsePage(VolumeFileIndexBrowseResult? page)
    {
        if (page is null ||
            page.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial) ||
            page.Snapshot is not { } snapshot || page.CanonicalFolderPath is not { } parent ||
            page.Entries.Count > VolumeFileIndexService.MaxSearchResults ||
            page.ChildFolders.Count > VolumeFileIndexService.MaxSearchResults)
            return new([], 0, 0, 0, 0, 0, 0, false, null, false);

        var folders = page.Entries.Where(item => item.Kind == VolumeTraversalEntryKind.Directory).ToArray();
        // Windows case collisions are ambiguous even when a spelling happens to
        // match a summary; only exact, unique page entries may yield a tile.
        var duplicatePaths = page.Entries.GroupBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var summaries = page.ChildFolders.ToLookup(item => item.RelativePath, StringComparer.OrdinalIgnoreCase);
        string prefix = parent.Length == 0 ? "" : parent + "/";
        var entries = new List<FolderTreemapEntry>(folders.Length);
        int unknown = 0, zero = 0, invalid = 0;
        foreach (var folder in folders)
        {
            string path = folder.RelativePath;
            if (string.IsNullOrEmpty(path) || path.Any(char.IsControl) || path.Contains('\\') || duplicatePaths.Contains(path) ||
                !path.StartsWith(prefix, StringComparison.Ordinal) || path.Length <= prefix.Length ||
                path[prefix.Length..].Contains('/') || path[prefix.Length..] is "." or "..")
            {
                invalid++;
                continue;
            }

            var matches = summaries[path].ToArray();
            if (matches.Length > 1 || (matches.Length == 1 && matches[0].Ambiguous))
            {
                invalid++;
                continue;
            }
            if (matches.Length == 0 || !string.Equals(matches[0].RelativePath, path, StringComparison.Ordinal) ||
                matches[0].LogicalBytesByName is not long bytes ||
                matches[0].ObservedFiles is not long files ||
                matches[0].ObservedDirectories is not long directories)
            {
                // A null summary may mean unknown length OR overflow. Do not invent which.
                unknown++;
                continue;
            }
            if (bytes < 0 || files < 0 || directories < 0 || (files == 0 && bytes > 0))
            {
                invalid++;
                continue;
            }
            if (bytes == 0) { zero++; continue; }
            entries.Add(new(path, bytes));
        }

        var sorted = entries.OrderByDescending(item => item.LogicalBytes)
            .ThenBy(item => item.RelativePath, StringComparer.Ordinal)
            .Take(MaximumDisplayedFolders).ToArray();
        int beyondLimit = entries.Count - sorted.Length;
        bool aggregateOverflow = !TrySum(sorted, out _);
        if (aggregateOverflow) sorted = [];
        // The coverage denominator is only the known positive weights among
        // folders on this page, never all descendants, files, or volume capacity.
        long? observed = !aggregateOverflow && TrySum(entries, out long total) ? total : null;
        return new(sorted, folders.Length, unknown, 0, zero, invalid, beyondLimit,
            aggregateOverflow, observed,
            !snapshot.Complete || page.Status == VolumeFileIndexStatus.AvailablePartial);
    }

    /// <summary>
    /// Rectangles preserve logical proportions within floating point precision.
    /// Sub-pixel or tiny rectangles are not stretched to a minimum fake size:
    /// their allocated area is left blank and the folder remains selectable by the picker.
    /// </summary>
    public static FolderTreemapLayoutResult Arrange(FolderTreemapProjection projection, double width, double height)
    {
        ArgumentNullException.ThrowIfNull(projection);
        var input = projection.Entries;
        if (input.Count == 0)
            return new([], 0, 0, null);

        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0 ||
            width > MaximumCanvasSide || height > MaximumCanvasSide ||
            input.Count > MaximumDisplayedFolders ||
            input.Select(item => item.RelativePath).Distinct(StringComparer.Ordinal).Count() != input.Count ||
            !TrySum(input, out long total) || total <= 0)
            return new([], input.Count, 0, null);

        IReadOnlyList<FolderTreemapEntry> entries = input.OrderByDescending(item => item.LogicalBytes)
            .ThenBy(item => item.RelativePath, StringComparer.Ordinal).ToArray();
        var tiles = new List<FolderTreemapTile>(entries.Count);
        int omitted = 0;
        long displayed = 0;

        void Split(int start, int end, long weight, double left, double top, double right, double bottom)
        {
            double w = right - left, h = bottom - top;
            if (w < MinimumVisibleSide || h < MinimumVisibleSide)
            {
                omitted += end - start;
                return;
            }

            if (end - start == 1)
            {
                var entry = entries[start];
                tiles.Add(new(entry, left, top, w, h));
                displayed += entry.LogicalBytes; // bounded by validated total.
                return;
            }

            // Partition the sorted interval as close to half the weight as
            // possible, along its longer dimension. Both groups stay nonempty.
            int middle = start + 1;
            long leftWeight = entries[start].LogicalBytes;
            while (middle < end - 1)
            {
                long next = entries[middle].LogicalBytes;
                decimal oldDistance = Math.Abs((decimal)weight - 2m * leftWeight);
                decimal newDistance = Math.Abs((decimal)weight - 2m * (leftWeight + next));
                if (newDistance >= oldDistance) break;
                leftWeight += next;
                middle++;
            }
            long rightWeight = weight - leftWeight;
            // Each weight is strictly positive and the parent sum was checked.
            double ratio = (double)((decimal)leftWeight / weight);

            if (w >= h)
            {
                double cut = Math.Clamp(left + w * ratio, left, right);
                Split(start, middle, leftWeight, left, top, cut, bottom);
                Split(middle, end, rightWeight, cut, top, right, bottom);
            }
            else
            {
                double cut = Math.Clamp(top + h * ratio, top, bottom);
                Split(start, middle, leftWeight, left, top, right, cut);
                Split(middle, end, rightWeight, left, cut, right, bottom);
            }
        }

        Split(0, entries.Count, total, 0, 0, width, height);
        // Coverage means only the bytes actually plotted, relative to known
        // observed logical bytes. Never divide by disk capacity or a guessed total.
        double? coverage = projection.ObservedKnownLogicalBytes is long denominator &&
            denominator > 0 && displayed <= denominator && tiles.Count > 0
            ? (double)((decimal)displayed * 100m / denominator) : null;
        return new(tiles.ToArray(), omitted, displayed, coverage);
    }

    private static bool TrySum(IEnumerable<FolderTreemapEntry> entries, out long total)
    {
        total = 0;
        foreach (var entry in entries)
        {
            if (entry.LogicalBytes <= 0 || entry.LogicalBytes > long.MaxValue - total)
            {
                total = 0;
                return false;
            }
            total += entry.LogicalBytes;
        }
        return true;
    }
}
