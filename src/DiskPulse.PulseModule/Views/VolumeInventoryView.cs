using System.Globalization;
using Avalonia;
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
    private readonly StackPanel _rows = new() { Spacing = 8 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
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
            _history = VolumeCapacityHistoryService.FromDataDirectory(dataDirectory);
        _refresh.Content = L("Обновить список", "Refresh volumes");
        _refresh.Classes.Add("secondary-btn");
        var title = new TextBlock { Text = L("Все обнаруженные тома", "Detected volumes"), FontSize = 18, FontWeight = FontWeight.SemiBold };
        var description = new TextBlock
        {
            Text = L("Только чтение. Включение тома в этот список не разрешает очистку. Тип — логический; модель и интерфейс накопителя можно проверить отдельно. SMART и тип носителя требуют других данных. Сетевые и неизвестные устройства не опрашиваются. Объём показывается по данным ОС (квоты могут ограничивать доступ). Точки монтирования не суммируются.",
                "Read-only. Appearing here does not authorize cleanup. Type describes the logical volume; Drive model and interface can be checked separately. SMART and media type require other data. Network and unknown devices are not probed. Capacity is reported by the OS (quotas may limit access). Mount points are not summed."),
            TextWrapping = TextWrapping.Wrap, Opacity = 0.8
        };
        var content = new StackPanel { Spacing = 8, Margin = new Thickness(20) };
        content.Children.Add(title);
        content.Children.Add(description);
        if (_history is not null)
            content.Children.Add(new TextBlock
            {
                Text = L("Обновление списка сохраняет числовую историю томов Windows не чаще раза в час. Без имён файлов и путей.",
                    "Refreshing the list records numerical Windows volume history at most once an hour. No file names or paths."),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.8
            });
        content.Children.Add(_refresh);
        content.Children.Add(_status);
        content.Children.Add(_rows);
        Content = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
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

    private Control Render(VolumeInventoryEntry volume, VolumeCapacityHistoryResult? history,
        IReadOnlyDictionary<string, VolumeCapacityTrend> trends)
    {
        var roots = volume.MountPaths.Count > 0
            ? string.Join(" · ", volume.MountPaths)
            : L("Точка монтирования отсутствует", "No mount point");
        var title = new TextBlock
        {
            Text = $"{volume.Label ?? "—"}  •  {roots}",
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        var detail = new TextBlock
        {
            Text = $"{volume.FileSystem ?? "—"}  •  {Kind(volume.Kind)}  •  {Availability(volume.Availability)}",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.8
        };
        var capacity = new TextBlock
        {
            Text = L($"Всего: {Capacity(volume.TotalBytes)}  •  Занято: {Capacity(volume.UsedBytes)}  •  Свободно: {Capacity(volume.FreeBytes)}",
                $"Total: {Capacity(volume.TotalBytes)}  •  Used: {Capacity(volume.UsedBytes)}  •  Free: {Capacity(volume.FreeBytes)}"),
            TextWrapping = TextWrapping.Wrap
        };
        if (volume.TotalBytes is long total && total > 0 && volume.UsedBytes is long used)
            capacity.Text += $"  ({used * 100d / total:0.#}%)";

        var row = new StackPanel { Spacing = 4 };
        row.Children.Add(title);
        row.Children.Add(detail);
        row.Children.Add(capacity);
        if (volume.AvailableBytes.HasValue && volume.AvailableBytes != volume.FreeBytes)
            row.Children.Add(new TextBlock
            {
                Text = L($"Доступно пользователю: {Capacity(volume.AvailableBytes)}",
                    $"Available to user: {Capacity(volume.AvailableBytes)}"),
                TextWrapping = TextWrapping.Wrap
            });
        if (volume.MountPaths.Count == 0 || !string.IsNullOrEmpty(volume.Source))
            row.Children.Add(new TextBlock
            {
                Text = volume.Source ?? volume.LogicalId,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap
            });
        bool windowsLocal = OperatingSystem.IsWindows() && (volume.Kind is VolumeInventoryKind.Fixed or VolumeInventoryKind.Removable)
            && WindowsVolumeDiskMappingService.TryNormalizeVolumeId(volume.LogicalId, out _);
        bool linuxLocal = OperatingSystem.IsLinux() && volume.MountPaths.Count == 1 &&
            !string.IsNullOrWhiteSpace(volume.Source) && !string.IsNullOrWhiteSpace(volume.FileSystem) &&
            VolumeInventoryService.CanProbeLinuxMount(new VolumeInventoryService.LinuxMount(
                volume.LogicalId, volume.MountPaths[0], volume.FileSystem, volume.Source));
        if (windowsLocal || linuxLocal)
        {
            var detailText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
            var button = new Button { Content = L("Проверить накопители", "Inspect drives"), HorizontalAlignment = HorizontalAlignment.Left };
            button.Classes.Add("secondary-btn");
            var generation = _snapshotGeneration;
            var temperaturePanel = new StackPanel { Spacing = 5 };
            button.Click += async (_, _) => await LoadMappingAsync(volume, generation, button, detailText, temperaturePanel);
            row.Children.Add(button);
            row.Children.Add(detailText);
            if (linuxLocal || windowsLocal) row.Children.Add(temperaturePanel);
        }
        if (_history is not null && VolumeCapacityHistoryService.TryGetVolumeKey(volume, out var historyKey))
            row.Children.Add(new VolumeCapacityHistoryView(volume, history, trends.TryGetValue(historyKey, out var trend) ? trend : null));
        return new Border { Child = row, Padding = new Thickness(10), Background = new SolidColorBrush(Color.FromArgb(30, 120, 140, 180)), CornerRadius = new CornerRadius(8) };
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
                var eligible = mapping.Disks.Where(d => d.Bus == WindowsStorageBus.Nvme).ToArray();
                if (eligible.Length > 0) temperaturePanel.Children.Add(new TextBlock
                {
                    Text = L("Датчики температуры NVMe считываются по запросу; накопитель может проснуться. Индекс датчика не означает суммарную температуру или здоровье.",
                        "NVMe temperature sensors are read on request; the drive may wake. A sensor index is not an aggregate temperature or health score."),
                    TextWrapping = TextWrapping.Wrap, Opacity = 0.8
                });
                foreach (var disk in eligible)
                {
                    var temp = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
                    var measure = new Button
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Content = L($"Температура · диск {disk.DiskNumber}", $"Temperature · disk {disk.DiskNumber}")
                    };
                    measure.Classes.Add("secondary-btn");
                    measure.Click += async (_, _) => await LoadWindowsTemperatureAsync(volume, disk.DiskNumber, generation, measure, temp);
                    temperaturePanel.Children.Add(measure);
                    temperaturePanel.Children.Add(temp);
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
        long generation, Button button, TextBlock resultText)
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
        resultText.Text = L("Чтение температуры…", "Reading temperature…");
        try
        {
            // Отдельный запрос; отсутствие источника не подменяем случайной температурой
            // или нулём. Каждый индекс датчика отображается отдельно.
            var result = await _windowsTemperature.ReadAsync(volume.LogicalId, disk, cts.Token);
            if (!_attached || generation != _snapshotGeneration || cts.IsCancellationRequested) return;
            if (result.Status != WindowsDiskTemperatureStatus.Observed)
            {
                resultText.Text = L("Датчики температуры не подтверждены. Здоровье и износ: —", "Temperature sensors unavailable or unverified. Health and wear: —");
                return;
            }
            resultText.Text = string.Join(Environment.NewLine, result.Sensors.Select(sensor =>
            {
                string value = sensor.Celsius is short degrees ? $"{degrees} °C" : "—";
                return L($"Датчик {sensor.Index}: {value}", $"Sensor {sensor.Index}: {value}");
            })) + Environment.NewLine + L($"Измерено: {result.ObservedAtUtc.ToLocalTime():g}. Здоровье и износ: —",
                $"Observed: {result.ObservedAtUtc.ToLocalTime():g}. Health and wear: —");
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

    private static string Capacity(long? bytes)
    {
        if (!bytes.HasValue) return "—";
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
