using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Cleaner;

namespace DiskPulse.PulseModule.Views;

public enum NvmeHistoryMetric { Temperature, UsedEndurance }
public sealed record NvmeHistoryChartPoint(DateTimeOffset ObservedAt, double TimeFraction, int Value, double ValueFraction);
public sealed record NvmeHistoryChartProjection(IReadOnlyList<NvmeHistoryChartPoint> Points, int? Minimum, int? Maximum);

/// <summary>Два независимых графика фактических точек, без прогноза и
/// интерполяции между отсутствующими измерениями.</summary>
public sealed class NvmeHealthHistoryChartView : UserControl
{
    private static string L(string ru, string en) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? ru : en;

    public NvmeHealthHistoryChartView(IReadOnlyList<NvmeHealthSample> samples)
    {
        var panel = new StackPanel { Spacing = 5 };
        AddMetric(panel, samples, NvmeHistoryMetric.Temperature,
            L("Температура (°C)", "Temperature (°C)"), Brush.Parse("#6AD9D7"));
        AddMetric(panel, samples, NvmeHistoryMetric.UsedEndurance,
            L("Использованный ресурс (%) · 255 означает ≥255", "Endurance used (%) · 255 means ≥255"),
            Brush.Parse("#F2BA72"));
        if (samples.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = L($"Период: {samples.Min(x => x.ObservedAtUtc).ToLocalTime():g} – {samples.Max(x => x.ObservedAtUtc).ToLocalTime():g}",
                    $"Period: {samples.Min(x => x.ObservedAtUtc).ToLocalTime():g} – {samples.Max(x => x.ObservedAtUtc).ToLocalTime():g}"),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.8
            });
        }
        Content = panel;
    }

    private static void AddMetric(StackPanel panel, IReadOnlyList<NvmeHealthSample> samples,
        NvmeHistoryMetric metric, string label, IBrush brush)
    {
        var projected = Project(samples, metric);
        string limits = projected.Minimum.HasValue
            ? $"{projected.Minimum} … {projected.Maximum}" : "—";
        panel.Children.Add(new TextBlock
        {
            Text = $"{label} · {limits}", TextWrapping = TextWrapping.Wrap
        });
        if (projected.Points.Count == 0) return;
        panel.Children.Add(new Plot(projected.Points, brush)
        {
            MinHeight = 68, Height = 68, HorizontalAlignment = HorizontalAlignment.Stretch
        });
    }

    public static NvmeHistoryChartProjection Project(IReadOnlyList<NvmeHealthSample> samples, NvmeHistoryMetric metric)
    {
        // Один аппаратный ID, не смешиваем namespace/контроллеры.
        if (samples.Count is 0 or > 2160 || samples.Select(x => x.DeviceKey).Distinct(StringComparer.Ordinal).Count() != 1)
            return new([], null, null);
        var ordered = samples.OrderBy(x => x.ObservedAtUtc).ToArray();
        if (ordered.Select(x => x.ObservedAtUtc).Distinct().Count() != ordered.Length) return new([], null, null);
        var values = ordered.Select(x => (sample: x, value: metric switch
        {
            NvmeHistoryMetric.Temperature => (int?)x.CompositeTemperatureCelsius,
            NvmeHistoryMetric.UsedEndurance => x.PercentageUsed,
            _ => null
        })).Where(x => x.value.HasValue).ToArray();
        if (values.Length == 0) return new([], null, null);
        int minimum = values.Min(x => x.value!.Value), maximum = values.Max(x => x.value!.Value);
        long total = (ordered[^1].ObservedAtUtc - ordered[0].ObservedAtUtc).Ticks;
        var points = values.Select(x => new NvmeHistoryChartPoint(x.sample.ObservedAtUtc,
            total == 0 ? 0.5 : (double)(x.sample.ObservedAtUtc - ordered[0].ObservedAtUtc).Ticks / total,
            x.value!.Value, maximum == minimum ? 0.5 : (double)(x.value.Value - minimum) / (maximum - minimum))).ToArray();
        return new(points, minimum, maximum);
    }

    private sealed class Plot(IReadOnlyList<NvmeHistoryChartPoint> points, IBrush brush) : Control
    {
        private static readonly Pen GridPen = new(Brush.Parse("#2A3B4D"), 1);
        public override void Render(DrawingContext context)
        {
            base.Render(context);
            double width = Bounds.Width - 12, height = Bounds.Height - 12;
            if (width <= 0 || height <= 0) return;
            for (int i = 0; i <= 2; i++)
            {
                double y = 6 + height * i / 2;
                context.DrawLine(GridPen, new Point(6, y), new Point(6 + width, y));
            }
            // Каждая точка имеет свой X по реальному времени. Пропуски не нули.
            foreach (var point in points)
            {
                var center = new Point(6 + width * point.TimeFraction, 6 + height * (1 - point.ValueFraction));
                context.DrawEllipse(brush, null, center, 2.2, 2.2);
            }
        }
    }
}
