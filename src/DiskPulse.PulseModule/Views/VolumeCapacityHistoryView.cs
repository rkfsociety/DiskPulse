using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Cleaner;

namespace DiskPulse.PulseModule.Views;

public sealed record VolumeCapacityChartPoint(double X, double Y, bool ConnectToPrevious);

/// <summary>Pure read-only projection of actual observations for exactly one logical volume.</summary>
public sealed record VolumeCapacityChartData(
    IReadOnlyList<VolumeCapacitySample> Samples,
    IReadOnlyList<VolumeCapacityChartPoint> Points,
    long? MinimumFreeBytes,
    long? MaximumFreeBytes,
    VolumeCapacityChange? Change,
    bool CapacityChanged);

/// <summary>
/// Compact view of persisted volume measurements. Caller owns the I/O lifecycle:
/// this control neither reads disk metadata nor creates/repairs a history store.
/// </summary>
public sealed class VolumeCapacityHistoryView : UserControl
{
    private static bool Russian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
    private static string L(string ru, string en) => Russian ? ru : en;
    private static readonly TimeSpan MaximumConnectedGap = TimeSpan.FromHours(24);

    private readonly StackPanel _content = new() { Spacing = 5, MinWidth = 0 };
    private readonly CapacityChart _chart = new()
    {
        Height = 96, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, ClipToBounds = true
    };

    private readonly Border _chartFrame;
    private readonly bool _showHeading;

