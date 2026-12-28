using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Cleaner;

namespace DiskPulse.PulseModule.Views;

public sealed record FolderHistoryPlotPoint(double X, double Y, bool Partial, bool ConnectToPrevious);
public sealed record FolderHistoryPlot(IReadOnlyList<VolumeFolderHistoryPoint> Samples,
    IReadOnlyList<FolderHistoryPlotPoint> Points, long? Minimum, long? Maximum, long? LastObservedDelta);

/// <summary>Проекция числовых наблюдений. Ни чтения диска, ни таймеров, ни искусственных точек.</summary>
public static class VolumeFolderHistoryView
{
    private static bool Russian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
    private static string L(string ru, string en) => Russian ? ru : en;
    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
    private static string Bytes(long? count) => count is long value ? $"{value:N0} {L("Б", "B")}" : "—";

    public static FolderHistoryPlot Project(VolumeFolderHistoryResult result, string volumeKey, string folder)
    {
        if (result.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial or VolumeFileIndexStatus.Empty))
            return new([], [], null, null, null);
        var samples = (result.Points ?? []).Where(p => p.VolumeKey == volumeKey && p.RelativeFolder == folder &&
                p.Files >= 0 && p.Directories >= 0 && p.LogicalBytes is not < 0)
            .GroupBy(p => p.ObservedAtUtc).Where(g => g.Distinct().Count() == 1).Select(g => g.First())
            .OrderByDescending(p => p.ObservedAtUtc).Take(1024).Reverse().ToArray();
        var known = samples.Where(p => p.LogicalBytes.HasValue).ToArray();
        if (known.Length == 0) return new(samples, [], null, null, null);
        long minimum = known.Min(p => p.LogicalBytes!.Value), maximum = known.Max(p => p.LogicalBytes!.Value);
        long duration = (samples[^1].ObservedAtUtc - samples[0].ObservedAtUtc).Ticks;
        var points = new List<FolderHistoryPlotPoint>();
        for (int i = 0; i < samples.Length; i++)
        {
            var p = samples[i];
            if (p.LogicalBytes is not long bytes) continue;
            bool connects = i > 0 && p.CompleteCoverage && samples[i - 1].CompleteCoverage &&
                samples[i - 1].LogicalBytes.HasValue &&
                p.ObservedAtUtc - samples[i - 1].ObservedAtUtc <= TimeSpan.FromDays(3);
            // Вычитание целых байтов до double сохраняет мелкие изменения больших размеров.
            double x = duration == 0 ? 0.5 : (p.ObservedAtUtc - samples[0].ObservedAtUtc).Ticks / (double)duration;
            double y = maximum == minimum ? 0.5 : (maximum - bytes) / (double)(maximum - minimum);
            points.Add(new(x, y, !p.CompleteCoverage, connects));
        }
        long? delta = samples.Length >= 2 && samples[^2].CompleteCoverage && samples[^1].CompleteCoverage &&
            samples[^2].LogicalBytes is long before && samples[^1].LogicalBytes is long after ? after - before : null;
        return new(samples, points, minimum, maximum, delta);
    }

    public static Control Create(VolumeFolderHistoryResult result, string volumeKey, string folder)
    {
        var box = new StackPanel { Spacing = 5 };
        var projection = Project(result, volumeKey, folder);
        box.Children.Add(new TextBlock
        {
            Text = L("История логического размера папки", "Folder logical size history"),
            FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap
        });
        box.Children.Add(Note(folder.Length == 0 ? L("Корень тома", "Volume root") : folder));
        if (result.Settings is { } settings)
            box.Children.Add(Note(L($"Хранение: {settings.RetentionDays} дней, до {settings.MaximumPoints} точек по всем томам и папкам, файл до 2 МиБ.",
                $"Retention: {settings.RetentionDays} days, up to {settings.MaximumPoints} points across all volumes and folders, file up to 2 MiB.")));
        if (projection.Samples.Count == 0)
        {
            box.Children.Add(Note(L("Сохранённых наблюдений этой папки в пределах срока хранения нет.", "No stored observations of this folder within retention.")));
            return box;
        }
        var first = projection.Samples[0];
        var latest = projection.Samples[^1];
        box.Children.Add(Note(L($"Точек: {projection.Samples.Count:N0} · Последнее наблюдение: {latest.ObservedAtUtc.ToLocalTime():g}",
            $"Samples: {projection.Samples.Count:N0} · Latest observation: {latest.ObservedAtUtc.ToLocalTime():g}")));
        if (projection.Points.Count > 0)
        {
            string scale = L($"Наблюдаемые логические байты · верх {Bytes(projection.Maximum)} · низ {Bytes(projection.Minimum)}",
                $"Observed logical bytes · top {Bytes(projection.Maximum)} · bottom {Bytes(projection.Minimum)}");
            box.Children.Add(Note(scale));
            var chart = new FolderHistoryChart(projection.Points)
            {
                Height = 96, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0, ClipToBounds = true
            };
            AutomationProperties.SetName(chart, scale);
            box.Children.Add(new Border { Background = Brush.Parse("#121B27"), CornerRadius = new CornerRadius(8), Child = chart });
            var axis = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
            var end = Note(latest.ObservedAtUtc.ToLocalTime().ToString("g"));
            end.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(end, 1);
            axis.Children.Add(Note(first.ObservedAtUtc.ToLocalTime().ToString("g")));
            axis.Children.Add(end);
            box.Children.Add(axis);
            box.Children.Add(Note(L("Бирюзовые точки — полное покрытие, янтарные — частичное. Неизвестный размер не рисуется. Линии только между соседними полными наблюдениями с разрывом до 3 дней.",
                "Teal points: complete coverage; amber: partial. Unknown lengths are not plotted. Lines connect adjacent complete observations at most 3 days apart.")));
        }
        if (projection.LastObservedDelta is long delta)
            box.Children.Add(Note(L($"Изменение наблюдаемой логической суммы между последними двумя полными точками: {delta:+#,0;-#,0;0} Б.",
                $"Change in observed logical total between the last two complete points: {delta:+#,0;-#,0;0} B.")));
        else box.Children.Add(Note(L("Сопоставимое изменение пока неизвестно: нужны две соседние полные точки с известным размером.",
            "Comparable change is unknown: two adjacent complete points with known lengths are needed.")));
        box.Children.Add(Note(L("Последние 10 наблюдений. Суммы по путям, не физические байты; неполные точки не подтверждают рост или удаление.",
            "Latest 10 observations. Totals by path, not physical bytes; partial points do not establish growth or deletion.")));
        foreach (var p in projection.Samples.TakeLast(10).Reverse())
            box.Children.Add(Note(L($"{p.ObservedAtUtc.ToLocalTime():g} · {Bytes(p.LogicalBytes)} · {p.Files:N0} файловых записей, {p.Directories:N0} папок · {(p.CompleteCoverage ? "полное покрытие" : "неполное покрытие")}",
                $"{p.ObservedAtUtc.ToLocalTime():g} · {Bytes(p.LogicalBytes)} · {p.Files:N0} file records, {p.Directories:N0} folder records · {(p.CompleteCoverage ? "complete coverage" : "partial coverage")}")));
        return box;
    }

    private sealed class FolderHistoryChart(IReadOnlyList<FolderHistoryPlotPoint> points) : Control
    {
        private static readonly Pen GridPen = new(Brush.Parse("#2A3B4D"), 1);
        private static readonly IBrush Active = Brush.Parse("#6AD9D7");
        private static readonly IBrush Partial = Brush.Parse("#D9B66A");
        private static readonly Pen SeriesPen = new(Active, 1.5);
        public override void Render(DrawingContext context)
        {
            base.Render(context);
            double width = Bounds.Width - 16, height = Bounds.Height - 16;
            if (width <= 0 || height <= 0 || points.Count == 0) return;
            Point Position(FolderHistoryPlotPoint p) => new(8 + p.X * width, 8 + p.Y * height);
            for (int i = 0; i < 3; i++)
            {
                double y = 8 + i * height / 2;
                context.DrawLine(GridPen, new Point(8, y), new Point(8 + width, y));
            }
            double radius = points.Count > 120 ? 1 : 2;
            for (int i = 0; i < points.Count; i++)
            {
                Point current = Position(points[i]);
                if (i > 0 && points[i].ConnectToPrevious)
                    context.DrawLine(SeriesPen, Position(points[i - 1]), current);
                context.DrawEllipse(points[i].Partial ? Partial : Active, null, current, radius, radius);
            }
        }
    }
}
