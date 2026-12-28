using System.Diagnostics;

namespace Cleaner;

// Не «физический размер»: только AllocationSize обычных записей одного каталога,
// возвращённый NTFS. Потоки ADS, каталог, метаданные ФС, общие блоки и ссылки
// за пределами каталога здесь не учитываются. ID живут только в этом запросе.
internal sealed record WindowsDirectoryAllocationSummary(
    int OrdinaryFileEntries, int ObservedUniqueFiles, int KnownAllocationFiles,
    int UnknownAllocationFiles, int ObservedDirectoryEntries, int SkippedUnsafeEntries,
    long KnownReportedAllocationBytes)
{
    internal int RepeatedFileIdentityEntries => OrdinaryFileEntries - ObservedUniqueFiles;
    internal long? CompleteObservedDirectoryFileAllocationBytes =>
        UnknownAllocationFiles == 0 && SkippedUnsafeEntries == 0 ? KnownReportedAllocationBytes : null;
}

internal sealed record WindowsDirectoryAllocationResult(
    WindowsDirectoryLookupStatus Status, WindowsDirectoryAllocationSummary? Summary = null);

/// <summary>
/// Ограниченное наблюдение непосредственных дочерних записей уже безопасно
/// удерживаемого каталога. Не открывает дочерние handles и не обходит дерево.
/// Нельзя складывать результаты разных каталогов как единственный объём тома.
/// </summary>
internal static class WindowsDirectoryAllocationObservation
{
    internal static WindowsDirectoryAllocationResult Read(
        IWindowsDirectoryBatchSource source, WindowsNtfsDirectoryState expectedParent,
        CancellationToken token = default)
    {
        if (!expectedParent.IsSafe) return new(WindowsDirectoryLookupStatus.InvalidSelection);
        if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);

        var timer = Stopwatch.StartNew();
        var buffer = new byte[WindowsDirectoryMetadataParser.MaximumBufferBytes];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identities = new Dictionary<ulong, WindowsDirectoryMetadataObservation>();
        int records = 0, files = 0, known = 0, unknown = 0, directories = 0, skipped = 0;
        long bytes = 0;
        try
        {
            for (int batch = 0; batch <= WindowsDirectoryIdentityLookup.MaximumBatches; batch++)
            {
                if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
                if (timer.Elapsed >= WindowsDirectoryIdentityLookup.MaximumDuration) return new(WindowsDirectoryLookupStatus.TimeLimit);
                if (!source.TryReadState(out var state) || !state.IsSafe)
                    return new(WindowsDirectoryLookupStatus.ParentUnavailable);
                if (state != expectedParent) return new(WindowsDirectoryLookupStatus.ParentChanged);
                if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
                if (timer.Elapsed >= WindowsDirectoryIdentityLookup.MaximumDuration) return new(WindowsDirectoryLookupStatus.TimeLimit);
                Array.Clear(buffer);
                var status = source.ReadBatch(batch == 0, buffer);
                if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
                if (timer.Elapsed >= WindowsDirectoryIdentityLookup.MaximumDuration) return new(WindowsDirectoryLookupStatus.TimeLimit);
                if (status == WindowsDirectoryBatchReadStatus.End)
                {
                    if (!source.TryReadState(out var final) || !final.IsSafe)
                        return new(WindowsDirectoryLookupStatus.ParentUnavailable);
                    if (final != expectedParent) return new(WindowsDirectoryLookupStatus.ParentChanged);
                    if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
                    if (timer.Elapsed >= WindowsDirectoryIdentityLookup.MaximumDuration) return new(WindowsDirectoryLookupStatus.TimeLimit);
                    return new(WindowsDirectoryLookupStatus.Observed,
                        new(files, known + unknown, known, unknown, directories, skipped, bytes));
                }
                if (status != WindowsDirectoryBatchReadStatus.Data) return new(WindowsDirectoryLookupStatus.Unavailable);
                if (batch == WindowsDirectoryIdentityLookup.MaximumBatches) return new(WindowsDirectoryLookupStatus.LimitReached);
                if (!WindowsDirectoryMetadataParser.TryParse(buffer, out var parsed) || parsed is null)
                    return new(WindowsDirectoryLookupStatus.Malformed);

                records += parsed.Entries.Count + parsed.SkippedDotEntries + parsed.SkippedUnsafe;
                if (records > WindowsDirectoryIdentityLookup.MaximumRecords)
                    return new(WindowsDirectoryLookupStatus.LimitReached);
                skipped += parsed.SkippedUnsafe;
                foreach (var item in parsed.Entries)
                {
                    if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
                    // Даже повтор записи с тем же точным именем может быть следствием
                    // изменившегося каталога/курсора. Не считать его второй ссылкой.
                    if (!names.Add(item.Name)) return new(WindowsDirectoryLookupStatus.UnsafeOrAmbiguous);
                    if (item.IsDirectory) directories++; else files++;
                    bool hasTimes = item.CreationTime.HasValue && item.LastWriteTime.HasValue && item.ChangeTime.HasValue;
                    if (identities.TryGetValue(item.FileId, out var first))
                    {
                        // При конфликте наблюдений или неизвестной версии объекта
                        // нельзя ни складывать два значения, ни объявлять их одним.
                        if (item.IsDirectory || first.IsDirectory || !hasTimes ||
                            first.Attributes != item.Attributes || first.LogicalBytes != item.LogicalBytes ||
                            first.ReportedAllocationBytes != item.ReportedAllocationBytes ||
                            first.CreationTime != item.CreationTime || first.LastWriteTime != item.LastWriteTime ||
                            first.ChangeTime != item.ChangeTime)
                            return new(WindowsDirectoryLookupStatus.MetadataMismatch);
                        continue;
                    }
                    // ID родителя не может принадлежать дочернему файлу/каталогу.
                    if (item.FileId == expectedParent.FileId) return new(WindowsDirectoryLookupStatus.MetadataMismatch);
                    identities.Add(item.FileId, item);
                    if (item.IsDirectory) continue;
                    if (!hasTimes || !item.ReportedAllocationBytes.HasValue)
                    {
                        unknown++;
                        continue;
                    }
                    long value = item.ReportedAllocationBytes.Value;
                    if (bytes > long.MaxValue - value) return new(WindowsDirectoryLookupStatus.LimitReached);
                    bytes += value;
                    known++;
                }
            }
            return new(WindowsDirectoryLookupStatus.LimitReached);
        }
        finally { Array.Clear(buffer); }
    }
}
