namespace Cleaner;

public enum VolumeCapacityTrendStatus
{
    Unavailable, InsufficientHistory, Stale, CapacityChanged, CurrentReadingChanged,
    Unstable, LatestEmpty, Increasing, Decreasing
}

/// <summary>Осторожная оценка по сохранённым измерениям одного логического тома.
/// DirectionAgreement — доля попарных наклонов того же знака, не вероятность прогноза.</summary>
public sealed record VolumeCapacityTrend(
    VolumeCapacityTrendStatus Status, int ObservationCount = 0, TimeSpan? ObservedSpan = null,
    DateTimeOffset? LatestObservedAt = null, double? FreeBytesPerDay = null,
    double? DirectionAgreement = null, double? EstimatedDaysToZero = null,
    string? VolumeKey = null, long? CapacityBytes = null);

/// <summary>Чистая проекция числовой истории. Не обращается к томам, не подставляет
/// пропуски и не строит прогноз из текущего несохранённого измерения.</summary>
public static class VolumeCapacityTrendService
{
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);
    private static readonly TimeSpan MaximumAge = TimeSpan.FromHours(48);
    private static readonly TimeSpan MinimumSpan = TimeSpan.FromDays(7);
    private static readonly TimeSpan MaximumGap = TimeSpan.FromHours(72);
    private const int MinimumDaysObserved = 5;
    private const double MinimumAgreement = 0.8;
    private const long MinimumChangeBytes = 32L * 1024 * 1024;

    /// <summary>Ключи ровно по одной записи полной свежей инвентаризации, без угадывания
    /// при повторяющемся GUID. Вычисляется один раз на снимок вне UI-потока.</summary>
    public static IReadOnlySet<string> GetFreshUniqueVolumeKeys(VolumeInventorySnapshot snapshot, DateTimeOffset now)
    {
        if (!snapshot.Complete || snapshot.Volumes.Count > VolumeInventoryService.MaximumVolumes ||
            snapshot.ObservedAt > now || now - snapshot.ObservedAt > TimeSpan.FromMinutes(2))
            return new HashSet<string>(StringComparer.Ordinal);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var volume in snapshot.Volumes)
        {
            // Даже строка с недоступным/неизвестным видом того же GUID
            // создаёт неоднозначность. Подмена вида здесь только для проверки
            // коллизии идентификатора; не допускает такой том к прогнозу.
            if (!VolumeCapacityHistoryService.TryGetVolumeKey(
                volume with { Kind = VolumeInventoryKind.Fixed }, out var key)) continue;
            if (!seen.Add(key)) ambiguous.Add(key);
            if (volume.Kind is VolumeInventoryKind.Fixed or VolumeInventoryKind.Removable) unique.Add(key);
        }
        unique.ExceptWith(ambiguous);
        return unique;
    }

    /// <summary>
    /// verifiedUniqueInventory — полная свежая инвентаризация с ровно одним
    /// выбранным GUID. Используется только для проверки принадлежности и
    /// актуальности, текущая несохранённая ёмкость/свободное место не входит в оценку.
    /// </summary>
    public static VolumeCapacityTrend Estimate(VolumeInventoryEntry volume,
        VolumeCapacityHistoryResult? history, DateTimeOffset now, bool verifiedUniqueInventory)
    {
        if (!verifiedUniqueInventory || !VolumeCapacityHistoryService.TryGetVolumeKey(volume, out var key) ||
            volume.Availability != VolumeInventoryAvailability.Available ||
            volume.TotalBytes is not long total || total <= 0 ||
            volume.FreeBytes is not long currentFree || currentFree < 0 || currentFree > total ||
            history is null || history.Status is not (VolumeCapacityHistoryStatus.Available
                or VolumeCapacityHistoryStatus.Saved or VolumeCapacityHistoryStatus.Unchanged) ||
            history.Samples.Count > VolumeCapacityHistoryService.MaximumSamples)
            return new(VolumeCapacityTrendStatus.Unavailable);

        // Данные других томов не используются даже для интерполяции.
        var selected = new List<VolumeCapacitySample>();
        DateTimeOffset? lastSeen = null;
        foreach (var sample in history.Samples)
        {
            if (sample.VolumeKey != key) continue;
            if (lastSeen is null || sample.ObservedAt > lastSeen.Value) lastSeen = sample.ObservedAt;
            var age = now - sample.ObservedAt;
            if (age < TimeSpan.Zero) return new(VolumeCapacityTrendStatus.Unstable);
            if (age > Window) continue;
            if (sample.TotalBytes <= 0 || sample.FreeBytes < 0 || sample.FreeBytes > sample.TotalBytes ||
                sample.AvailableBytes is long available && (available < 0 || available > sample.FreeBytes))
                return new(VolumeCapacityTrendStatus.Unstable);
            selected.Add(sample);
        }
        if (selected.Count == 0) return lastSeen.HasValue
            ? new(VolumeCapacityTrendStatus.Stale, LatestObservedAt: lastSeen, VolumeKey: key, CapacityBytes: total)
            : new(VolumeCapacityTrendStatus.InsufficientHistory);

        // Конфликт времени наблюдения не скрываем выбором одной записи.
        var unique = new List<VolumeCapacitySample>();
        foreach (var group in selected.GroupBy(s => s.ObservedAt))
        {
            var first = group.First();
            if (group.Any(s => s != first)) return new(VolumeCapacityTrendStatus.Unstable);
            unique.Add(first);
        }
        // Ограничиваем влияние частых ручных обновлений: одна последняя
        // фактическая точка за календарный день UTC, максимум 31 день.
        var daily = unique.GroupBy(s => s.ObservedAt.UtcDateTime.Date)
            .Select(g => g.MaxBy(s => s.ObservedAt)!)
            .OrderBy(s => s.ObservedAt).ToArray();
        var latest = daily[^1];
        var span = latest.ObservedAt - daily[0].ObservedAt;
        VolumeCapacityTrend NoEstimate(VolumeCapacityTrendStatus status) =>
            new(status, daily.Length, span, latest.ObservedAt, VolumeKey: key, CapacityBytes: total);

        if (now - latest.ObservedAt > MaximumAge) return NoEstimate(VolumeCapacityTrendStatus.Stale);
        // Любое изменение ёмкости в окне, даже до отбрасывания лишних
        // внутридневных точек, делает такой ряд несопоставимым.
        if (latest.TotalBytes != total || unique.Any(s => s.TotalBytes != total))
            return NoEstimate(VolumeCapacityTrendStatus.CapacityChanged);
        long minimumChange = Math.Max(MinimumChangeBytes, total / 1000);
        // Сильное расхождение свежего показания с последней сохранённой
        // точкой: не выдаём оценку, основанную на старых условиях.
        if (Math.Abs(currentFree - latest.FreeBytes) > minimumChange ||
            (currentFree == 0) != (latest.FreeBytes == 0))
            return NoEstimate(VolumeCapacityTrendStatus.CurrentReadingChanged);
        if (latest.FreeBytes == 0) return NoEstimate(VolumeCapacityTrendStatus.LatestEmpty);
        if (daily.Length < MinimumDaysObserved || span < MinimumSpan)
            return NoEstimate(VolumeCapacityTrendStatus.InsufficientHistory);
        for (int i = 1; i < daily.Length; i++)
            if (daily[i].ObservedAt - daily[i - 1].ObservedAt > MaximumGap)
                return NoEstimate(VolumeCapacityTrendStatus.InsufficientHistory);

        // Theil–Sen: медиана попарных наклонов по реальному времени.
        // Считаем разность в целочисленном домене до double, сохраняем
        // изменения даже для больших ёмкостей; O(31²), без сетки/заполнения.
        var slopes = new List<double>(daily.Length * (daily.Length - 1) / 2);
        for (int i = 0; i < daily.Length; i++)
            for (int j = i + 1; j < daily.Length; j++)
            {
                double elapsedDays = (daily[j].ObservedAt - daily[i].ObservedAt).TotalDays;
                slopes.Add((daily[j].FreeBytes - daily[i].FreeBytes) / elapsedDays);
            }
        slopes.Sort();
        int middle = slopes.Count / 2;
        double rate = slopes.Count % 2 == 1 ? slopes[middle] : (slopes[middle - 1] + slopes[middle]) / 2d;
        if (!double.IsFinite(rate) || rate == 0) return NoEstimate(VolumeCapacityTrendStatus.Unstable);
        int direction = Math.Sign(rate);
        double agreement = slopes.Count(s => Math.Sign(s) == direction) / (double)slopes.Count;
        long net = latest.FreeBytes - daily[0].FreeBytes;
        double magnitude = Math.Abs(rate) * span.TotalDays;
        if (agreement < MinimumAgreement || Math.Sign(net) != direction || Math.Abs(net) < minimumChange ||
            !double.IsFinite(magnitude) || magnitude < minimumChange ||
            Math.Abs(net) < magnitude * 0.5d || Math.Abs(net) > magnitude * 2d ||
            (latest.FreeBytes - daily[^2].FreeBytes) * direction < -minimumChange)
            return NoEstimate(VolumeCapacityTrendStatus.Unstable);

        double? days = null;
        if (direction < 0)
        {
            double horizon = latest.FreeBytes / -rate;
            if (double.IsFinite(horizon) && horizon > (now - latest.ObservedAt).TotalDays &&
                horizon <= Math.Min(60d, span.TotalDays * 2))
                days = horizon;
        }
        return new(direction < 0 ? VolumeCapacityTrendStatus.Decreasing : VolumeCapacityTrendStatus.Increasing,
            daily.Length, span, latest.ObservedAt, rate, agreement, days, key, total);
    }
}