    public VolumeCapacityHistoryView(VolumeInventoryEntry volume, VolumeCapacityHistoryResult? result,
        VolumeCapacityTrend? trend = null, bool showHeading = true)
    {
        _showHeading = showHeading;
        _chartFrame = new Border
        {
            Background = Brush.Parse("#121B27"), CornerRadius = new CornerRadius(8),
            Child = _chart, ClipToBounds = true
        };
        var card = new Border
        {
            Child = _content,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10),
            MinWidth = 0
        };
        card.Classes.Add("inner-card");
        Content = card;
        SetResult(volume, result, trend);
    }

    /// <summary>
    /// Replace the selected volume and measurement snapshot together. Does not
    /// retain a stale result when the caller changes device or loses access.
    /// </summary>
    public void SetResult(VolumeInventoryEntry volume, VolumeCapacityHistoryResult? result, VolumeCapacityTrend? trend = null)
    {
        _content.Children.Clear();
        var data = Project(volume, result);
        _chart.SetPoints(data.Points);
        if (_showHeading)
            _content.Children.Add(new TextBlock
            {
                Text = L("История свободного места", "Free space history"),
                FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap
            });
        if (!VolumeCapacityHistoryService.TryGetVolumeKey(volume, out var volumeKey))
        {
            _content.Children.Add(Note(L(
                "Для этого тома нет надёжного постоянного идентификатора истории.",
                "This volume has no verified stable history identity.")));
            return;
        }
        string? status = result?.Status switch
        {
            null => L("История ещё не прочитана.", "History has not been read."),
            VolumeCapacityHistoryStatus.BackupAvailable => L(
                "Показана предыдущая проверенная копия. Основная история требует восстановления.",
                "Showing the previous verified backup. Primary history requires recovery."),
            VolumeCapacityHistoryStatus.RecoveryRequired => L(
                "История требует явного восстановления; новые точки не записаны.",
                "History requires explicit recovery; no new points were saved."),
            VolumeCapacityHistoryStatus.Busy => L("История занята. Повторите обновление позже.",
                "History is busy. Refresh again later."),
            VolumeCapacityHistoryStatus.WriteBlocked => L(
                "Запись истории заблокирована неизвестным или небезопасным служебным файлом. Показаны ранее сохранённые точки; новые не записаны.",
                "History write is blocked by an unknown or unsafe storage file. Showing previously saved samples; no new points were saved."),
            VolumeCapacityHistoryStatus.Unavailable => L("История недоступна.",
                "History is unavailable."),
            _ => null
        };
        if (status is not null) _content.Children.Add(Note(status));
        if (data.Samples.Count == 0)
        {
            // Neither absent counters nor read errors turn into a zero-filled chart.
            _content.Children.Add(Note(L("Сохранённых измерений этого тома нет.", "No saved measurements for this volume.")));
            return;
        }

        var first = data.Samples[0];
        var latest = data.Samples[^1];
        _content.Children.Add(Note(L(
            $"Точек: {data.Samples.Count:N0} · Последняя: {latest.ObservedAt.ToLocalTime():g}",
            $"Samples: {data.Samples.Count:N0} · Latest: {latest.ObservedAt.ToLocalTime():g}")));
        if (result?.Status == VolumeCapacityHistoryStatus.RecoveryRequired)
            _content.Children.Add(Note(L("Доступные точки относятся к резервной копии.", "Available points come from the backup.")));

        var metrics = new WrapPanel { Orientation = Orientation.Horizontal };
        metrics.Children.Add(Metric(L("Всего", "Total"), latest.TotalBytes));
        metrics.Children.Add(Metric(L("Свободно", "Free"), latest.FreeBytes));
        metrics.Children.Add(Metric(L("Занято", "Used"), latest.UsedBytes));
        if (latest.AvailableBytes is long available && available != latest.FreeBytes)
            metrics.Children.Add(Metric(L("Доступно", "Available"), available));
        _content.Children.Add(metrics);

        var minimum = FormatBytes(data.MinimumFreeBytes);
        var maximum = FormatBytes(data.MaximumFreeBytes);
        // Keep small, real changes distinguishable even if human-readable
        // rounded units coincide at both ends of a tight scale.
        if (minimum == maximum && data.MinimumFreeBytes != data.MaximumFreeBytes)
        {
            minimum = FormatExactBytes(data.MinimumFreeBytes);
            maximum = FormatExactBytes(data.MaximumFreeBytes);
        }
        var scale = data.MinimumFreeBytes == data.MaximumFreeBytes
            ? L($"Свободно: {minimum} (без изменения)", $"Free: {minimum} (unchanged)")
            : L($"Шкала: верх {maximum} · низ {minimum}", $"Scale: top {maximum} · bottom {minimum}");
        _content.Children.Add(Note(scale));

        if (data.Samples.Count > 1)
        {
            AutomationProperties.SetName(_chart, L(
                $"График измерений свободного места. {scale}. Точек: {data.Samples.Count}.",
                $"Measured free-space chart. {scale}. Samples: {data.Samples.Count}."));
            _content.Children.Add(_chartFrame);
            var axis = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), MinWidth = 0 };
            var start = Note(first.ObservedAt.ToLocalTime().ToString("g"));
            var end = Note(latest.ObservedAt.ToLocalTime().ToString("g"));
            end.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(end, 1);
            axis.Children.Add(start);
            axis.Children.Add(end);
            _content.Children.Add(axis);
            _content.Children.Add(Note(L(
                "Реальные даты; разрывы более 24 ч и изменения ёмкости не соединяются.",
                "Actual timestamps; gaps over 24 h and capacity changes are not connected.")));
        }
        else
        {
            _content.Children.Add(Note(L("Одна точка — динамика пока неизвестна.", "One sample; the trend is not known yet.")));
        }

        if (data.CapacityChanged)
            _content.Children.Add(Note(L("Ёмкость тома менялась; общее изменение свободного места не сравнивается.",
                "Volume capacity changed; an overall free-space delta is not compared.")));
        else if (data.Change is { } change)
            _content.Children.Add(Note(L(
                $"Изменение свободного места между первой и последней точкой: {FormatDelta(change.FreeDeltaBytes)}",
                $"Free-space change between first and last samples: {FormatDelta(change.FreeDeltaBytes)}")));

        // Проекция вычисляется снаружи, на том же снимке метаданных. Не
        // показываем числовую оценку для иного тома/старой истории.
        if (trend is { Status: VolumeCapacityTrendStatus.Increasing or VolumeCapacityTrendStatus.Decreasing } &&
            (trend.VolumeKey != volumeKey || trend.CapacityBytes != latest.TotalBytes ||
             trend.CapacityBytes != volume.TotalBytes || trend.LatestObservedAt != latest.ObservedAt ||
             result?.Status is not (VolumeCapacityHistoryStatus.Available or VolumeCapacityHistoryStatus.Saved
                 or VolumeCapacityHistoryStatus.Unchanged)))
            trend = null;
        _content.Children.Add(Note(DescribeTrend(trend)));
    }

    /// <summary>
    /// X is elapsed UTC time, not observation index. Y is the explicitly labeled
    /// observed range of free bytes. No interpolation across a missing day.
    /// This method is usable from pure synthetic tests without an Avalonia window.
    /// </summary>
    public static VolumeCapacityChartData Project(
        VolumeInventoryEntry volume, VolumeCapacityHistoryResult? result)
    {
        if (result is null || !VolumeCapacityHistoryService.TryGetVolumeKey(volume, out var key)
            || result.Status is VolumeCapacityHistoryStatus.Busy or VolumeCapacityHistoryStatus.Unavailable
                or VolumeCapacityHistoryStatus.Empty)
            return new([], [], null, null, null, false);

        var samples = result.Samples
            .Where(s => s.VolumeKey == key && s.TotalBytes >= 0 && s.FreeBytes >= 0 && s.FreeBytes <= s.TotalBytes
                && (s.AvailableBytes is null || s.AvailableBytes >= 0 && s.AvailableBytes <= s.FreeBytes))
            .GroupBy(s => s.ObservedAt)
            .Where(group => group.Distinct().Count() == 1)
            .Select(group => group.First())
            .OrderByDescending(s => s.ObservedAt)
            .Take(VolumeCapacityHistoryService.MaximumSamplesPerVolume)
            .Reverse()
            .ToArray();

        if (samples.Length == 0) return new([], [], null, null, null, false);
        long minimum = samples.Min(s => s.FreeBytes), maximum = samples.Max(s => s.FreeBytes);
        var first = samples[0];
        var last = samples[^1];
        var duration = last.ObservedAt - first.ObservedAt;
        bool capacityChanged = samples.Any(sample => sample.TotalBytes != first.TotalBytes);
        var points = new VolumeCapacityChartPoint[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            var x = duration > TimeSpan.Zero ? (sample.ObservedAt - first.ObservedAt).Ticks / (double)duration.Ticks : 0.5;
            // Difference in the integer domain preserves byte increments even
            // when capacities exceed the exact integer range of a double.
            var y = maximum != minimum ? (maximum - sample.FreeBytes) / (double)(maximum - minimum) : 0.5;
            var connects = i > 0 && sample.ObservedAt - samples[i - 1].ObservedAt <= MaximumConnectedGap
                && sample.TotalBytes == samples[i - 1].TotalBytes;
            points[i] = new(x, y, connects);
        }
        return new(samples, points, minimum, maximum,
            !capacityChanged && samples.Length > 1 ? VolumeCapacityHistoryService.Compare(first, last) : null,
            capacityChanged);
    }

    private static string DescribeTrend(VolumeCapacityTrend? trend)
    {
        if (trend is { Status: VolumeCapacityTrendStatus.Increasing or VolumeCapacityTrendStatus.Decreasing,
            FreeBytesPerDay: double rate, DirectionAgreement: double agreement,
            ObservedSpan: TimeSpan span, LatestObservedAt: DateTimeOffset latest } &&
            double.IsFinite(rate) && double.IsFinite(agreement))
        {
            string speed = FormatQuantity(Math.Abs(rate));
            string text = rate < 0
                ? L($"Оценка: свободное место уменьшается примерно на {speed}/сут.", $"Estimate: free space falls by about {speed}/day.")
                : L($"Оценка: свободное место увеличивается примерно на {speed}/сут.", $"Estimate: free space rises by about {speed}/day.");
            text += " " + L(
                $"{trend.ObservationCount:N0} измерений за {span.TotalDays:0.#} сут.; согласованность направления {agreement:P0} (не вероятность), на {latest.ToLocalTime():g}.",
                $"{trend.ObservationCount:N0} measurements over {span.TotalDays:0.#} days; direction agreement {agreement:P0} (not probability), as of {latest.ToLocalTime():g}.");
            if (rate < 0)
                text += " " + (trend.EstimatedDaysToZero is double days && double.IsFinite(days) && days > 0
                    ? days < 1
                        ? L("От последнего замера до нуля: менее суток при том же темпе.", "From latest sample to zero: less than a day at the same rate.")
                        : L($"От последнего замера до нуля: около {days:0.#} сут. при том же темпе.", $"From latest sample to zero: about {days:0.#} days at the same rate.")
                    : L("Надёжной оценки срока до нуля нет.", "No reliable time-to-zero estimate."));
            return text;
        }

        return trend?.Status switch
        {
            VolumeCapacityTrendStatus.InsufficientHistory => L(
                "Оценка недоступна: нужны измерения минимум за 5 разных дней с интервалом наблюдения не менее 7 суток, без разрывов более 72 ч.",
                "Estimate unavailable: need measurements on at least 5 different days spanning 7 days, without gaps over 72 h."),
            VolumeCapacityTrendStatus.Stale => L("Оценка недоступна: последняя точка старше 48 ч.", "Estimate unavailable: latest sample is over 48 h old."),
            VolumeCapacityTrendStatus.CapacityChanged => L("Оценка недоступна: ёмкость тома менялась.", "Estimate unavailable: volume capacity changed."),
            VolumeCapacityTrendStatus.CurrentReadingChanged => L("Оценка недоступна: текущее свободное место существенно отличается от последней точки.",
                "Estimate unavailable: current free space differs substantially from the latest sample."),
            VolumeCapacityTrendStatus.Unstable => L("Оценка недоступна: нет устойчивого изменения или данные противоречивы.", "Estimate unavailable: no stable change or inconsistent data."),
            VolumeCapacityTrendStatus.LatestEmpty => L("Оценка не нужна: последнее измерение свободного места — ноль.", "No estimate needed: latest measured free space is zero."),
            _ => L("Оценка недоступна: нужна актуальная подтверждённая история тома.", "Estimate unavailable: current verified volume history is required.")
        };
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.85, FontSize = 12
    };

    private static Control Metric(string title, long bytes)
    {
        var panel = new StackPanel { Spacing = 1, Margin = new Thickness(0, 0, 18, 3) };
        panel.Children.Add(Note(title));
        panel.Children.Add(new TextBlock { Text = FormatBytes(bytes), FontSize = 16, FontWeight = FontWeight.SemiBold });
        return panel;
    }

    private static string FormatDelta(long delta) =>
        (delta > 0 ? "+" : delta < 0 ? "−" : "") + FormatBytes(Math.Abs(delta));

    private static string FormatExactBytes(long? bytes) =>
        bytes is long value ? $"{value:N0} {L("Б", "B")}" : "—";

    private static string FormatBytes(long? value)
    {
        if (value is not long bytes || bytes < 0) return "—";
        return FormatQuantity(bytes);
    }

    private static string FormatQuantity(double number)
    {
        if (!double.IsFinite(number) || number < 0) return "—";
        string[] units = Russian ? ["Б", "КиБ", "МиБ", "ГиБ", "ТиБ", "ПиБ", "ЭиБ"]
            : ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        int index = 0;
        while (number >= 1024 && index < units.Length - 1)
        {
            number /= 1024;
            index++;
        }
        return $"{number:0.##} {units[index]}";
    }

    /// <summary>One bounded, static render; no animation, timer or child per sample.</summary>
    private sealed class CapacityChart : Control
    {
        private static readonly Pen GridPen = new(Brush.Parse("#2A3B4D"), 1);
        private static readonly IBrush ActiveBrush = Brush.Parse("#6AD9D7");
        private static readonly Pen SeriesPen = new(ActiveBrush, 1.5);
        private IReadOnlyList<VolumeCapacityChartPoint> _points = [];

        public void SetPoints(IReadOnlyList<VolumeCapacityChartPoint> points)
        {
            _points = points;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            double width = Bounds.Width - 16, height = Bounds.Height - 16;
            if (width <= 0 || height <= 0 || _points.Count == 0) return;
            Point Position(VolumeCapacityChartPoint point) => new(8 + point.X * width, 8 + point.Y * height);
            for (int i = 0; i < 3; i++)
            {
                double y = 8 + i * height / 2;
                context.DrawLine(GridPen, new Point(8, y), new Point(8 + width, y));
            }
            double radius = _points.Count > 120 ? 1 : 2;
            for (int i = 0; i < _points.Count; i++)
            {
                Point current = Position(_points[i]);
                if (i > 0 && _points[i].ConnectToPrevious)
                    context.DrawLine(SeriesPen, Position(_points[i - 1]), current);
                context.DrawEllipse(ActiveBrush, null, current, radius, radius);
            }
        }
    }
}
