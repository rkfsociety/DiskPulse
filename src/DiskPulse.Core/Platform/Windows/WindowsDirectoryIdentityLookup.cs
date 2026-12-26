using System.Diagnostics;

namespace Cleaner;

internal enum WindowsDirectoryLookupStatus
{
    Observed, ConsentRequired, InvalidSelection, ParentUnavailable, ParentChanged, UnsafeOrAmbiguous,
    NotObserved, MetadataMismatch, Unavailable, Malformed, LimitReached, Cancelled, TimeLimit
}

internal enum WindowsDirectoryBatchReadStatus { Data, End, Unavailable }

// Внутренние непрозрачные идентификаторы; не сериализовать и не выводить.
internal readonly record struct WindowsNtfsDirectoryState(
    uint VolumeSerial, ulong FileId, uint Attributes, long CreationTime, long LastWriteTime, long ChangeTime)
{
    internal bool IsSafe => FileId != 0 && Attributes is not (0 or uint.MaxValue) &&
        (Attributes & 0x10) != 0 && (Attributes & WindowsDirectoryMetadataParser.ExcludedAttributes) == 0 &&
        WindowsDirectoryMetadataParser.TimeOrUnknown(CreationTime).HasValue &&
        WindowsDirectoryMetadataParser.TimeOrUnknown(LastWriteTime).HasValue &&
        WindowsDirectoryMetadataParser.TimeOrUnknown(ChangeTime).HasValue;
    public override string ToString() => "Local directory state";
}

internal sealed record WindowsDirectoryLookupResult(
    WindowsDirectoryLookupStatus Status, WindowsDirectoryMetadataObservation? Observation = null)
{
    public override string ToString() => Status.ToString();
}

/// <summary>Источник исключительно метаданных уже удерживаемого проверенного каталога.</summary>
internal interface IWindowsDirectoryBatchSource
{
    bool TryReadState(out WindowsNtfsDirectoryState state);
    WindowsDirectoryBatchReadStatus ReadBatch(bool restart, byte[] zeroedBuffer);
}

/// <summary>
/// Поиск одного наблюдаемого имени в ограниченном наборе пачек одного каталога.
/// Не открывает дочерние объекты. Равенство состояний родителя не является
/// атомарной блокировкой состава каталога; полученный ID нельзя использовать
/// для чтения без дополнительной проверки на удерживаемых handles.
/// </summary>
internal static class WindowsDirectoryIdentityLookup
{
    internal const int MaximumBatches = 128;
    internal const int MaximumRecords = 65_536;
    internal static readonly TimeSpan MaximumDuration = TimeSpan.FromSeconds(10);

    internal static WindowsDirectoryLookupResult FindExactChild(
        IWindowsDirectoryBatchSource source, WindowsNtfsDirectoryState expectedParent,
        string name, bool directory, long? expectedLength, CancellationToken token = default)
    {
        if (!expectedParent.IsSafe || !WindowsDirectoryMetadataParser.IsSingleSafeComponent(name) ||
            (directory ? expectedLength != null : expectedLength is null or < 0))
            return new(WindowsDirectoryLookupStatus.InvalidSelection);
        if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);

        var timer = Stopwatch.StartNew();
        var buffer = new byte[WindowsDirectoryMetadataParser.MaximumBufferBytes];
        WindowsDirectoryMetadataObservation? match = null;
        int examined = 0;
        try
        {
            for (int batch = 0; batch <= MaximumBatches; batch++)
            {
                if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
                if (timer.Elapsed >= MaximumDuration) return new(WindowsDirectoryLookupStatus.TimeLimit);
                if (!source.TryReadState(out var actual) || !actual.IsSafe)
                    return new(WindowsDirectoryLookupStatus.ParentUnavailable);
                if (actual != expectedParent) return new(WindowsDirectoryLookupStatus.ParentChanged);
                if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
                if (timer.Elapsed >= MaximumDuration) return new(WindowsDirectoryLookupStatus.TimeLimit);

                // Последний вызов допускается лишь для получения конца потока.
                // Дополнительная пачка данных не разбирается и не публикуется.
                Array.Clear(buffer);
                var status = source.ReadBatch(restart: batch == 0, buffer);
                if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
                if (timer.Elapsed >= MaximumDuration) return new(WindowsDirectoryLookupStatus.TimeLimit);
                if (status == WindowsDirectoryBatchReadStatus.End)
                {
                    if (!source.TryReadState(out var final) || !final.IsSafe)
                        return new(WindowsDirectoryLookupStatus.ParentUnavailable);
                    if (final != expectedParent) return new(WindowsDirectoryLookupStatus.ParentChanged);
                    if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
                    if (timer.Elapsed >= MaximumDuration) return new(WindowsDirectoryLookupStatus.TimeLimit);
                    if (match is null) return new(WindowsDirectoryLookupStatus.NotObserved);
                    if (match.IsDirectory != directory || match.LogicalBytes != expectedLength ||
                        match.CreationTime is null || match.LastWriteTime is null || match.ChangeTime is null)
                        return new(WindowsDirectoryLookupStatus.MetadataMismatch);
                    return new(WindowsDirectoryLookupStatus.Observed, match);
                }
                if (status != WindowsDirectoryBatchReadStatus.Data) return new(WindowsDirectoryLookupStatus.Unavailable);
                if (batch == MaximumBatches) return new(WindowsDirectoryLookupStatus.LimitReached);
                if (!WindowsDirectoryMetadataParser.TryParse(buffer, out var parsed) || parsed is null)
                    return new(WindowsDirectoryLookupStatus.Malformed);
                // Строгий первый этап: парсер не сохраняет имена пропущенных объектов.
                // Поэтому единственность имени при наличии небезопасных записей не доказана.
                if (parsed.SkippedUnsafe != 0) return new(WindowsDirectoryLookupStatus.UnsafeOrAmbiguous);
                examined += parsed.Entries.Count + parsed.SkippedDotEntries;
                if (examined > MaximumRecords) return new(WindowsDirectoryLookupStatus.LimitReached);
                foreach (var item in parsed.Entries)
                {
                    if (token.IsCancellationRequested) return new(WindowsDirectoryLookupStatus.Cancelled);
                    if (!item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                    if (match is not null || !item.Name.Equals(name, StringComparison.Ordinal))
                        return new(WindowsDirectoryLookupStatus.UnsafeOrAmbiguous);
                    match = item;
                }
            }
            return new(WindowsDirectoryLookupStatus.LimitReached);
        }
        finally { Array.Clear(buffer); }
    }
}
