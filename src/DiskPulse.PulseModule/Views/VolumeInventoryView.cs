using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Cleaner;

namespace DiskPulse.PulseModule.Views;

/// <summary>Read-only storage inventory. This view cannot alter cleanup selection or data.</summary>
public sealed class VolumeInventoryView : UserControl
{
    private readonly VolumeInventoryService _service = new();
    private readonly WindowsVolumeDiskMappingService _mapping = new();
    private readonly LinuxVolumeDiskMappingService _linuxMapping = new();
    private readonly LinuxDiskTemperatureService _linuxTemperature = new();
    private readonly WindowsDiskTemperatureService _windowsTemperature = new();
    private readonly VolumeCapacityHistoryService? _history;
    private readonly NvmeHealthHistoryService? _nvmeHistory;
    private readonly WrapPanel _rows = new()
    {
        Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly Grid _inventoryLayout = new()
    {
        RowSpacing = 12, ColumnDefinitions = new ColumnDefinitions("*"),
        RowDefinitions = new RowDefinitions("Auto,Auto")
    };
    private bool _sideInspector;
    private readonly Border _inspector = new()
    {
        IsVisible = false, VerticalAlignment = VerticalAlignment.Top,
        Classes = { "card" }, Padding = new Thickness(16)
    };
    private Border? _selectedCard;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _refresh = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private CancellationTokenSource? _activeRead;
    private CancellationTokenSource? _activeMappingRead;
    private bool _attached;
    private long _snapshotGeneration;

    private static bool Russian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
    private static string L(string ru, string en) => Russian ? ru : en;
    internal static string NavigationLabel => L("Накопители", "Drives");

    public VolumeInventoryView() : this(null) { }

    public VolumeInventoryView(string? dataDirectory)
    {
        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(dataDirectory))
        {
            _history = VolumeCapacityHistoryService.FromDataDirectory(dataDirectory);
            _nvmeHistory = new NvmeHealthHistoryService(dataDirectory);
        }
        _refresh.Content = L("Обновить список", "Refresh volumes");
        _refresh.Classes.Add("secondary-btn");
        AutomationProperties.SetName(_refresh, L("Обновить сведения о томах", "Refresh volume metadata"));
        var title = StyledText(L("Накопители", "Drives"), "inventory-title");
        var subtitle = StyledText(L("Ёмкость логических томов · только чтение",
            "Logical volume capacity · read-only"), "inventory-secondary");
        var heading = new StackPanel { Spacing = 3 };
        heading.Children.Add(title);
        heading.Children.Add(subtitle);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        header.Children.Add(heading);
        Grid.SetColumn(_refresh, 1);
        _refresh.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(_refresh);

        // Длинные пояснения доступны в одном месте, а не повторяются в карточках.
        var notes = new StackPanel { Spacing = 6 };
        notes.Children.Add(StyledText(L(
            "Включение тома в этот список не разрешает очистку. Тип — логический; модель и интерфейс накопителя можно проверить отдельно. SMART доступен только для поддерживаемых устройств по запросу; тип носителя требует других данных. Сетевые и неизвестные устройства не опрашиваются. Объём показывается по данным ОС (квоты могут ограничивать доступ). Точки монтирования не суммируются.",
            "Appearing here does not authorize cleanup. Type describes the logical volume. Drive model and interface can be checked separately. SMART is available on request only for supported devices; media type requires other data. Network and unknown devices are not probed. Capacity is reported by the OS (quotas may limit access). Mount points are not summed."), "inventory-secondary"));
        notes.Children.Add(StyledText(L(
            "Цвет полосы относится только к занятому объёму: от 85% — высокая заполненность, от 95% — почти полный том. Это не оценка здоровья устройства.",
            "Bar color refers only to capacity usage: from 85% high usage, from 95% nearly full. It is not a drive health score."), "inventory-secondary"));
        if (_history is not null)
            notes.Children.Add(StyledText(L(
                "Обновление списка сохраняет числовую историю томов Windows не чаще раза в час. Без имён файлов и путей.",
                "Refreshing the list records numerical Windows volume history at most once an hour. No file names or paths."), "inventory-secondary"));
        var info = Section(L("О данных и измерениях", "About data and measurements"), notes);
        var content = new StackPanel { Spacing = 12, Margin = new Thickness(0, 0, 0, 4) };
        _status.Classes.Add("inventory-secondary");
        var statusPanel = new Border { Child = _status, Padding = new Thickness(12, 8), Classes = { "inner-card" } };
        content.Children.Add(header);
        content.Children.Add(statusPanel);
        content.Children.Add(info);
        _rows.VerticalAlignment = VerticalAlignment.Top;
        _inventoryLayout.Children.Add(_rows);
        Grid.SetRow(_inspector, 1);
        _inventoryLayout.Children.Add(_inspector);
        content.Children.Add(_inventoryLayout);
        _inventoryLayout.SizeChanged += (_, e) => UpdateInventoryLayout(e.NewSize.Width);
        _rows.SizeChanged += (_, e) =>
        {
            // Реальная ширина сетки после выделения места панели подробностей.
            var cardWidth = GetCardWidth(e.NewSize.Width);
            if (cardWidth > 0 && (double.IsNaN(_rows.ItemWidth) || Math.Abs(_rows.ItemWidth - cardWidth) >= 1))
                _rows.ItemWidth = cardWidth;
        };
        Content = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };

        _refresh.Click += (_, _) => _ = ReloadAsync(recordObservation: true);
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            _ = ReloadAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            _activeRead?.Cancel();
            _activeMappingRead?.Cancel();
        };
    }

    private async Task ReloadAsync(bool recordObservation = false)
    {
        if (!_attached || _activeRead is not null) return;
        _activeMappingRead?.Cancel();
        _snapshotGeneration++;
        using var cts = new CancellationTokenSource();
        _activeRead = cts;
        _refresh.IsEnabled = false;
        _status.Text = L("Получение сведений о томах…", "Reading volume metadata…");
        CloseInspector();
        _rows.Children.Clear();
        try
        {
            // The OS may take time on a disconnected device; never block Avalonia's UI thread.
            var (snapshot, history, trends) = await Task.Run(() =>
            {
                var observed = _service.Read(cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                var now = DateTimeOffset.UtcNow;
                var saved = _history is null ? null : recordObservation ? _history.Record(observed, now) : _history.Read(now);
                var estimateAt = DateTimeOffset.UtcNow;
                var unique = VolumeCapacityTrendService.GetFreshUniqueVolumeKeys(observed, estimateAt);
                var estimates = new Dictionary<string, VolumeCapacityTrend>(StringComparer.Ordinal);
                if (saved is { } historyResult)
                {
                    var byKey = historyResult.Samples.GroupBy(s => s.VolumeKey, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
                    foreach (var volume in observed.Volumes)
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        if (!VolumeCapacityHistoryService.TryGetVolumeKey(volume, out var key) || !unique.Contains(key))
                            continue;
                        var selectedHistory = new VolumeCapacityHistoryResult(historyResult.Status,
                            byKey.TryGetValue(key, out var samples) ? samples : Array.Empty<VolumeCapacitySample>());
                        estimates[key] = VolumeCapacityTrendService.Estimate(volume, selectedHistory, estimateAt, verifiedUniqueInventory: true);
                    }
                }
                return (observed, saved, estimates);
            }, cts.Token);
            if (!_attached || cts.IsCancellationRequested) return;
            foreach (var volume in snapshot.Volumes)
                _rows.Children.Add(Render(volume, history, trends));
            _status.Text = snapshot.Volumes.Count == 0
                ? L("Доступных сведений о томах нет.", "No volume information is available.")
                : L($"Найдено: {snapshot.Volumes.Count}. Проверено: {snapshot.ObservedAt:g}.",
                    $"Detected: {snapshot.Volumes.Count}. Checked: {snapshot.ObservedAt:g}.");
            if (!snapshot.Complete)
                _status.Text += " " + L("Список может быть неполным.", "The list may be incomplete.");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_attached && !cts.IsCancellationRequested)
                _status.Text = L("Не удалось получить сведения. Повторите проверку.", "Volume metadata is unavailable. Try again.");
        }
        finally
        {
            _activeRead = null;
            if (_attached)
            {
                _refresh.IsEnabled = true;
                // Reattachment during cancellation must not reuse stale results.
                if (cts.IsCancellationRequested) _ = ReloadAsync();
            }
        }
    }

    /// <summary>Ширина одной карточки в DIP: 1–4 колонки с учётом фактического viewport.</summary>
    public static double GetCardWidth(double availableWidth)
    {
        if (!double.IsFinite(availableWidth) || availableWidth <= 0) return 0;
        int columns = (int)Math.Clamp(Math.Floor(availableWidth / 340d), 1d, 4d);
        // Округление вниз не создаёт лишний перенос от дробной ширины.
        return Math.Floor(availableWidth / columns);
    }

    /// <summary>Проекция наблюдаемой ёмкости; отсутствующие или противоречивые данные не заменяются нулём.</summary>
    public static (decimal? UsedPercent, string Level) DescribeUsage(VolumeInventoryEntry volume)
    {
        if (volume.TotalBytes is not long total || total <= 0 || volume.UsedBytes is not long used || used < 0 || used > total ||
            volume.FreeBytes is not long free || free < 0 || free != total - used)
            return (null, "unknown");
        decimal percent = (decimal)used * 100m / total;
        return (percent, percent >= 95m ? "critical" : percent >= 85m ? "high" : "normal");
    }

    private static TextBlock StyledText(string text, string style)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.Classes.Add(style);
        return block;
    }

    private static Expander Section(string title, Control? content = null)
    {
        var expander = new Expander
        {
            Header = title, Content = content, IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        expander.Classes.Add("inventory-expander");
        return expander;
    }

    private static StackPanel Metric(string name, long? bytes)
    {
        var column = new StackPanel { Spacing = 3 };
        column.Children.Add(StyledText(name, "inventory-secondary"));
        column.Children.Add(StyledText(Capacity(bytes), "inventory-value"));
        return column;
    }

    private Control Render(VolumeInventoryEntry volume, VolumeCapacityHistoryResult? history,
        IReadOnlyDictionary<string, VolumeCapacityTrend> trends)
    {
        var roots = volume.MountPaths.Count > 0
            ? string.Join(" · ", volume.MountPaths)
            : L("Точка монтирования отсутствует", "No mount point");
        string label = string.IsNullOrWhiteSpace(volume.Label) ? L("Без метки", "Unlabeled volume") : volume.Label;
        var title = StyledText(label, "inventory-volume-title");
        var mount = StyledText(roots, "inventory-mount");
        var details = StyledText($"{volume.FileSystem ?? "—"}  ·  {Kind(volume.Kind)}  ·  {Availability(volume.Availability)}", "inventory-secondary");

        var row = new StackPanel { Spacing = 10 };
        var identity = new StackPanel { Spacing = 3 };
        identity.Children.Add(title);
        identity.Children.Add(mount);
        identity.Children.Add(details);
        row.Children.Add(identity);

        var metrics = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
        metrics.Children.Add(Metric(L("Свободно", "Free"), volume.FreeBytes));
        var usedMetric = Metric(L("Занято", "Used"), volume.UsedBytes);
        Grid.SetColumn(usedMetric, 1);
        metrics.Children.Add(usedMetric);
        row.Children.Add(metrics);

        var (percent, level) = DescribeUsage(volume);
        var capacity = new StackPanel { Spacing = 5 };
        var total = StyledText(L($"Всего: {Capacity(volume.TotalBytes)}", $"Total: {Capacity(volume.TotalBytes)}"), "inventory-secondary");
        capacity.Children.Add(total);
        if (percent is decimal observedPercent)
        {
            var progress = new ProgressBar
            {
                Minimum = 0, Maximum = 100, Value = (double)observedPercent,
                HorizontalAlignment = HorizontalAlignment.Stretch, Height = 8
            };
            progress.Classes.Add("inventory-capacity");
            progress.Classes.Add("usage-" + level);
            AutomationProperties.SetName(progress, L($"Занято {observedPercent:0.#}%", $"Used {observedPercent:0.#}%"));
            capacity.Children.Add(progress);
            string usage = L($"Занято {observedPercent:0.#}%", $"Used {observedPercent:0.#}%");
            if (level == "critical") usage += L(" · Почти полный том", " · Nearly full");
            else if (level == "high") usage += L(" · Высокая заполненность", " · High usage");
            var usageText = StyledText(usage, "inventory-usage");
            usageText.Classes.Add("usage-" + level);
            capacity.Children.Add(usageText);
        }
        else
            capacity.Children.Add(StyledText(L("Заполненность неизвестна", "Usage unavailable"), "inventory-secondary"));
        if (volume.AvailableBytes.HasValue && volume.AvailableBytes != volume.FreeBytes)
            capacity.Children.Add(StyledText(L($"Доступно пользователю: {Capacity(volume.AvailableBytes)}",
                $"Available to user: {Capacity(volume.AvailableBytes)}"), "inventory-secondary"));
        row.Children.Add(capacity);

        var open = new Button
        {
            Content = L("Подробнее", "Details"), HorizontalAlignment = HorizontalAlignment.Left
        };
        open.Classes.Add("secondary-btn");
        AutomationProperties.SetName(open, L($"Подробнее · {label} · {roots}", $"Details · {label} · {roots}"));
        row.Children.Add(open);
        var card = new Border
        {
            Child = row, Padding = new Thickness(16), Margin = new Thickness(0, 0, 12, 12),
            VerticalAlignment = VerticalAlignment.Top
        };
        card.Classes.Add("card");
        open.Click += (_, _) => SelectVolume(card, volume, history, trends, label, roots);
        return card;
    }

    /// <summary>На широком экране инспектор рядом с сеткой; на узком — после неё.</summary>
    public static bool UseSideInspector(double availableWidth) =>
        double.IsFinite(availableWidth) && availableWidth >= 1060d;

    private void UpdateInventoryLayout(double availableWidth)
    {
        bool side = _inspector.IsVisible && UseSideInspector(availableWidth);
        if (side == _sideInspector) return;
        _sideInspector = side;
        if (side)
        {
            _inventoryLayout.ColumnDefinitions = new ColumnDefinitions("*,368");
            _inventoryLayout.RowDefinitions = new RowDefinitions("Auto");
            _inventoryLayout.ColumnSpacing = 12;
            Grid.SetRow(_inspector, 0);
            Grid.SetColumn(_inspector, 1);
        }
        else
        {
            _inventoryLayout.ColumnDefinitions = new ColumnDefinitions("*");
            _inventoryLayout.RowDefinitions = new RowDefinitions("Auto,Auto");
            _inventoryLayout.ColumnSpacing = 0;
            Grid.SetRow(_inspector, 1);
            Grid.SetColumn(_inspector, 0);
        }
    }

    private void CloseInspector()
    {
        _activeMappingRead?.Cancel();
        _selectedCard?.Classes.Remove("inventory-selected");
        _selectedCard = null;
        _inspector.Child = null;
        _inspector.IsVisible = false;
        UpdateInventoryLayout(_inventoryLayout.Bounds.Width);
    }

    private void SelectVolume(Border card, VolumeInventoryEntry volume, VolumeCapacityHistoryResult? history,
        IReadOnlyDictionary<string, VolumeCapacityTrend> trends, string label, string roots)
    {
        if (!_attached || _activeRead is not null || !_rows.Children.Contains(card)) return;
        if (ReferenceEquals(_selectedCard, card)) { _inspector.BringIntoView(); return; }
        CloseInspector();
        _selectedCard = card;
        card.Classes.Add("inventory-selected");
        var inspectorContent = new StackPanel { Spacing = 12 };
        var close = new Button { Content = L("Закрыть", "Close"), HorizontalAlignment = HorizontalAlignment.Right };
        close.Classes.Add("secondary-btn");
        close.Click += (_, _) => { CloseInspector(); card.BringIntoView(); };
        inspectorContent.Children.Add(close);
        inspectorContent.Children.Add(StyledText(label, "inventory-volume-title"));
        inspectorContent.Children.Add(StyledText(roots, "inventory-mount"));
        inspectorContent.Children.Add(StyledText($"{volume.FileSystem ?? "—"}  ·  {Kind(volume.Kind)}  ·  {Availability(volume.Availability)}", "inventory-secondary"));
        inspectorContent.Children.Add(StyledText(volume.FileSystemReadOnly switch
        {
            true => L("Файловая система: только чтение", "File system: read-only"),
            false => L("Флаг «только чтение» не установлен", "Read-only flag not set"),
            _ => L("Режим файловой системы: —", "File system access mode: —")
        }, "inventory-secondary"));
        inspectorContent.Children.Add(StyledText(L($"Всего: {Capacity(volume.TotalBytes)}", $"Total: {Capacity(volume.TotalBytes)}"), "inventory-secondary"));
        inspectorContent.Children.Add(StyledText(L($"Занято: {Capacity(volume.UsedBytes)}", $"Used: {Capacity(volume.UsedBytes)}"), "inventory-secondary"));
        inspectorContent.Children.Add(StyledText(L($"Свободно: {Capacity(volume.FreeBytes)}", $"Free: {Capacity(volume.FreeBytes)}"), "inventory-secondary"));
        if (volume.AvailableBytes.HasValue && volume.AvailableBytes != volume.FreeBytes)
            inspectorContent.Children.Add(StyledText(L($"Доступно пользователю: {Capacity(volume.AvailableBytes)}",
                $"Available to user: {Capacity(volume.AvailableBytes)}"), "inventory-secondary"));
        bool windowsLocal = OperatingSystem.IsWindows() && (volume.Kind is VolumeInventoryKind.Fixed or VolumeInventoryKind.Removable)
            && WindowsVolumeDiskMappingService.TryNormalizeVolumeId(volume.LogicalId, out _);
        bool linuxLocal = OperatingSystem.IsLinux() && volume.MountPaths.Count == 1 &&
            !string.IsNullOrWhiteSpace(volume.Source) && !string.IsNullOrWhiteSpace(volume.FileSystem) &&
            VolumeInventoryService.CanProbeLinuxMount(new VolumeInventoryService.LinuxMount(
                volume.LogicalId, volume.MountPaths[0], volume.FileSystem, volume.Source));

        if (windowsLocal || linuxLocal || volume.MountPaths.Count == 0 || !string.IsNullOrEmpty(volume.Source))
        {
            var metadata = new StackPanel { Spacing = 6 };
            if (volume.MountPaths.Count == 0 || !string.IsNullOrEmpty(volume.Source))
                metadata.Children.Add(StyledText(volume.Source ?? volume.LogicalId, "inventory-secondary"));
            if (windowsLocal || linuxLocal)
            {
                var detailText = StyledText("", "inventory-secondary");
                detailText.IsVisible = false;
                var button = new Button { Content = L("Проверить накопители", "Inspect drives"), HorizontalAlignment = HorizontalAlignment.Left };
                button.Classes.Add("secondary-btn");
                var generation = _snapshotGeneration;
                var temperaturePanel = new StackPanel { Spacing = 5 };
                button.Click += async (_, _) =>
                {
                    detailText.IsVisible = true;
                    await LoadMappingAsync(volume, generation, button, detailText, temperaturePanel);
                };
                metadata.Children.Add(button);
                metadata.Children.Add(detailText);
                temperaturePanel.HorizontalAlignment = HorizontalAlignment.Stretch;
                metadata.Children.Add(temperaturePanel);
                if (windowsLocal && volume.Kind == VolumeInventoryKind.Fixed)
                {
                    var stateText = StyledText("", "inventory-secondary");
                    var stateButton = new Button { Content = L("Проверить состояние тома (dirty)", "Inspect volume dirty flag"),
                        HorizontalAlignment = HorizontalAlignment.Left };
                    stateButton.Classes.Add("secondary-btn");
                    stateButton.Click += async (_, _) => await LoadWindowsVolumeStateAsync(volume, generation, stateButton, stateText);
                    metadata.Children.Add(stateButton);
                    metadata.Children.Add(stateText);
                }
            }
            // Раскрытие само по себе не запускает аппаратный запрос.
            inspectorContent.Children.Add(Section(L("Сведения и датчики", "Details and sensors"), metadata));
        }
        if (_history is not null && VolumeCapacityHistoryService.TryGetVolumeKey(volume, out var historyKey))
        {
            var historySection = Section(L("История свободного места", "Free space history"));
            AutomationProperties.SetName(historySection, L($"История свободного места · {label} · {roots}",
                $"Free space history · {label} · {roots}"));
            // Только уже прочитанные измерения; график строится один раз при
            // раскрытии, без нового опроса тома или записи истории.
            historySection.Expanding += (_, _) =>
            {
                if (historySection.Content is null)
                    historySection.Content = new VolumeCapacityHistoryView(volume, history,
                        trends.TryGetValue(historyKey, out var trend) ? trend : null, showHeading: false);
            };
            inspectorContent.Children.Add(historySection);
        }

        _inspector.Child = inspectorContent;
        _inspector.IsVisible = true;
        UpdateInventoryLayout(_inventoryLayout.Bounds.Width);
        // Переход к выбранным подробностям только по явному действию пользователя.
        if (!UseSideInspector(_inventoryLayout.Bounds.Width))
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_selectedCard, card) && _inspector.IsVisible)
                    _inspector.BringIntoView();
            }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private async Task LoadMappingAsync(VolumeInventoryEntry volume, long generation, Button button, TextBlock detail, StackPanel temperaturePanel)
    {
        if (!_attached || _activeRead is not null || generation != _snapshotGeneration) return;
        if (_activeMappingRead is not null)
        {
            detail.Text = L("Другой запрос к накопителю ещё выполняется.", "Another storage metadata query is still running.");
            return;
        }
        using var cts = new CancellationTokenSource();
        _activeMappingRead = cts;
        button.IsEnabled = false;
        temperaturePanel.Children.Clear();
        detail.Text = L("Получение аппаратных сведений…", "Reading hardware metadata…");
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var linux = await _linuxMapping.ReadAsync(volume.LogicalId, volume.MountPaths[0], cts.Token);
                if (!_attached || generation != _snapshotGeneration || cts.IsCancellationRequested) return;
                if (linux.Disks.Count == 0)
                {
                    detail.Text = L("Привязка накопителей недоступна.", "Backing drive mapping is unavailable.");
                    return;
                }
                detail.Text = string.Join(Environment.NewLine, linux.Disks.Select(d =>
                {
                    var rotational = d.Rotational switch
                    {
                        true => L("да", "yes"), false => L("нет", "no"), _ => "—"
                    };
                    return L($"Устройство {d.KernelName ?? d.DeviceNumber.ToString()}: {d.Model ?? "—"} · Транспорт: {d.Transport ?? "—"} · Подсистема: {d.KernelSubsystem ?? "—"} · Вращение по данным ядра: {rotational}",
                        $"Device {d.KernelName ?? d.DeviceNumber.ToString()}: {d.Model ?? "—"} · Transport: {d.Transport ?? "—"} · Subsystem: {d.KernelSubsystem ?? "—"} · Kernel rotational flag: {rotational}");
                }));
                if (linux.Status == LinuxDiskMappingStatus.Partial)
                    detail.Text += Environment.NewLine + L("Часть привязки устройств не подтверждена.", "Some backing-device topology is not verified.");
                detail.Text += Environment.NewLine + L("Показаны блочные устройства, видимые ядру; признак вращения не доказывает SSD/HDD.",
                    "Kernel-visible block devices; the rotational flag does not prove SSD/HDD media type.");
                if (linux.Status == LinuxDiskMappingStatus.Mapped)
                {
                    var eligible = linux.Disks.Where(d => d.KernelSubsystem == "nvme" && d.Transport == "pcie").ToArray();
                    if (eligible.Length > 0) temperaturePanel.Children.Add(new TextBlock
                    {
                        Text = L("Температура контроллера NVMe считывается только по кнопке; чтение может разбудить накопитель. Это не оценка здоровья.",
                            "NVMe controller temperature is read only on request; reading may wake the drive. It is not a health score."),
                        TextWrapping = TextWrapping.Wrap, Opacity = 0.8
                    });
                    foreach (var disk in eligible)
                    {
                        var temp = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
                        var measure = new Button
                        {
                            HorizontalAlignment = HorizontalAlignment.Left,
                            Content = L($"Температура · {disk.KernelName ?? disk.DeviceNumber.ToString()}",
                                $"Temperature · {disk.KernelName ?? disk.DeviceNumber.ToString()}")
                        };
                        measure.Classes.Add("secondary-btn");
                        measure.Click += async (_, _) => await LoadTemperatureAsync(volume, disk.DeviceNumber, generation, measure, temp);
                        temperaturePanel.Children.Add(measure);
                        temperaturePanel.Children.Add(temp);
                    }
                    var ioEligible = linux.Disks.Where(d => d.KernelSubsystem == "nvme" && d.Transport == "pcie" ||
                        d.KernelSubsystem == "scsi" && (d.Transport is null or "ata" or "sata" or "sas" or "usb")).ToArray();
                    if (ioEligible.Length > 0) temperaturePanel.Children.Add(new TextBlock
                    {
                        Text = L("Счётчики ввода-вывода ядра сбрасываются после перезапуска, переподключения или переполнения. Это не SMART.",
                            "Kernel I/O counters reset on reboot, reattachment or overflow. These are not SMART."),
                        TextWrapping = TextWrapping.Wrap, Opacity = 0.8
                    });
                    foreach (var disk in ioEligible)
                    {
                        var stats = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
                        var measure = new Button
                        {
                            HorizontalAlignment = HorizontalAlignment.Left,
                            Content = L($"Ввод-вывод · {disk.KernelName ?? disk.DeviceNumber.ToString()}",
                                $"I/O counters · {disk.KernelName ?? disk.DeviceNumber.ToString()}")
                        };
                        measure.Classes.Add("secondary-btn");
                        measure.Click += async (_, _) => await LoadLinuxIoAsync(volume, disk.DeviceNumber, generation, measure, stats);
                        temperaturePanel.Children.Add(measure);
                        temperaturePanel.Children.Add(stats);
                    }
                }
                return;
            }
            string volumeId = volume.LogicalId;
            var mapping = await _mapping.ReadAsync(volumeId, cts.Token);
            if (!_attached || generation != _snapshotGeneration || cts.IsCancellationRequested) return;
            if (mapping.Disks.Count == 0)
            {
                detail.Text = L("Сведения о накопителях недоступны.", "Drive metadata is unavailable.");
                return;
            }
            var lines = mapping.Disks.Select(d =>
            {
                var model = string.Join(" ", new[] { d.Vendor, d.Model }.Where(value => !string.IsNullOrWhiteSpace(value)));
                var bus = d.Bus switch
                {
                    WindowsStorageBus.Nvme => "NVMe", WindowsStorageBus.Sata => "SATA",
                    WindowsStorageBus.Usb => "USB", WindowsStorageBus.Scsi => "SCSI",
                    WindowsStorageBus.Ieee1394 => "IEEE 1394", WindowsStorageBus.Iscsi => "iSCSI",
                    WindowsStorageBus.Raid => "RAID", WindowsStorageBus.Sas => "SAS",
                    WindowsStorageBus.NvmeOf => "NVMe-oF", null => "—", _ => d.Bus?.ToString() ?? "—"
                };
                return L($"Диск {d.DiskNumber}: {(model.Length == 0 ? "—" : model)} · Интерфейс: {bus} · Тип носителя: —",
                    $"Disk {d.DiskNumber}: {(model.Length == 0 ? "—" : model)} · Interface: {bus} · Media type: —");
            });
            detail.Text = string.Join(Environment.NewLine, lines);
            if (mapping.Status == WindowsDiskMappingStatus.Partial)
                detail.Text += Environment.NewLine + L("Часть сведений недоступна.", "Some metadata is unavailable.");
            detail.Text += Environment.NewLine + L("Устройства, видимые Windows; аппаратный контроллер может скрывать физические диски.",
                "Devices visible to Windows; a hardware controller may hide physical drives.");
            if (mapping.Status == WindowsDiskMappingStatus.Mapped && volume.Kind == VolumeInventoryKind.Fixed)
            {
                var eligible = mapping.Disks.Where(d => d.Bus is WindowsStorageBus.Nvme or
                    WindowsStorageBus.Sata or WindowsStorageBus.Ata).ToArray();
                if (eligible.Length < mapping.Disks.Count) temperaturePanel.Children.Add(new TextBlock
                {
                    Text = L("Для USB-мостов и других неподдерживаемых шин здоровье: —",
                        "Health for USB bridges and other unsupported buses: —"),
                    TextWrapping = TextWrapping.Wrap, Opacity = 0.8
                });
                if (eligible.Length > 0) temperaturePanel.Children.Add(new TextBlock
                {
                    Text = L("Диагностика по запросу может разбудить накопитель. NVMe: журнал может охватывать несколько пространств имён. ATA/SATA: только сообщённый признак прогнозируемого отказа. Отсутствие предупреждений не гарантирует исправность.",
                        "Diagnostics may wake the drive. NVMe: the log may span namespaces. ATA/SATA: only a reported failure prediction. No warning does not guarantee health."),
                    TextWrapping = TextWrapping.Wrap, Opacity = 0.8
                });
                foreach (var disk in eligible)
                {
                    var temp = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
                    var measure = new Button
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Content = L($"Диагностика · диск {disk.DiskNumber}", $"Diagnostics · disk {disk.DiskNumber}")
                    };
                    measure.Classes.Add("secondary-btn");
                    CheckBox? consent = null;
                    ComboBox? retention = null, interval = null;
                    var chartPanel = new StackPanel { Spacing = 5 };
                    if (_nvmeHistory is not null && disk.Bus == WindowsStorageBus.Nvme)
                    {
                        consent = new CheckBox
                        {
                            Content = new TextBlock
                            {
                                Text = L("Сохранить измерение и применить выбранные настройки истории ко всем локальным NVMe (очистка при сохранении)",
                                    "Save measurement and apply selected history settings to all local NVMe (pruned on save)"),
                                TextWrapping = TextWrapping.Wrap
                            },
                            IsChecked = false
                        };
                        temperaturePanel.Children.Add(consent);
                        temperaturePanel.Children.Add(StyledText(L("Хранить историю", "History retention"), "inventory-secondary"));
                        retention = new ComboBox { ItemsSource = new[] { L("Без изменений", "Keep current"), L("7 дней", "7 days"), L("30 дней", "30 days"), L("90 дней", "90 days") }, SelectedIndex = 0 };
                        temperaturePanel.Children.Add(retention);
                        AutomationProperties.SetName(retention, L("Срок хранения истории NVMe", "NVMe history retention"));
                        temperaturePanel.Children.Add(StyledText(L("Интервал между сохраняемыми точками", "Interval between saved samples"), "inventory-secondary"));
                        interval = new ComboBox { ItemsSource = new[] { L("Без изменений", "Keep current"), L("15 минут", "15 min"), L("1 час", "1 hour"), L("6 часов", "6 hours"), L("24 часа", "24 hours") }, SelectedIndex = 0 };
                        AutomationProperties.SetName(interval, L("Интервал истории NVMe", "NVMe history interval"));
                        temperaturePanel.Children.Add(interval);
                    }
                    measure.Click += async (_, _) => await LoadWindowsTemperatureAsync(volume, disk.DiskNumber, generation, measure, temp, consent, retention, interval, chartPanel);
                    temperaturePanel.Children.Add(measure);
                    temperaturePanel.Children.Add(temp);
                    temperaturePanel.Children.Add(chartPanel);
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_attached && generation == _snapshotGeneration && !cts.IsCancellationRequested)
                detail.Text = L("Сведения о накопителях недоступны.", "Drive metadata is unavailable.");
        }
        finally
        {
            _activeMappingRead = null;
            if (_attached && generation == _snapshotGeneration && !cts.IsCancellationRequested)
                button.IsEnabled = true;
        }
    }

    private async Task LoadTemperatureAsync(VolumeInventoryEntry volume, LinuxBlockDeviceNumber disk,
        long generation, Button button, TextBlock resultText)
    {
        if (!_attached || _activeRead is not null || generation != _snapshotGeneration || !OperatingSystem.IsLinux()) return;
        if (_activeMappingRead is not null)
        {
            resultText.Text = L("Другой запрос к накопителю ещё выполняется.", "Another storage query is still running.");
            return;
        }
        using var cts = new CancellationTokenSource();
        _activeMappingRead = cts;
        button.IsEnabled = false;
        resultText.Text = L("Чтение температуры…", "Reading temperature…");
        try
        {
            // Отдельное явное действие пользователя. Не запускается при списке,
            // обновлении томов или получении обычной аппаратной привязки.
            var result = await _linuxTemperature.ReadAsync(volume.LogicalId, volume.MountPaths[0], disk, cts.Token);
            if (!_attached || generation != _snapshotGeneration || cts.IsCancellationRequested) return;
            resultText.Text = result.Status == LinuxDiskTemperatureStatus.Observed &&
                result.ControllerTemperatureCelsius is decimal temperature
                ? L($"Контроллер: {temperature:0.#} °C · {result.ObservedAtUtc.ToLocalTime():g}. Здоровье и износ: —",
                    $"Controller: {temperature:0.#} °C · {result.ObservedAtUtc.ToLocalTime():g}. Health and wear: —")
                : L("Температура не подтверждена. Здоровье и износ: —", "Temperature unavailable or unverified. Health and wear: —");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_attached && generation == _snapshotGeneration && !cts.IsCancellationRequested)
                resultText.Text = L("Температура недоступна.", "Temperature unavailable.");
        }
        finally
        {
            if (ReferenceEquals(_activeMappingRead, cts)) _activeMappingRead = null;
            if (_attached && generation == _snapshotGeneration && !cts.IsCancellationRequested)
                button.IsEnabled = true;
        }
    }

    private async Task LoadWindowsTemperatureAsync(VolumeInventoryEntry volume, uint disk,
        long generation, Button button, TextBlock resultText, CheckBox? consent,
        ComboBox? retention, ComboBox? interval, StackPanel chartPanel)
    {
        if (!_attached || _activeRead is not null || generation != _snapshotGeneration || !OperatingSystem.IsWindows()) return;
        if (_activeMappingRead is not null)
        {
            resultText.Text = L("Другой запрос к накопителю ещё выполняется.", "Another storage query is still running.");
            return;
        }
        using var cts = new CancellationTokenSource();
        _activeMappingRead = cts;
        button.IsEnabled = false;
        bool saveHistory = consent?.IsChecked == true;
        int? retentionDays = retention?.SelectedIndex switch { 1 => 7, 2 => 30, 3 => 90, _ => null };
        int? intervalMinutes = interval?.SelectedIndex switch { 1 => 15, 2 => 60, 3 => 360, 4 => 1440, _ => null };
        if (consent is not null) { consent.IsChecked = false; consent.IsEnabled = false; }
        if (retention is not null) retention.IsEnabled = false;
        if (interval is not null) interval.IsEnabled = false;
        chartPanel.Children.Clear();
        resultText.Text = L("Чтение диагностики…", "Reading diagnostics…");
        try
        {
            // Явный запрос. Никаких фоновых опросов или записи данных.
            var result = await _windowsTemperature.ReadDiagnosticsAsync(volume.LogicalId, disk, cts.Token);
            if (!_attached || generation != _snapshotGeneration || cts.IsCancellationRequested) return;
            resultText.Text = FormatWindowsDiagnostics(result);
            if (_nvmeHistory is not null && consent is not null)
            {
                // Запись только после отдельного согласия именно на это измерение.
                // Без согласия показываем уже сохранённые точки без создания файлов.
                var history = await Task.Run(() => cts.IsCancellationRequested ? null :
                    saveHistory ? _nvmeHistory.Record(result, true, DateTimeOffset.UtcNow, retentionDays, intervalMinutes) :
                        _nvmeHistory.Read(result, DateTimeOffset.UtcNow), cts.Token);
                if (!_attached || generation != _snapshotGeneration || cts.IsCancellationRequested || history is null) return;
                if (saveHistory || history.Samples.Count > 0 || history.Status is NvmeHealthHistoryStatus.InvalidHistory or NvmeHealthHistoryStatus.Available)
                    resultText.Text += Environment.NewLine + FormatNvmeHistory(history);
                if (history.Samples.Count > 0) chartPanel.Children.Add(new NvmeHealthHistoryChartView(history.Samples));
                if (saveHistory && (history.Status is NvmeHealthHistoryStatus.Saved or NvmeHealthHistoryStatus.PolicyUpdated))
                {
                    if (retention is not null) retention.SelectedIndex = 0;
                    if (interval is not null) interval.SelectedIndex = 0;
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_attached && generation == _snapshotGeneration && !cts.IsCancellationRequested)
                resultText.Text = L("Диагностика или сохранение недоступны.", "Diagnostics or saving unavailable.");
        }
        finally
        {
            if (ReferenceEquals(_activeMappingRead, cts)) _activeMappingRead = null;
            if (_attached && generation == _snapshotGeneration && !cts.IsCancellationRequested)
            {
                button.IsEnabled = true;
                if (consent is not null) consent.IsEnabled = true;
                if (retention is not null) retention.IsEnabled = true;
                if (interval is not null) interval.IsEnabled = true;
            }
        }
    }

    private async Task LoadLinuxIoAsync(VolumeInventoryEntry volume, LinuxBlockDeviceNumber disk,
        long generation, Button button, TextBlock resultText)
    {
        if (!_attached || _activeRead is not null || generation != _snapshotGeneration || !OperatingSystem.IsLinux()) return;
        if (_activeMappingRead is not null)
        {
            resultText.Text = L("Другой запрос к накопителю ещё выполняется.", "Another storage query is still running.");
            return;
        }
        using var cts = new CancellationTokenSource();
        _activeMappingRead = cts;
        button.IsEnabled = false;
        resultText.Text = L("Чтение счётчиков ядра…", "Reading kernel counters…");
        try
        {
            var result = await _linuxTemperature.ReadIoAsync(volume.LogicalId, volume.MountPaths[0], disk, cts.Token);
            if (!_attached || generation != _snapshotGeneration || cts.IsCancellationRequested) return;
            resultText.Text = FormatLinuxIo(result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_attached && generation == _snapshotGeneration && !cts.IsCancellationRequested)
                resultText.Text = L("Счётчики ядра недоступны.", "Kernel counters unavailable.");
        }
        finally
        {
            if (ReferenceEquals(_activeMappingRead, cts)) _activeMappingRead = null;
            if (_attached && generation == _snapshotGeneration && !cts.IsCancellationRequested) button.IsEnabled = true;
        }
    }

    public static string FormatLinuxIo(LinuxDiskTemperatureObservation result)
    {
        if (result.Status != LinuxDiskTemperatureStatus.Observed || result.IoCounters is not { } counters)
            return L("Счётчики ядра не подтверждены. SMART: —", "Kernel counters unverified. SMART: —");
        return L($"Чтение ядром: {counters.ReadBytes:N0} байт · операций {counters.CompletedReads:N0}",
            $"Kernel reads: {counters.ReadBytes:N0} bytes · operations {counters.CompletedReads:N0}") + Environment.NewLine +
            L($"Запись ядром: {counters.WrittenBytes:N0} байт · операций {counters.CompletedWrites:N0}",
                $"Kernel writes: {counters.WrittenBytes:N0} bytes · operations {counters.CompletedWrites:N0}") + Environment.NewLine +
            L("Наработка, ресурс и аппаратные ошибки: —", "Power-on hours, endurance and hardware errors: —") + Environment.NewLine +
            L($"Измерено: {result.ObservedAtUtc.ToLocalTime():g}", $"Observed: {result.ObservedAtUtc.ToLocalTime():g}");
    }

    private async Task LoadWindowsVolumeStateAsync(VolumeInventoryEntry volume, long generation, Button button, TextBlock text)
    {
        if (!_attached || _activeRead is not null || generation != _snapshotGeneration || !OperatingSystem.IsWindows() ||
            volume.Kind != VolumeInventoryKind.Fixed) return;
        if (_activeMappingRead is not null)
        {
            text.Text = L("Другой запрос к накопителю ещё выполняется.", "Another storage query is still running.");
            return;
        }
        using var cts = new CancellationTokenSource();
        _activeMappingRead = cts;
        button.IsEnabled = false;
        text.Text = L("Чтение флага тома…", "Reading volume flag…");
        try
        {
            var result = await _windowsTemperature.ReadVolumeStateAsync(volume.LogicalId, cts.Token);
            if (!_attached || generation != _snapshotGeneration || cts.IsCancellationRequested) return;
            text.Text = FormatVolumeState(result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_attached && generation == _snapshotGeneration && !cts.IsCancellationRequested)
                text.Text = L("Флаг тома недоступен.", "Volume flag unavailable.");
        }
        finally
        {
            if (ReferenceEquals(_activeMappingRead, cts)) _activeMappingRead = null;
            if (_attached && generation == _snapshotGeneration && !cts.IsCancellationRequested) button.IsEnabled = true;
        }
    }

    public static string FormatVolumeState(WindowsVolumeStateObservation result)
    {
        if (result.Dirty is null) return L("Флаг состояния тома (dirty): — (нет подтверждённых данных)", "Volume dirty flag: — (unverified)");
        return (result.Dirty.Value
            ? L("Флаг dirty установлен. Том требует внимания; ремонт не запускался.", "Dirty flag set. Volume needs attention; no repair started.")
            : L("Флаг dirty не установлен. Это не полная проверка файловой системы.", "Dirty flag not set. This is not a full file system check."))
            + Environment.NewLine + L($"Измерено: {result.ObservedAtUtc.ToLocalTime():g}", $"Observed: {result.ObservedAtUtc.ToLocalTime():g}");
    }

    public static string FormatNvmeHistory(NvmeHealthHistoryResult result)
    {
        string status = result.Status switch
        {
            NvmeHealthHistoryStatus.Available => L("Сохранённые локальные измерения.", "Saved local measurements."),
            NvmeHealthHistoryStatus.Empty => L("История пока пуста.", "History is empty."),
            NvmeHealthHistoryStatus.Saved => L("Измерение сохранено локально.", "Measurement saved locally."),
            NvmeHealthHistoryStatus.PolicyUpdated => L("Настройки истории сохранены; новая точка пока не добавлена.", "History settings saved; no new sample yet."),
            NvmeHealthHistoryStatus.Unchanged => L("Новое измерение не добавлено (интервал не прошёл или часы изменились).",
                "No new measurement saved (interval not elapsed or clock changed)."),
            NvmeHealthHistoryStatus.IdentityUnavailable => L("История недоступна: нет подтверждённого постоянного идентификатора.", "History unavailable: stable device identity unverified."),
            NvmeHealthHistoryStatus.InvalidHistory => L("История повреждена; исходный файл сохранён.", "Invalid history; original file preserved."),
            _ => L("Не удалось сохранить историю.", "History was not saved.")
        };
        string policy = L($"Настройки: {result.Policy.RetentionDays} дн. · не чаще {result.Policy.MinimumIntervalMinutes} мин.",
            $"Settings: {result.Policy.RetentionDays} days · at least {result.Policy.MinimumIntervalMinutes} min between samples");
        if (result.Samples.Count == 0)
            return result.Status is NvmeHealthHistoryStatus.Available or NvmeHealthHistoryStatus.Empty ? status + Environment.NewLine + policy : status;
        var lines = new List<string> { status, policy,
            L($"Локальная история: {result.Samples.Count} точек · последние 5",
            $"Local history: {result.Samples.Count} samples · latest 5") };
        foreach (var sample in result.Samples.OrderByDescending(x => x.ObservedAtUtc).Take(5))
        {
            string temperature = sample.CompositeTemperatureCelsius is short degrees ? $"{degrees} °C" : "—";
            string used = sample.PercentageUsed == 255 ? "255%+" : $"{sample.PercentageUsed}%";
            string errors = sample.MediaErrors?.ToString("N0") ?? "—";
            lines.Add(L($"{sample.ObservedAtUtc.ToLocalTime():g} · {temperature} · износ {used} · ошибки {errors} · 0x{sample.CriticalWarning:X2}",
                $"{sample.ObservedAtUtc.ToLocalTime():g} · {temperature} · used {used} · errors {errors} · 0x{sample.CriticalWarning:X2}"));
        }
        return string.Join(Environment.NewLine, lines);
    }

    public static string FormatWindowsDiagnostics(WindowsDiskTemperatureObservation result)
    {
        if (result.Status != WindowsDiskTemperatureStatus.Observed)
            return L("Диагностика недоступна или принадлежность данных не подтверждена. SMART: —",
                "Diagnostics unavailable or device identity unverified. SMART: —");
        var lines = result.Sensors.Select(sensor =>
        {
            string value = sensor.Celsius is short degrees ? $"{degrees} °C" : "—";
            return L($"Датчик {sensor.Index}: {value}", $"Sensor {sensor.Index}: {value}");
        }).ToList();
        if (!result.Sensors.Any(sensor => sensor.Celsius.HasValue))
            lines.Add(L("Датчики температуры Windows: —", "Windows temperature sensors: —"));
        if (result.Health is { } health)
        {
            string Percentage(int? value) => value.HasValue ? $"{value}%" : "—";
            string Bytes(System.Numerics.BigInteger? value) =>
                value.HasValue ? $"≈{value.Value:N0} " + L("байт", "bytes") : "—";
            var warnings = new List<string>();
            if ((health.CriticalWarning & 1) != 0) warnings.Add(L("низкий запас", "spare below threshold"));
            if ((health.CriticalWarning & 2) != 0) warnings.Add(L("температура вне порога", "temperature threshold"));
            if ((health.CriticalWarning & 4) != 0) warnings.Add(L("снижение надёжности", "reliability degraded"));
            if ((health.CriticalWarning & 8) != 0) warnings.Add(L("носитель только для чтения", "media read-only"));
            if ((health.CriticalWarning & 16) != 0) warnings.Add(L("отказ резервного устройства памяти", "memory backup device failed"));
            if ((health.CriticalWarning & 224) != 0) warnings.Add(L("другие флаги", "other flags"));
            string warning = warnings.Count > 0 ? $"0x{health.CriticalWarning:X2} · {string.Join(", ", warnings)}"
                : L("нет активных флагов (не гарантия исправности)", "no active flags reported (not a health guarantee)");
            string temp = health.CompositeTemperatureCelsius is short degrees ? $"{degrees} °C" : "—";
            string used = health.PercentageUsed == 255 ? "255%+" : $"{health.PercentageUsed}%";
            lines.Add(L($"NVMe SMART: {warning}", $"NVMe SMART: {warning}"));
            lines.Add(L($"Составная температура: {temp}", $"Composite temperature: {temp}"));
            lines.Add(L($"Оценка ресурса: осталось {health.RemainingEnduranceEstimatePercent}%, использовано {used}",
                $"Endurance estimate: {health.RemainingEnduranceEstimatePercent}% remaining, {used} used"));
            lines.Add(L($"Запас: {Percentage(health.AvailableSparePercent)} · порог {Percentage(health.SpareThresholdPercent)}",
                $"Spare: {Percentage(health.AvailableSparePercent)} · threshold {Percentage(health.SpareThresholdPercent)}"));
            lines.Add(L($"Чтение: {Bytes(health.HostReadBytesRoundedUp)}", $"Read: {Bytes(health.HostReadBytesRoundedUp)}"));
            lines.Add(L($"Запись: {Bytes(health.HostWrittenBytesRoundedUp)}", $"Written: {Bytes(health.HostWrittenBytesRoundedUp)}"));
            lines.Add(L($"Наработка: {health.PowerOnHours:N0} ч · включения: {health.PowerCycles:N0}",
                $"Power-on: {health.PowerOnHours:N0} h · cycles: {health.PowerCycles:N0}"));
            lines.Add(L($"Аварийные отключения: {health.UnsafeShutdowns:N0}", $"Unsafe shutdowns: {health.UnsafeShutdowns:N0}"));
            lines.Add(L($"Ошибки носителя: {health.MediaErrors:N0} · записей журнала ошибок: {health.ErrorLogEntries:N0}",
                $"Media errors: {health.MediaErrors:N0} · error log entries: {health.ErrorLogEntries:N0}"));
        }
        else if (result.PredictFailure is bool failure)
        {
            lines.Add(failure ? L("ATA/SATA: накопитель сообщает прогнозируемый отказ.", "ATA/SATA: device predicts failure.")
                : L("ATA/SATA: прогнозируемый отказ не сообщается (не гарантия исправности).", "ATA/SATA: no failure prediction reported (not a health guarantee)."));
            lines.Add(L("Износ, счётчики и температура ATA/SATA: —", "ATA/SATA wear, counters and temperature: —"));
        }
        else lines.Add(L("SMART и ресурс: —", "SMART and endurance: —"));
        lines.Add(L("Переназначенные секторы: — · состояние файловой системы проверяется отдельно",
            "Reallocated sectors: — · file system state checked separately"));
        lines.Add(L($"Измерено: {result.ObservedAtUtc.ToLocalTime():g}", $"Observed: {result.ObservedAtUtc.ToLocalTime():g}"));
        return string.Join(Environment.NewLine, lines);
    }

    private static string Capacity(long? bytes)
    {
        if (bytes is not >= 0) return "—";
        string[] units = Russian ? ["Б", "КиБ", "МиБ", "ГиБ", "ТиБ", "ПиБ"] : ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        var value = (double)bytes.Value;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }

    private static string Kind(VolumeInventoryKind kind) => kind switch
    {
        VolumeInventoryKind.Fixed => L("Локальный", "Fixed"),
        VolumeInventoryKind.Removable => L("Съёмный", "Removable"),
        VolumeInventoryKind.Network => L("Сетевой", "Network"),
        VolumeInventoryKind.Optical => L("Оптический", "Optical"),
        VolumeInventoryKind.RamDisk => L("RAM-диск", "RAM disk"),
        _ => L("Тип неизвестен", "Type unknown")
    };

    private static string Availability(VolumeInventoryAvailability availability) => availability switch
    {
        VolumeInventoryAvailability.Available => L("Доступен", "Available"),
        VolumeInventoryAvailability.Partial => L("Частичные сведения", "Partial metadata"),
        VolumeInventoryAvailability.Unavailable => L("Недоступен", "Unavailable"),
        _ => L("Не проверялся", "Not probed")
    };
}
