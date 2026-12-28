using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Cleaner;
using PCPulse.Contracts;

namespace DiskPulse.PulseModule.Views;

/// <summary>
/// Explicit, cancellable read-only analysis of a selected local volume.
/// Обычный анализ ничего не сохраняет. Индекс — отдельное подтверждаемое действие.
/// </summary>
public sealed class VolumeAnalysisView : UserControl
{
    private readonly VolumeInventoryService _inventory = new();
    private readonly VolumeAnalysisService _analysis = new();
    private readonly VolumeUsnObservationService _usn = new();
    private readonly VolumeNtfsTreeAllocationService _treeAllocationService = new();
    private readonly ComboBox _mounts = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _refresh = new();
    private readonly Button _start = new();
    private readonly Button _cancel = new();
    private readonly Button _rootAllocation = new();
    private readonly TextBlock _rootAllocationResult = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.9 };
    private readonly IPulseDialogService? _dialogs;
    private bool _awaitingAllocationConfirmation;
    private bool _allocationInProgress;
    private readonly Button _treeAllocation = new();
    private readonly TextBlock _treeAllocationResult = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.9 };
    private bool _awaitingTreeAllocationConfirmation, _treeAllocationInProgress;
    private readonly Button _usnCapture = new(), _usnCheck = new();
    private readonly TextBlock _usnResult = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.9 };
    private VolumeUsnCheckpoint? _usnCheckpoint;
    private bool _awaitingUsnConfirmation, _usnInProgress;
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, IsVisible = false, Height = 6 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
    private readonly StackPanel _results = new() { Spacing = 10 };
    private readonly VolumeFileIndexPanel? _indexPanel;
    private readonly ManualContentComparisonView? _manualComparison;
    private CancellationTokenSource? _activeRead;
    private CancellationTokenSource? _activeScan;
    private readonly RetainedOperationLifetime _lifetime = new();
    private readonly ModuleOperationAdmission _admission;
    private readonly TextBlock _admissionNotice = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private bool _updatingMounts;
    private long _generation;
    private string? _preferredMount;

    private static bool Russian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
    private static string L(string ru, string en) => Russian ? ru : en;
    public static string NavigationLabel => L("Анализ пространства", "Space analysis");

    private sealed record MountChoice(string Path, string Label, VolumeInventoryEntry Volume)
    {
        public override string ToString() => Label;
    }

    public VolumeAnalysisView() : this(null, null, null) { }

    public VolumeAnalysisView(IPulseHostContext hostContext, ModuleOperationAdmission? admission = null) : this(null, null, hostContext, admission) { }

    /// <summary>
    /// An optional explicit choice supplied by the inventory view; it must
    /// be present in a fresh available-local-volume inventory before Start.
    /// </summary>
    public VolumeAnalysisView(VolumeInventoryEntry? selectedVolume, string? selectedMount) : this(selectedVolume, selectedMount, null) { }

    private VolumeAnalysisView(VolumeInventoryEntry? selectedVolume, string? selectedMount, IPulseHostContext? hostContext,
        ModuleOperationAdmission? admission = null)
    {
        _admission = admission ?? new ModuleOperationAdmission();
        _dialogs = hostContext?.Dialogs;
        if (selectedVolume is not null && selectedMount is not null &&
            IsEligibleMount(selectedVolume, selectedMount, OperatingSystem.IsWindows()))
            _preferredMount = Normalize(selectedMount);

        _refresh.Content = L("Обновить тома", "Refresh volumes");
        _refresh.Classes.Add("secondary-btn");
        _start.Content = L("Начать анализ", "Start analysis");
        _start.Classes.Add("primary-btn");
        _cancel.Content = L("Отменить", "Cancel");
        _cancel.Classes.Add("secondary-btn");

        var title = Heading(L("Анализ пространства", "Space analysis"), 28);
        var description = Note(L(
            "Только чтение метаданных выбранного тома. Анализ не читает содержимое файлов, ничего не удаляет и не отправляет. Логические размеры по именам могут включать жёсткие ссылки несколько раз; физическое место неизвестно.",
            "Read-only metadata of the selected volume. Analysis does not read file contents, delete or transmit anything. Logical lengths by name can include hard links more than once; physical space is unknown."));
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var button in new[] { _refresh, _start, _cancel })
        {
            button.Margin = new Thickness(0, 0, 8, 4);
            buttons.Children.Add(button);
        }
        var selection = new StackPanel { Spacing = 6 };
        selection.Children.Add(Heading(L("Том", "Volume"), 13));
        selection.Children.Add(_mounts);
        selection.Children.Add(buttons);
        selection.Children.Add(_progress);
        selection.Children.Add(_status);
        _admissionNotice.Text = L("Очистка или удаление программы выполняется. Новый анализ и операции снимка недоступны до завершения.", "Cleanup or program removal is running. New analysis and snapshot operations are unavailable until it finishes.");
        selection.Children.Add(_admissionNotice);
        var content = new StackPanel { Spacing = 14, Margin = new Thickness(0, 0, 0, 4) };
        content.Children.Add(title);
        content.Children.Add(description);
        content.Children.Add(Card(selection));
        if (OperatingSystem.IsWindows() && _dialogs is not null)
        {
            _rootAllocation.Content = L("Выделено файлам непосредственно в корне (NTFS)", "Allocation reported for files directly in root (NTFS)");
            _rootAllocation.Classes.Add("secondary-btn");
            _rootAllocation.HorizontalAlignment = HorizontalAlignment.Left;
            _rootAllocation.Click += (_, _) => _ = ObserveRootAllocationAsync();
            var allocation = new StackPanel { Spacing = 6 };
            allocation.Children.Add(Heading(L("Выделение файлов корня NTFS", "NTFS root file allocation"), 13));
            allocation.Children.Add(Note(L("Отдельное ограниченное наблюдение метаданных файлов непосредственно в корне. Подкаталоги, дополнительные потоки и метаданные файловой системы не включаются. Не физический объём всего диска.",
                "Separate bounded metadata observation of files directly in the root. Subdirectories, alternate streams and file-system metadata are excluded. Not the physical usage of the entire disk.")));
            allocation.Children.Add(_rootAllocation);
            allocation.Children.Add(_rootAllocationResult);
            content.Children.Add(Card(allocation));
            var treeAllocation = new StackPanel { Spacing = 6 };
            treeAllocation.Children.Add(Heading(L("Выделение обычных файлов NTFS · просмотренные каталоги", "NTFS regular-file allocation · observed directories"), 13));
            treeAllocation.Children.Add(Note(L("Отдельный ограниченный обход метаданных выбранного локального NTFS-тома. Обычные файлы учитываются по подтверждённой идентичности в просмотренной области. Ссылки, небезопасные каталоги и особые записи пропускаются. Пределы: 100 тыс. записей, 4096 каталогов, глубина 32, до 20 секунд (системный вызов может задержать завершение). Наблюдение не атомарно. Не уникальные физические блоки, не полный размер тома.",
                "Separate bounded metadata traversal of the selected local NTFS volume. Regular files are counted by verified identity within observed scope. Links, unsafe directories and special records are skipped. Limits: 100,000 records, 4096 directories, depth 32, up to 20 seconds (an OS call may delay completion). Observations are not atomic. Not unique physical blocks or the full volume size.")));
            _treeAllocation.Content = L("Наблюдать выделение в просмотренных каталогах", "Observe allocation in checked directories");
            _treeAllocation.Classes.Add("secondary-btn");
            _treeAllocation.HorizontalAlignment = HorizontalAlignment.Left;
            _treeAllocation.Click += (_, _) => _ = ObserveTreeAllocationAsync();
            treeAllocation.Children.Add(_treeAllocation);
            treeAllocation.Children.Add(_treeAllocationResult);
            content.Children.Add(Card(treeAllocation));
            var usn = new StackPanel { Spacing = 6 };
            usn.Children.Add(Heading(L("Наблюдение журнала изменений NTFS", "NTFS change journal observation"), 13));
            usn.Children.Add(Note(L("Явный запрос к существующему журналу всего тома. Сначала установите отметку, затем проверьте интервал. Только счётчики наблюдаемых записей журнала, не число файлов; индекс не обновляется. Отметка хранится в памяти до смены тома или обновления списка.",
                "Explicit query of the existing volume-wide journal. Capture a checkpoint, then check the interval. Only counts of observed journal records, not file count; the index is not updated. The checkpoint remains in memory until volume selection or inventory refresh.")));
            _usnCapture.Content = L("Установить отметку", "Capture checkpoint");
            _usnCheck.Content = L("Проверить изменения", "Check changes");
            var usnActions = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var button in new[] { _usnCapture, _usnCheck })
            {
                button.Classes.Add("secondary-btn");
                button.Margin = new Thickness(0, 0, 8, 4);
                usnActions.Children.Add(button);
            }
            _usnCapture.Click += (_, _) => _ = ObserveUsnAsync(check: false);
            _usnCheck.Click += (_, _) => _ = ObserveUsnAsync(check: true);
            usn.Children.Add(usnActions);
            usn.Children.Add(_usnResult);
            content.Children.Add(Card(usn));
        }
        if (OperatingSystem.IsWindows() && hostContext is not null)
        {
            _manualComparison = new ManualContentComparisonView(hostContext.Dialogs, _admission);
            _manualComparison.BusyChanged += OnIndexBusyChanged;
            content.Children.Add(Card(_manualComparison));
            // Каталог индекса создаётся только при явном подтверждённом построении.
            // Чтение и очистка не создают новую папку и не запускают обход.
            string dataDirectory = hostContext.ModuleDataDirectory;
            string indexDirectory = Path.Combine(dataDirectory, "file-index");
            _indexPanel = new VolumeFileIndexPanel(hostContext.Dialogs, _admission,
                (volume, mount, limits, ct) => Task.Run(async () =>
                {
                    if (ct.IsCancellationRequested) return new VolumeFileIndexWriteResult(VolumeFileIndexStatus.Cancelled);
                    if (!VolumeFileIndexService.TryPrepareDedicatedDirectory(dataDirectory, out var index) || index is null)
                        return new VolumeFileIndexWriteResult(VolumeFileIndexStatus.Unavailable);
                    return await index.BuildFromVolumeAsync(volume, mount, consentToPersistRelativePaths: true, indexLimits: limits, cancellationToken: ct);
                }, ct),
                (volume, mount, query, filter, offset, pageSize, ct) => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null)
                        return new VolumeFileIndexSearchResult(folderState.Value, null, [], 0);
                    var index = VolumeFileIndexService.FromDataDirectory(indexDirectory);
                    return await index.SearchVolumeFilteredAsync(volume, mount, query, filter, maxResults: pageSize, offset: offset, cancellationToken: ct);
                }, ct),
                (volume, mount, folder, offset, pageSize, ct) => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null)
                        return VolumeFileIndexBrowseResult.Unavailable(folderState.Value);
                    var index = VolumeFileIndexService.FromDataDirectory(indexDirectory);
                    return await index.BrowseVolumeWithChildFoldersAsync(volume, mount, folder, maxResults: pageSize, offset: offset, cancellationToken: ct);
                }, ct),
                (volume, mount, ct) => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null)
                        return VolumeFileIndexSizeCandidateResult.Unavailable(folderState.Value);
                    var index = VolumeFileIndexService.FromDataDirectory(indexDirectory);
                    return await index.FindVolumeSizeCandidatesAsync(volume, mount, cancellationToken: ct);
                }, ct),
                (volume, mount, ct) => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null)
                        return VolumeFileIndexLargestFilesResult.Unavailable(folderState.Value);
                    var index = VolumeFileIndexService.FromDataDirectory(indexDirectory);
                    return await index.FindVolumeLargestFilesAsync(volume, mount, cancellationToken: ct);
                }, ct),
                (volume, mount, ct) => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null)
                        return VolumeFileIndexCategoryResult.Unavailable(folderState.Value);
                    var index = VolumeFileIndexService.FromDataDirectory(indexDirectory);
                    return await index.FindVolumeCategoriesAsync(volume, mount, cancellationToken: ct);
                }, ct),
                (volume, mount, category, offset, pageSize, ct) => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null)
                        return new VolumeFileIndexSearchResult(folderState.Value, null, [], 0);
                    var index = VolumeFileIndexService.FromDataDirectory(indexDirectory);
                    return await index.ReadVolumeCategoryAsync(volume, mount, category, maxResults: pageSize, offset: offset, cancellationToken: ct);
                }, ct),
                (volume, mount, length, offset, pageSize, ct) => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null)
                        return new VolumeFileIndexSearchResult(folderState.Value, null, [], 0);
                    var index = VolumeFileIndexService.FromDataDirectory(indexDirectory);
                    return await index.ReadVolumeSameSizeAsync(volume, mount, length, maxResults: pageSize, offset: offset, cancellationToken: ct);
                }, ct),
                ct => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null)
                        return folderState == VolumeFileIndexStatus.Empty ?
                            L("Сохранённого снимка нет.", "No saved snapshot.") :
                            L("Каталог индекса недоступен.", "Index directory unavailable.");
                    var result = await VolumeFileIndexService.FromDataDirectory(indexDirectory).ClearAsync(confirmed: true, cancellationToken: ct);
                    return result.Status switch
                    {
                        VolumeFileIndexStatus.Cleared => L("Сохранённый индекс удалён. Файлы пользователя не затронуты.", "Saved index cleared. User files unaffected."),
                        VolumeFileIndexStatus.Empty => L("Сохранённого снимка нет.", "No saved snapshot."),
                        VolumeFileIndexStatus.Busy => L("Индекс используется другим экземпляром.", "Index is busy in another instance."),
                        VolumeFileIndexStatus.Cancelled => L("Операция отменена.", "Operation cancelled."),
                        VolumeFileIndexStatus.ClearPartial => L("Индекс очищен частично; проверьте оставшиеся данные.", "Index was partially cleared; check remaining data."),
                        VolumeFileIndexStatus.RecoveryRequired => L("Неизвестный файл сохранён и не удалён.", "An unknown file was preserved and not deleted."),
                        _ => L("Не удалось полностью очистить индекс. Повторите проверку.", "Index could not be fully cleared. Check again.")
                    };
                }, ct),
                (volume, mount, ct) => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null) return new VolumeFileIndexWriteResult(folderState.Value);
                    return await VolumeFileIndexService.FromDataDirectory(indexDirectory)
                        .PinBaselineVolumeAsync(volume, mount, confirmed: true, cancellationToken: ct);
                }, ct),
                (volume, mount, ageDays, ct) => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null) return new VolumeFileIndexComparison(folderState.Value);
                    return await VolumeFileIndexService.FromDataDirectory(indexDirectory)
                        .CompareBaselineVolumeAsync(volume, mount, ageDays, ct);
                }, ct),
                (volume, mount, folder, ct) => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null) return new VolumeFolderHistoryResult(folderState.Value);
                    return await VolumeFileIndexService.FromDataDirectory(indexDirectory)
                        .ReadFolderHistoryVolumeAsync(volume, mount, folder, ct);
                }, ct),
                (volume, mount, folder, snapshot, settings, ct) => Task.Run(async () =>
                {
                    var folderState = ExistingIndexDirectory(indexDirectory);
                    if (folderState is not null) return new VolumeFolderHistoryResult(folderState.Value);
                    return await VolumeFileIndexService.FromDataDirectory(indexDirectory)
                        .RecordFolderHistoryVolumeAsync(volume, mount, folder, snapshot, settings, confirmed: true, cancellationToken: ct);
                }, ct));
            _indexPanel.BusyChanged += OnIndexBusyChanged;
            content.Children.Add(Card(_indexPanel));
        }
        content.Children.Add(_results);
        Content = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        _refresh.Click += (_, _) => _ = ReloadVolumesAsync();
        _start.Click += (_, _) => _ = StartAnalysisAsync();
        _cancel.Click += (_, _) =>
        {
            _activeScan?.Cancel();
            if (_allocationInProgress)
                _rootAllocationResult.Text = L("Остановка наблюдения…", "Stopping observation…");
            else if (_treeAllocationInProgress)
                _treeAllocationResult.Text = L("Остановка наблюдения каталогов…", "Stopping directory observation…");
            else if (_usnInProgress)
                _usnResult.Text = L("Остановка наблюдения журнала…", "Stopping journal observation…");
            else _status.Text = L("Остановка…", "Stopping…");
            UpdateControls();
        };
        _mounts.SelectionChanged += (_, _) =>
        {
            if (_updatingMounts || _activeScan is not null) return;
            _results.Children.Clear();
            _rootAllocationResult.Text = "";
            _treeAllocationResult.Text = "";
            ResetUsnObservation();
            _preferredMount = (_mounts.SelectedItem as MountChoice)?.Path;
            _status.Text = _preferredMount is null
                ? L("Выберите том для анализа.", "Select a volume to analyze.")
                : L("Том выбран. Нажмите «Начать анализ».", "Volume selected. Press Start analysis.");
            UpdateControls();
        };
        AttachedToVisualTree += (_, _) =>
        {
            // Экземпляр принадлежит корневому виду модуля и сохраняется при
            // переходе на другую вкладку. Автообновление только при первом входе.
            bool first = _lifetime.Attach();
            UpdateControls();
            if (first) _ = ReloadVolumesAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            // Не отменяем начатый пользователем анализ и не сбрасываем отчёт.
            _lifetime.Detach((_awaitingAllocationConfirmation || _awaitingUsnConfirmation || _awaitingTreeAllocationConfirmation) ? _activeScan : null);
            UpdateControls();
        };
        UpdateControls();
    }

    public void RefreshAdmission() => UpdateControls();

    public void DisposeResources()
    {
        if (!_lifetime.Dispose(_activeRead, _activeScan)) return;
        _generation++;
        _indexPanel?.DisposeResources();
        _manualComparison?.DisposeResources();
        _results.Children.Clear();
        _rootAllocationResult.Text = "";
        _treeAllocationResult.Text = "";
        ResetUsnObservation();
        UpdateControls();
    }

    private static VolumeFileIndexStatus? ExistingIndexDirectory(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0
                ? null : VolumeFileIndexStatus.Unavailable;
        }
        catch (FileNotFoundException) { return VolumeFileIndexStatus.Empty; }
        catch (DirectoryNotFoundException) { return VolumeFileIndexStatus.Empty; }
        catch (IOException) { return VolumeFileIndexStatus.Unavailable; }
        catch (UnauthorizedAccessException) { return VolumeFileIndexStatus.Unavailable; }
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>
    /// Pure selection validation from inventory metadata; the traversal itself
    /// independently verifies a ready actual local root. Windows directory
    /// mount points need a future volume-handle-based traversal, not fallback
    /// to their parent drive, so only drive-letter roots are offered here.
    /// </summary>
    public static bool IsEligibleMount(VolumeInventoryEntry volume, string mount, bool windows)
    {
        if (volume.Availability != VolumeInventoryAvailability.Available ||
            string.IsNullOrWhiteSpace(mount))
            return false;
        // Test and validate the syntax without touching the actual filesystem.
        if (windows)
        {
            if (volume.Kind is not (VolumeInventoryKind.Fixed or VolumeInventoryKind.Removable)) return false;
            if (mount.Length != 3 || !char.IsAsciiLetter(mount[0]) || mount[1] != ':' ||
                mount[2] is not ('\\' or '/')) return false;
            return volume.MountPaths.Any(path => string.Equals(path.Replace('/', '\\'), mount.Replace('/', '\\'),
                StringComparison.OrdinalIgnoreCase));
        }
        // Linux inventory deliberately reports local block volumes as Unknown
        // kind. Reuse its exact local-source/filesystem gate, not a kind guess.
        if (volume.Kind is not (VolumeInventoryKind.Unknown or VolumeInventoryKind.Fixed or VolumeInventoryKind.Removable) ||
            string.IsNullOrWhiteSpace(volume.Source) || string.IsNullOrWhiteSpace(volume.FileSystem) ||
            !VolumeInventoryService.CanProbeLinuxMount(new VolumeInventoryService.LinuxMount(
                volume.LogicalId, mount, volume.FileSystem, volume.Source))) return false;
        if (!mount.StartsWith("/", StringComparison.Ordinal) || mount.StartsWith("//", StringComparison.Ordinal))
            return false;
        // A mount namespace path from inventory can contain spaces. Reject
        // arbitrary relative input or dot segments, not legitimate names.
        if (mount.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(p => p is "." or "..")) return false;
        string candidate = mount.TrimEnd('/');
        return volume.MountPaths.Any(path => path.StartsWith("/", StringComparison.Ordinal) &&
            string.Equals(path.TrimEnd('/'), candidate, StringComparison.Ordinal));
    }

    private MountChoice? Selected => _mounts.SelectedItem as MountChoice;
    private bool Idle => _lifetime.IsAttached && !_lifetime.IsDisposed && _activeScan is null && _activeRead is null && _indexPanel?.IsBusy != true && _manualComparison?.IsBusy != true;

    private void UpdateControls()
    {
        bool idle = Idle;
        _refresh.IsEnabled = idle;
        _start.IsEnabled = idle && Selected is not null && _admission.CanAnalyze;
        _rootAllocation.IsEnabled = idle && OperatingSystem.IsWindows() && _dialogs is not null &&
            _admission.CanAnalyze && Selected is { } choice && IsEligibleRootAllocation(choice.Volume, choice.Path);
        _treeAllocation.IsEnabled = _rootAllocation.IsEnabled;
        _usnCapture.IsEnabled = _rootAllocation.IsEnabled;
        _usnCheck.IsEnabled = _usnCapture.IsEnabled && _usnCheckpoint is not null;
        _admissionNotice.IsVisible = _admission.MutationActive;
        _mounts.IsEnabled = idle;
        _cancel.IsEnabled = _lifetime.IsAttached && !_lifetime.IsDisposed && _activeScan is { IsCancellationRequested: false };
        _progress.IsVisible = _lifetime.IsAttached && !_lifetime.IsDisposed && _activeScan is not null;
        _indexPanel?.BindSelection(Selected?.Volume, Selected?.Path, idle && _admission.CanAnalyze);
        _manualComparison?.SetCanOperate(idle && _admission.CanAnalyze);
    }

    private void OnIndexBusyChanged() => UpdateControls();

    private async Task ReloadVolumesAsync()
    {
        if (!Idle) return;
        long generation = ++_generation;
        using var cts = new CancellationTokenSource();
        _activeRead = cts;
        _results.Children.Clear();
        _rootAllocationResult.Text = "";
        _treeAllocationResult.Text = "";
        ResetUsnObservation();
        _status.Text = L("Чтение сведений о локальных томах…", "Reading local volume metadata…");
        _updatingMounts = true;
        _mounts.ItemsSource = null;
        _mounts.SelectedIndex = -1;
        _updatingMounts = false;
        UpdateControls();
        try
        {
            var snapshot = await Task.Run(() => _inventory.Read(cts.Token), cts.Token);
            if (!_lifetime.CanPublish(_activeRead, cts) || generation != _generation) return;
            bool windows = OperatingSystem.IsWindows();
            if (!windows && !OperatingSystem.IsLinux())
            {
                _status.Text = L("Обход томов на этой платформе пока не поддерживается.", "Volume traversal is not supported on this platform yet.");
                return;
            }
            var comparer = windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var choices = snapshot.Volumes.SelectMany(v => v.MountPaths
                .Where(mount => IsEligibleMount(v, mount, windows))
                .Select(mount => new MountChoice(Normalize(mount), string.IsNullOrWhiteSpace(v.Label)
                    ? mount : $"{mount} · {v.Label}", v)))
                .DistinctBy(choice => choice.Path, comparer).OrderBy(choice => choice.Path, comparer).ToArray();
            _updatingMounts = true;
            _mounts.ItemsSource = choices;
            // Do not automatically select a drive just because one exists.
            _mounts.SelectedIndex = _preferredMount is null ? -1 :
                Array.FindIndex(choices, choice => comparer.Equals(choice.Path, _preferredMount));
            _updatingMounts = false;
            _preferredMount = Selected?.Path;
            _status.Text = choices.Length == 0
                ? L("Подтверждённых доступных локальных корней нет.", "No confirmed available local roots.")
                : Selected is null
                    ? L("Выберите том для анализа.", "Select a volume to analyze.")
                    : L("Том выбран. Нажмите «Начать анализ».", "Volume selected. Press Start analysis.");
            if (!snapshot.Complete)
                _status.Text += " " + L("Список томов может быть неполным.", "The volume list may be incomplete.");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_lifetime.CanPublish(_activeRead, cts))
                _status.Text = L("Не удалось получить сведения. Повторите проверку.", "Volume metadata is unavailable. Try again.");
        }
        finally
        {
            if (ReferenceEquals(_activeRead, cts)) _activeRead = null;
            _updatingMounts = false;
            UpdateControls();
        }
    }

    private async Task StartAnalysisAsync()
    {
        if (!Idle || Selected is not { } choice) return;
        using var admission = _admission.TryEnterAnalysis();
        if (admission is null) return;
        long generation = ++_generation;
        using var cts = new CancellationTokenSource();
        _activeScan = cts;
        try
        {
            // A new run or cancellation must never leave the old report looking current.
            _results.Children.Clear();
            _status.Text = L("Чтение метаданных. Общий объём обхода заранее неизвестен.", "Reading metadata. The total traversal size is not known in advance.");
            UpdateControls();
            var progress = new Progress<VolumeAnalysisProgress>(observed =>
            {
                if (!_lifetime.CanPublish(_activeScan, cts) || generation != _generation) return;
                _status.Text = L($"Наблюдалось файлов: {observed.ObservedFiles:N0} · папок: {observed.ObservedDirectories:N0} · логически: {Capacity(observed.LogicalBytesByName, observed.LogicalSizeOverflow)} (итог неизвестен)",
                    $"Observed files: {observed.ObservedFiles:N0} · folders: {observed.ObservedDirectories:N0} · logical: {Capacity(observed.LogicalBytesByName, observed.LogicalSizeOverflow)} (total unknown)");
            });
            var result = await _analysis.AnalyzeAsync(choice.Path, cancellationToken: cts.Token, progress: progress);
            if (!_lifetime.CanPublish(_activeScan, cts) || generation != _generation) return;
            RenderResult(result, choice.Path);
            _status.Text = result.IsPartial
                ? L("Обход завершён с ограничениями. Показаны только полученные сведения.", "Traversal ended with limitations. Only observed data is shown.")
                : L("Обход завершён. Показаны наблюдаемые логические размеры.", "Traversal finished. Observed logical lengths are shown.");
        }
        catch (VolumeAnalysisBusyException)
        {
            if (!_lifetime.IsDisposed && ReferenceEquals(_activeScan, cts) && generation == _generation)
                _status.Text = L("Анализ уже выполняется в другом экземпляре DiskPulse.", "A volume analysis is already running in another DiskPulse instance.");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!_lifetime.IsDisposed && ReferenceEquals(_activeScan, cts) && generation == _generation)
                _status.Text = L("Анализ отменён. Неполный отчёт не сохранён.", "Analysis cancelled. No incomplete report was saved.");
        }
        catch (Exception)
        {
            if (!_lifetime.IsDisposed && ReferenceEquals(_activeScan, cts) && generation == _generation)
                _status.Text = L("Не удалось выполнить анализ. Проверьте доступность тома.", "Analysis unavailable. Check that the volume is still accessible.");
        }
        finally
        {
            if (ReferenceEquals(_activeScan, cts)) _activeScan = null;
            admission.Dispose();
            UpdateControls();
        }
    }

    public static bool IsEligibleRootAllocation(VolumeInventoryEntry volume, string mount) =>
        volume.Kind == VolumeInventoryKind.Fixed &&
        string.Equals(volume.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) &&
        VolumeCapacityHistoryService.TryGetVolumeKey(volume, out _) &&
        IsEligibleMount(volume, mount, windows: true);

    private async Task ObserveRootAllocationAsync()
    {
        if (!Idle || !OperatingSystem.IsWindows() || _dialogs is null ||
            Selected is not { } choice || !IsEligibleRootAllocation(choice.Volume, choice.Path)) return;
        using var admission = _admission.TryEnterAnalysis();
        if (admission is null) return;
        long generation = ++_generation;
        using var cts = new CancellationTokenSource();
        _activeScan = cts;
        _awaitingAllocationConfirmation = true;
        _allocationInProgress = true;
        try
        {
            UpdateControls();
            bool yes = await _dialogs.ConfirmAsync(L("Наблюдать выделение файлов корня", "Observe root file allocation"),
                L($"Том {choice.Path}: только ограниченное чтение метаданных непосредственно в корне NTFS, без содержимого файлов, подкаталогов, изменений или сохранения снимка. Не измеряет физический объём всего диска. Продолжить?",
                  $"Volume {choice.Path}: limited metadata-only observation directly in the NTFS root, without file contents, subdirectories, changes, or a saved snapshot. This does not measure total physical disk usage. Continue?"),
                L("Начать наблюдение", "Observe"), L("Отмена", "Cancel"), false, cts.Token);
            if (!yes || !_lifetime.CanAcceptConfirmation(_activeScan, cts) || generation != _generation) return;
            _awaitingAllocationConfirmation = false;
            _rootAllocationResult.Text = L("Чтение метаданных корня…", "Reading root metadata…");
            var result = await _analysis.ObserveRootFileAllocationAsync(choice.Volume, choice.Path,
                explicitConsent: true, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested && !_lifetime.IsDisposed &&
                ReferenceEquals(_activeScan, cts) && generation == _generation)
            {
                _rootAllocationResult.Text = L("Наблюдение отменено.", "Observation cancelled.");
                return;
            }
            if (!_lifetime.CanPublish(_activeScan, cts) || generation != _generation) return;
            _rootAllocationResult.Text = FormatRootAllocation(result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!_lifetime.IsDisposed && ReferenceEquals(_activeScan, cts) && generation == _generation && !_awaitingAllocationConfirmation)
                _rootAllocationResult.Text = L("Наблюдение отменено.", "Observation cancelled.");
        }
        catch (Exception)
        {
            if (_lifetime.CanPublish(_activeScan, cts) && generation == _generation)
                _rootAllocationResult.Text = L("Сведения о выделении недоступны.", "Allocation unavailable.");
        }
        finally
        {
            _awaitingAllocationConfirmation = false;
            _allocationInProgress = false;
            if (ReferenceEquals(_activeScan, cts)) _activeScan = null;
            admission.Dispose();
            UpdateControls();
        }
    }

    /// <summary>Форматирует только реально сообщённое NTFS выделение и его область наблюдения.</summary>
    public static string FormatRootAllocation(VolumeRootAllocationResult result)
    {
        if (result.Status != VolumeRootAllocationStatus.Observed)
            return result.Status switch
            {
                VolumeRootAllocationStatus.Cancelled => L("Наблюдение отменено.", "Observation cancelled."),
                VolumeRootAllocationStatus.Busy => L("Анализ уже выполняется.", "Analysis already running."),
                VolumeRootAllocationStatus.LimitReached => L("Достигнут предел наблюдения. Итог неизвестен.", "Observation limit reached. Total unknown."),
                VolumeRootAllocationStatus.Unsupported => L("Поддерживаются только подтверждённые локальные корни NTFS.", "Only confirmed local NTFS roots are supported."),
                _ => L("Сведения недоступны или принадлежность данных не подтверждена.", "Data unavailable or identity unverified.")
            };
        string Size(long? bytes) => bytes is >= 0 ? Capacity(bytes.Value) : "—";
        string Count(int? count) => count?.ToString("N0") ?? "—";
        string observed = result.ObservedAtUtc is { } time ? time.ToLocalTime().ToString("g") : "—";
        return L($"Выделено файлам непосредственно в корне (NTFS, без подкаталогов): {Size(result.CompleteObservedRootFileAllocationBytes)}",
            $"Allocation reported for files directly in root (NTFS, excluding subdirectories): {Size(result.CompleteObservedRootFileAllocationBytes)}") +
            "\n" + L($"Известное выделение наблюдаемых уникальных файлов: {Size(result.KnownReportedAllocationBytes)} · данные {(result.CompleteObservedRootFileAllocationBytes.HasValue ? "в наблюдаемой области" : "неполные")}",
                $"Known allocation of observed distinct files: {Size(result.KnownReportedAllocationBytes)} · {(result.CompleteObservedRootFileAllocationBytes.HasValue ? "within observed scope" : "partial data")}") +
            "\n" + L($"Записи файлов: {Count(result.FileEntries)} · уникальные наблюдаемые файлы: {Count(result.ObservedUniqueFiles)} · размер известен: {Count(result.KnownAllocationFiles)} · неизвестен: {Count(result.UnknownAllocationFiles)}",
                $"File records: {Count(result.FileEntries)} · distinct observed files: {Count(result.ObservedUniqueFiles)} · allocation known: {Count(result.KnownAllocationFiles)} · unknown: {Count(result.UnknownAllocationFiles)}") +
            "\n" + L($"Пропущенные небезопасные записи: {Count(result.SkippedUnsafeEntries)} · папки не включены: {Count(result.DirectoryEntriesNotIncluded)} · измерено: {observed}",
                $"Skipped unsafe entries: {Count(result.SkippedUnsafeEntries)} · folders excluded: {Count(result.DirectoryEntriesNotIncluded)} · observed: {observed}") +
            "\n" + L("Не физически уникальные блоки тома, не объём освобождения при удалении.", "Not physically unique volume blocks or reclaimable bytes.");
    }

    private async Task ObserveTreeAllocationAsync()
    {
        if (!Idle || !OperatingSystem.IsWindows() || _dialogs is null ||
            Selected is not { } choice || !IsEligibleRootAllocation(choice.Volume, choice.Path)) return;
        using var admission = _admission.TryEnterAnalysis();
        if (admission is null) return;
        long generation = ++_generation;
        using var cts = new CancellationTokenSource();
        _activeScan = cts;
        _awaitingTreeAllocationConfirmation = true;
        _treeAllocationInProgress = true;
        try
        {
            UpdateControls();
            bool yes = await _dialogs.ConfirmAsync(L("Наблюдать выделение обычных файлов NTFS", "Observe NTFS regular-file allocation"),
                L($"Том {choice.Path}: отдельный ограниченный обход метаданных обычных каталогов без содержимого файлов, изменений или записи индекса. Небезопасные пути пропускаются; полный результат не гарантируется. Не определяет уникальные физические блоки диска. Продолжить?",
                  $"Volume {choice.Path}: separate bounded metadata traversal of ordinary directories, without file contents, changes or an index write. Unsafe paths are skipped; complete results are not guaranteed. This does not measure unique physical disk blocks. Continue?"),
                L("Начать наблюдение", "Observe"), L("Отмена", "Cancel"), false, cts.Token);
            if (!yes || !_lifetime.CanAcceptConfirmation(_activeScan, cts) || generation != _generation) return;
            _awaitingTreeAllocationConfirmation = false;
            _treeAllocationResult.Text = L("Чтение метаданных каталогов…", "Reading directory metadata…");
            var result = await _treeAllocationService.ObserveAsync(choice.Volume, choice.Path,
                explicitConsent: true, token: cts.Token);
            if (cts.IsCancellationRequested && !_lifetime.IsDisposed &&
                ReferenceEquals(_activeScan, cts) && generation == _generation)
            {
                _treeAllocationResult.Text = L("Наблюдение отменено.", "Observation cancelled.");
                return;
            }
            if (!_lifetime.CanPublish(_activeScan, cts) || generation != _generation) return;
            _treeAllocationResult.Text = FormatTreeAllocation(result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!_lifetime.IsDisposed && ReferenceEquals(_activeScan, cts) &&
                generation == _generation && !_awaitingTreeAllocationConfirmation)
                _treeAllocationResult.Text = L("Наблюдение отменено.", "Observation cancelled.");
        }
        catch (Exception)
        {
            if (_lifetime.CanPublish(_activeScan, cts) && generation == _generation)
                _treeAllocationResult.Text = L("Наблюдаемые сведения недоступны.", "Observed allocation unavailable.");
        }
        finally
        {
            _awaitingTreeAllocationConfirmation = false;
            _treeAllocationInProgress = false;
            if (ReferenceEquals(_activeScan, cts)) _activeScan = null;
            admission.Dispose();
            UpdateControls();
        }
    }

    /// <summary>Только сообщённое NTFS выделение и явно измеренная область.</summary>
    public static string FormatTreeAllocation(VolumeNtfsTreeAllocationResult result)
    {
        if (result.Status is not (VolumeNtfsTreeAllocationStatus.Observed or VolumeNtfsTreeAllocationStatus.Partial))
            return result.Status switch
            {
                VolumeNtfsTreeAllocationStatus.Cancelled => L("Наблюдение отменено.", "Observation cancelled."),
                VolumeNtfsTreeAllocationStatus.Busy => L("Анализ уже выполняется.", "Analysis already running."),
                VolumeNtfsTreeAllocationStatus.Unsupported => L("Поддерживаются только подтверждённые локальные корни NTFS.", "Only confirmed local NTFS roots are supported."),
                VolumeNtfsTreeAllocationStatus.Changed => L("Том или наблюдаемая область изменились. Итог неизвестен.", "Volume or observed scope changed. Total unknown."),
                _ => L("Сведения недоступны или принадлежность данных не подтверждена.", "Data unavailable or identity unverified.")
            };
        string Size(long? bytes) => bytes is >= 0 ? Capacity(bytes.Value) : "—";
        string Count(long? count) => count?.ToString("N0") ?? "—";
        bool complete = result.Status == VolumeNtfsTreeAllocationStatus.Observed && !result.LimitReached && result.CompleteObservedRegularFileAllocationBytes.HasValue;
        string time = result.ObservedAtUtc is { } observed ? observed.ToLocalTime().ToString("g") : "—";
        return L($"Выделено обычным файлам NTFS в просмотренных каталогах: {Size(complete ? result.CompleteObservedRegularFileAllocationBytes : null)}",
            $"Allocation reported for regular NTFS files in observed directories: {Size(complete ? result.CompleteObservedRegularFileAllocationBytes : null)}") +
            "\n" + L($"Известное выделение наблюдаемой области: {Size(result.KnownReportedAllocationBytes)} · {(complete ? "полнота в указанной области" : "неполное покрытие или неизвестный итог")}",
                $"Known allocation within observed scope: {Size(result.KnownReportedAllocationBytes)} · {(complete ? "coverage within stated scope" : "partial coverage or unknown total")}") +
            "\n" + L($"Файловых записей: {Count(result.FileEntries)} · подтверждённых уникальных файлов: {Count(result.ObservedUniqueFiles)} · известный размер: {Count(result.KnownAllocationFiles)} · неизвестный: {Count(result.UnknownAllocationFiles)}",
                $"File records: {Count(result.FileEntries)} · verified distinct files: {Count(result.ObservedUniqueFiles)} · allocation known: {Count(result.KnownAllocationFiles)} · unknown: {Count(result.UnknownAllocationFiles)}") +
            "\n" + L($"Повторы идентичности: {Count(result.RepeatedFileIdentityEntries)} · конфликты: {Count(result.IdentityConflicts)} · просмотрено каталогов: {Count(result.DirectoriesObserved)} · пропущено каталогов: {Count(result.SkippedDirectories)} · небезопасных записей: {Count(result.SkippedUnsafeEntries)}",
                $"Repeated identities: {Count(result.RepeatedFileIdentityEntries)} · conflicts: {Count(result.IdentityConflicts)} · directories observed: {Count(result.DirectoriesObserved)} · skipped: {Count(result.SkippedDirectories)} · unsafe entries: {Count(result.SkippedUnsafeEntries)}") +
            (result.LimitReached ? "\n" + L("Достигнут заданный предел наблюдения.", "Observation limit reached.") : "") +
            "\n" + L($"Измерено: {time}. Не учитываются особые виды хранения, дополнительные потоки и метаданные файловой системы; не физические уникальные блоки тома и не освобождаемое место.",
                $"Observed: {time}. Special storage, alternate streams and file-system metadata are excluded; not unique physical blocks or reclaimable bytes.");
    }

    private void ResetUsnObservation()
    {
        _usnCheckpoint = null;
        _usnResult.Text = "";
    }

    private async Task ObserveUsnAsync(bool check)
    {
        if (!Idle || !OperatingSystem.IsWindows() || _dialogs is null ||
            Selected is not { } choice || !IsEligibleRootAllocation(choice.Volume, choice.Path)) return;
        var checkpoint = _usnCheckpoint;
        if (check && checkpoint is null) return;
        using var admission = _admission.TryEnterAnalysis();
        if (admission is null) return;
        long generation = ++_generation;
        using var cts = new CancellationTokenSource();
        _activeScan = cts;
        _awaitingUsnConfirmation = true;
        _usnInProgress = true;
        try
        {
            UpdateControls();
            bool yes = await _dialogs.ConfirmAsync(L("Наблюдение существующего журнала NTFS", "Observe existing NTFS journal"),
                L($"Том {choice.Path}: ограниченное чтение метаданных существующего журнала всего тома. Содержимое файлов не читается; имена и идентификаторы не сохраняются и не показываются. Индекс не изменяется. Понадобится обычный ручной анализ, если сведения недоступны. Продолжить?",
                  $"Volume {choice.Path}: bounded read of the existing volume-wide journal metadata. No file contents; names and identifiers are not stored or displayed. The index is not modified. A regular manual analysis may be needed if data is unavailable. Continue?"),
                L("Наблюдать", "Observe"), L("Отмена", "Cancel"), false, cts.Token);
            if (!yes || !_lifetime.CanAcceptConfirmation(_activeScan, cts) || generation != _generation) return;
            _awaitingUsnConfirmation = false;
            if (!check) _usnCheckpoint = null;
            _usnResult.Text = L("Получение сведений журнала…", "Reading journal metadata…");
            var result = check
                ? await _usn.CheckAsync(choice.Volume, choice.Path, checkpoint!, explicitConsent: true, token: cts.Token)
                : await _usn.CaptureAsync(choice.Volume, choice.Path, explicitConsent: true, token: cts.Token);
            if (cts.IsCancellationRequested && !_lifetime.IsDisposed &&
                ReferenceEquals(_activeScan, cts) && generation == _generation)
            {
                _usnResult.Text = L("Наблюдение отменено.", "Observation cancelled.");
                return;
            }
            if (!_lifetime.CanPublish(_activeScan, cts) || generation != _generation) return;
            if (!check && result.Status == VolumeUsnObservationStatus.Captured)
                _usnCheckpoint = result.Checkpoint;
            if (result.Status == VolumeUsnObservationStatus.CheckpointInvalid)
                _usnCheckpoint = null;
            _usnResult.Text = FormatUsnObservation(result, _usnCheckpoint);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!_lifetime.IsDisposed && ReferenceEquals(_activeScan, cts) &&
                generation == _generation && !_awaitingUsnConfirmation)
                _usnResult.Text = L("Наблюдение отменено.", "Observation cancelled.");
        }
        catch (Exception)
        {
            if (_lifetime.CanPublish(_activeScan, cts) && generation == _generation)
                _usnResult.Text = L("Сведения журнала недоступны. Доступен обычный ручной анализ.", "Journal data unavailable. Regular manual analysis is available.");
        }
        finally
        {
            _awaitingUsnConfirmation = false;
            _usnInProgress = false;
            if (ReferenceEquals(_activeScan, cts)) _activeScan = null;
            admission.Dispose();
            UpdateControls();
        }
    }

    public static string FormatUsnObservation(VolumeUsnObservationResult result, VolumeUsnCheckpoint? checkpoint)
    {
        string fallback = L("Обычный ручной анализ доступен отдельно; индекс не изменён.", "Regular manual analysis is available separately; the index is unchanged.");
        string timestamp = result.ObservedAtUtc is { } observed
            ? "\n" + L($"Наблюдение: {observed.ToLocalTime():g}", $"Observed: {observed.ToLocalTime():g}") : "";
        string interval = checkpoint is null ? "" : "\n" +
            L($"Отметка установлена: {checkpoint.CapturedAtUtc.ToLocalTime():g}", $"Checkpoint captured: {checkpoint.CapturedAtUtc.ToLocalTime():g}");
        return result.Status switch
        {
            VolumeUsnObservationStatus.Captured when checkpoint is not null =>
                L("Отметка текущего сеанса установлена. Нажмите «Проверить изменения» позднее.", "Session checkpoint captured. Select Check changes later.") + interval,
            VolumeUsnObservationStatus.CursorUnchanged =>
                L("Курсор журнала не продвинулся в момент проверки. Это не доказательство отсутствия изменений файлов.", "Journal cursor did not advance at the check. This does not prove that files are unchanged.") + timestamp + interval,
            VolumeUsnObservationStatus.Advanced when result.Counts is { } counts =>
                L($"Наблюдаемые записи журнала за проверенный интервал: {counts.Records:N0}. Создание: {counts.Create:N0}; удаление: {counts.Delete:N0}; переименование: {counts.Rename:N0}; жёсткие ссылки: {counts.HardLink:N0}; изменение данных: {counts.DataChange:N0}. Это не число уникальных файлов; причины могут пересекаться.",
                  $"Observed journal records in the checked interval: {counts.Records:N0}. Create: {counts.Create:N0}; delete: {counts.Delete:N0}; rename: {counts.Rename:N0}; hard links: {counts.HardLink:N0}; data change: {counts.DataChange:N0}. Not a count of distinct files; reasons may overlap.") +
                (result.MoreRecentEventsPossible ? "\n" + L("Возможны более новые записи после проверенной границы.", "More recent records beyond the checked boundary are possible.") : "") + timestamp + interval + "\n" + fallback,
            VolumeUsnObservationStatus.AdvancedIncomplete =>
                L("Интервал не удалось проверить полностью: счётчики неизвестны. Причиной может быть ограничение чтения или поддержка формата.", "Interval could not be fully verified: counts are unknown. Read limits or unsupported format may be the cause.") + "\n" + fallback,
            VolumeUsnObservationStatus.CheckpointInvalid =>
                L("Отметка недействительна: журнал пересоздан, вышел за пределы хранения или том изменился. Установите новую отметку.", "Checkpoint invalid: journal recreated, retention window exceeded or volume changed. Capture a new checkpoint.") + "\n" + fallback,
            VolumeUsnObservationStatus.AccessDenied =>
                L("Windows не разрешила чтение журнала с текущими правами. Права не повышались.", "Windows denied journal access with current permissions. No elevation was requested.") + "\n" + fallback,
            VolumeUsnObservationStatus.JournalUnavailable =>
                L("Существующий журнал недоступен. DiskPulse не создаёт и не изменяет журнал.", "Existing journal unavailable. DiskPulse does not create or alter it.") + "\n" + fallback,
            VolumeUsnObservationStatus.Busy => L("Анализ уже выполняется в другом экземпляре.", "Analysis already running in another instance."),
            VolumeUsnObservationStatus.Cancelled => L("Наблюдение отменено.", "Observation cancelled."),
            VolumeUsnObservationStatus.Unsupported => L("Поддерживаются только подтверждённые локальные корни NTFS.", "Only confirmed local NTFS roots are supported."),
            _ => L("Сведения журнала недоступны.", "Journal metadata unavailable.") + "\n" + fallback
        };
    }

    private void RenderResult(VolumeAnalysisResult result, string mount)
    {
        var t = result.Traversal;
        long knownFiles = result.Categories.Sum(c => c.KnownLogicalFiles);
        bool hasKnown = knownFiles > 0 || !result.IsPartial;
        string logical = hasKnown ? Capacity(t.LogicalBytesByName, result.LogicalSizeOverflow) : "—";
        var overview = new StackPanel { Spacing = 6 };
        overview.Children.Add(Heading($"{L("Том", "Volume")} {mount}", 15));
        overview.Children.Add(Note(L(
            $"Проверено: {t.FinishedAtUtc.ToLocalTime():g} · {Elapsed(t.FinishedAtUtc - t.StartedAtUtc)}",
            $"Checked: {t.FinishedAtUtc.ToLocalTime():g} · {Elapsed(t.FinishedAtUtc - t.StartedAtUtc)}")));
        overview.Children.Add(Heading(logical, 28));
        overview.Children.Add(Note(L("Наблюдаемые логические байты по именам · не физическое место",
            "Observed logical bytes by name · not physical space")));
        overview.Children.Add(Note(L(
            $"Файлы: {t.ObservedFiles:N0} · Папки: {t.ObservedDirectories:N0} · Проверено записей: {t.ExaminedEntries:N0}",
            $"Files: {t.ObservedFiles:N0} · Folders: {t.ObservedDirectories:N0} · Examined entries: {t.ExaminedEntries:N0}")));
        overview.Children.Add(Note(L(
            $"Неизвестный размер: {result.UnknownLogicalFiles:N0} · Физический объём: —",
            $"Unknown length: {result.UnknownLogicalFiles:N0} · Physical allocation: —")));
        overview.Children.Add(Heading(result.IsPartial ? L("Неполное покрытие", "Partial coverage")
            : L("Обход доступной области завершён", "Accessible scope traversed"), 13));
        overview.Children.Add(Note(EndReason(t.EndReason)));
        overview.Children.Add(Note(L(
            $"Ссылки/placeholder: {t.SkippedLinksOrOffline:N0} · Другие точки монтирования: {t.SkippedMounts:N0} · Недоступно: {t.UnavailableEntries:N0} · Ограничение глубины: {t.DepthLimitSkips:N0}",
            $"Links/placeholders: {t.SkippedLinksOrOffline:N0} · Other mounts: {t.SkippedMounts:N0} · Unavailable: {t.UnavailableEntries:N0} · Depth limit: {t.DepthLimitSkips:N0}")));
        if (result.LogicalSizeOverflow)
            overview.Children.Add(Note(L("Счётчик размера переполнен; значение является нижней границей.", "Size counter overflowed; the value is a lower bound.")));
        _results.Children.Add(Card(overview));

        // Единый фильтр по категории для диаграммы и ограниченного списка.
        // Категории без известной длины остаются видимы, но не попадают в топ.
        var categoryChoices = new VolumeFileClass?[] { null }.Concat(
            result.Categories.Where(c => c.ObservedFiles > 0).OrderByDescending(c => c.LogicalBytesByName)
                .Select(c => (VolumeFileClass?)c.Class)).ToArray();
        var categoryFilter = new ComboBox
        {
            ItemsSource = categoryChoices.Select(c => c.HasValue ? CategoryName(c.Value) : L("Все категории", "All categories")).ToArray(),
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Avalonia.Automation.AutomationProperties.SetName(categoryFilter, L("Категория файлов", "File category"));
        var categoryButtons = new Dictionary<VolumeFileClass, Button>();
        var chart = new StackPanel { Spacing = 7 };
        chart.Children.Add(Heading(L("Категории", "Categories"), 18));
        chart.Children.Add(Note(L("Доли наблюдаемых логических размеров, не заполнение диска. Категории определены по именам, не по содержимому.",
            "Share of observed logical lengths, not disk usage. Categories are name-based, not content-based.")));
        foreach (var category in result.Categories.OrderByDescending(c => c.LogicalBytesByName))
        {
            if (category.ObservedFiles == 0) continue;
            var known = category.KnownLogicalFiles > 0;
            var row = new StackPanel { Spacing = 3 };
            row.Children.Add(Heading($"{CategoryName(category.Class)} · {category.ObservedFiles:N0}", 12));
            string size = known ? Capacity(category.LogicalBytesByName, category.LogicalSizeOverflow) : "—";
            bool comparable = known && !result.LogicalSizeOverflow && !category.LogicalSizeOverflow && t.LogicalBytesByName > 0;
            double percent = comparable ? Math.Clamp(category.LogicalBytesByName * 100d / t.LogicalBytesByName, 0, 100) : 0;
            row.Children.Add(Note(comparable ? $"{size} · {percent:0.#}%" : size));
            if (comparable)
                row.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = percent, Height = 5, IsIndeterminate = false });
            var button = new Button
            {
                Content = row, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(5)
            };
            button.Classes.Add("secondary-btn");
            button.Classes.Add("embedded-nav-btn");
            categoryButtons[category.Class] = button;
            int index = Array.IndexOf(categoryChoices, (VolumeFileClass?)category.Class);
            button.Click += (_, _) => categoryFilter.SelectedIndex = categoryFilter.SelectedIndex == index ? 0 : index;
            chart.Children.Add(button);
        }
        if (!result.Categories.Any(c => c.ObservedFiles > 0))
            chart.Children.Add(Note(L("Нет наблюдавшихся файлов.", "No observed files.")));

        var ageChart = new StackPanel { Spacing = 5 };
        ageChart.Children.Add(Heading(L("Давность последней записи", "Last modification age"), 18));
        ageChart.Children.Add(Note(L(
            "Независимая группировка тех же файлов. Дата записи не показывает, когда файл использовали; это не рекомендация удалить.",
            "A separate grouping of the same files. Last modification is not last use and is not deletion advice.")));
        foreach (var age in result.Ages.Where(a => a.ObservedFiles > 0))
        {
            string bytes = age.KnownLogicalFiles > 0 ? Capacity(age.LogicalBytesByName, age.LogicalSizeOverflow) : "—";
            ageChart.Children.Add(PathRow(AgeName(age.Age),
                $"{age.ObservedFiles:N0} · {bytes}"));
        }
        if (!result.Ages.Any(a => a.ObservedFiles > 0))
            ageChart.Children.Add(Note(L("Нет наблюдавшихся файлов.", "No observed files.")));
        _results.Children.Add(ResponsivePair(Card(chart), Card(ageChart)));

        var treemap = new FolderTreemapView(result);
        _results.Children.Add(Card(treemap));
        var files = new StackPanel { Spacing = 6 };
        var folders = new StackPanel { Spacing = 6 };
        var folderButtons = new Dictionary<string, Button>(StringComparer.Ordinal);
        string? selectedFolder = null;
        var clearFilter = new Button { Content = L("Сбросить выбор папки", "Clear folder selection"),
            HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = false };
        clearFilter.Classes.Add("secondary-btn");
        folders.Children.Add(Heading(L("Папки в корне · до 100", "Top-level folders · up to 100"), 18));
        folders.Children.Add(Note(L("Только наблюдавшиеся потомки, не гарантированный полный размер.", "Observed descendants only, not a guaranteed complete size.")));
        folders.Children.Add(clearFilter);

        var fileTitle = Heading(L("Крупнейшие файлы · до 100", "Largest files · up to 100"), 18);
        var filterNote = Note("");
        var search = new TextBox { Watermark = L("Поиск по пути в топ-100", "Search paths in top 100") };
        Avalonia.Automation.AutomationProperties.SetName(search, L("Поиск файлов", "File search"));
        var sort = new ComboBox
        {
            ItemsSource = new[] { L("Сначала крупные", "Largest first"), L("Сначала маленькие", "Smallest first"), L("По пути А–Я", "Path A–Z") },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Avalonia.Automation.AutomationProperties.SetName(sort, L("Сортировка файлов", "File sort"));
        var selectionSummary = Note("");
        var fileItems = new StackPanel { Spacing = 6 };
        files.Children.Add(fileTitle);
        files.Children.Add(filterNote);
        files.Children.Add(search);
        files.Children.Add(categoryFilter);
        files.Children.Add(sort);
        files.Children.Add(selectionSummary);
        files.Children.Add(fileItems);

        void RefreshFiles()
        {
            fileItems.Children.Clear();
            VolumeFileClass? selectedClass = categoryFilter.SelectedIndex >= 0 &&
                categoryFilter.SelectedIndex < categoryChoices.Length ? categoryChoices[categoryFilter.SelectedIndex] : null;
            foreach (var (group, button) in categoryButtons) button.Classes.Set("active", group == selectedClass);
            var matches = FilterTopFiles(result.LargestFiles, selectedFolder, search.Text, sort.SelectedIndex, selectedClass);
            selectionSummary.Text = L($"Показано {matches.Count:N0} из {result.LargestFiles.Count:N0} наблюдавшихся файлов топа.",
                $"Showing {matches.Count:N0} of {result.LargestFiles.Count:N0} files retained in the top list.");
            foreach (var item in matches)
                fileItems.Children.Add(PathRow(item.RelativePath, $"{Capacity(item.LogicalBytesByName)} · {CategoryName(item.Class)}"));
            if (matches.Count == 0)
                fileItems.Children.Add(Note(L("Ничего не найдено в сохранённом топ-100.", "No matches in the retained top 100.")));
        }

        void ApplyFolder(string? path)
        {
            selectedFolder = path;
            bool represented = treemap.SetSelection(path, notify: false);
            if (!represented) treemap.SetSelection(null, notify: false);
            foreach (var (folder, button) in folderButtons)
                button.Classes.Set("active", string.Equals(folder, path, StringComparison.Ordinal));
            clearFilter.IsEnabled = path is not null;
            fileTitle.Text = path is null ? L("Крупнейшие файлы · до 100", "Largest files · up to 100")
                : L($"Из общего топ-100: {path}", $"From overall top 100: {path}");
            filterNote.Text = path is null
                ? L("Поиск и сортировка только по наблюдавшемуся топу, не всему диску.", "Search and sort only retained top files, not the entire disk.")
                : L("Фильтр по верхней папке среди уже сохранённых 100 крупнейших файлов; это не полный список папки.",
                    "Filter of the retained 100 largest files, not a complete folder listing.");
            if (path is not null && !represented)
                filterNote.Text += " " + L("Выбранная папка не входит в ограниченную карту.", "The selected folder is outside the bounded map.");
            RefreshFiles();
        }
        search.TextChanged += (_, _) => RefreshFiles();
        sort.SelectionChanged += (_, _) => RefreshFiles();
        categoryFilter.SelectionChanged += (_, _) => RefreshFiles();

        foreach (var item in result.LargestDirectChildFolders)
        {
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(3),
                Content = PathRow(item.RelativePath, $"{Capacity(item.LogicalBytesByName, item.LogicalSizeOverflow)} · " +
                    L($"файлов: {item.KnownLogicalFiles:N0}/{item.ObservedFiles:N0}", $"files: {item.KnownLogicalFiles:N0}/{item.ObservedFiles:N0}"))
            };
            button.Classes.Add("secondary-btn");
            button.Classes.Add("embedded-nav-btn");
            var folderPath = item.RelativePath;
            button.Click += (_, _) => ApplyFolder(string.Equals(selectedFolder, folderPath, StringComparison.Ordinal) ? null : folderPath);
            if (folderButtons.TryAdd(folderPath, button)) folders.Children.Add(button);
        }
        if (result.LargestDirectChildFolders.Count == 0)
            folders.Children.Add(Note(L("Нет папок с известными размерами файлов.", "No folders with known file lengths.")));
        clearFilter.Click += (_, _) => ApplyFolder(null);
        treemap.SelectionChanged += ApplyFolder;
        ApplyFolder(null);
        _results.Children.Add(ResponsivePair(Card(files), Card(folders)));
    }

    /// <summary>Exact first component of a local relative path; never prefix matching.</summary>
    public static bool IsFileInTopFolder(string relativePath, string folder)
    {
        var relative = relativePath.AsSpan();
        int separator = relative.IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return separator > 0 && relative[..separator].Equals(folder.AsSpan(),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>Filter and sort the observed bounded list, never a full-disk search.</summary>
    public static IReadOnlyList<VolumeAnalysisFile> FilterTopFiles(IEnumerable<VolumeAnalysisFile> files,
        string? selectedFolder, string? query, int sortIndex, VolumeFileClass? selectedClass = null)
    {
        string q = query?.Trim() ?? "";
        var filtered = files.Where(item => (selectedFolder is null || IsFileInTopFolder(item.RelativePath, selectedFolder))
            && (selectedClass is null || item.Class == selectedClass)
            && (q.Length == 0 || item.RelativePath.Contains(q, StringComparison.OrdinalIgnoreCase)));
        return (sortIndex switch
        {
            1 => filtered.OrderBy(item => item.LogicalBytesByName).ThenBy(item => item.RelativePath, StringComparer.Ordinal),
            2 => filtered.OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.RelativePath, StringComparer.Ordinal),
            _ => filtered.OrderByDescending(item => item.LogicalBytesByName).ThenBy(item => item.RelativePath, StringComparer.Ordinal)
        }).ToArray();
    }

    private static Control ResponsivePair(Control left, Control right)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), RowDefinitions = new RowDefinitions("Auto") };
        grid.Children.Add(left);
        grid.Children.Add(right);
        Grid.SetColumn(right, 1);
        right.Margin = new Thickness(10, 0, 0, 0);
        bool compact = false;
        grid.SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < 680;
            if (narrow == compact) return;
            compact = narrow;
            grid.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "*,*");
            grid.RowDefinitions = new RowDefinitions(narrow ? "Auto,Auto" : "Auto");
            Grid.SetColumn(right, narrow ? 0 : 1);
            Grid.SetRow(right, narrow ? 1 : 0);
            right.Margin = narrow ? new Thickness(0, 10, 0, 0) : new Thickness(10, 0, 0, 0);
        };
        return grid;
    }

    private static Control PathRow(string relativePath, string size)
    {
        var row = new StackPanel { Spacing = 2 };
        row.Children.Add(Heading(relativePath, 13));
        row.Children.Add(Note(size));
        return new Border { Child = row, Padding = new Thickness(8), Classes = { "inner-card" } };
    }

    private static Border Card(Control child)
    {
        var box = new Border
        {
            Child = child, Padding = new Thickness(16), VerticalAlignment = VerticalAlignment.Top,
            Classes = { "card" }
        };
        return box;
    }

    private static TextBlock Heading(string text, double size) => new()
    {
        Text = text, FontSize = size, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap
    };
    private static TextBlock Note(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "inventory-secondary" }
    };

    private static string Capacity(long bytes, bool overflow = false)
    {
        string[] units = Russian ? ["Б", "КиБ", "МиБ", "ГиБ", "ТиБ", "ПиБ", "ЭиБ"]
            : ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        // Rounded unit display, never claim an exact physical byte count.
        return $"{(overflow ? "≥ " : "")}{value:0.##} {units[unit]}";
    }

    private static string Elapsed(TimeSpan elapsed) =>
        elapsed.TotalMinutes >= 1
            ? L($"{elapsed.TotalMinutes:0.#} мин", $"{elapsed.TotalMinutes:0.#} min")
            : L($"{Math.Max(0, elapsed.TotalSeconds):0.#} с", $"{Math.Max(0, elapsed.TotalSeconds):0.#} s");

    private static string EndReason(VolumeTraversalEndReason reason) => reason switch
    {
        VolumeTraversalEndReason.Exhausted => L("Доступный обход исчерпан.", "Available traversal exhausted."),
        VolumeTraversalEndReason.EntryLimit => L("Достигнут лимит записей.", "Entry limit reached."),
        VolumeTraversalEndReason.TimeLimit => L("Достигнут лимит времени.", "Time limit reached."),
        VolumeTraversalEndReason.RootUnavailable => L("Корень тома недоступен или не подтверждён.", "Volume root unavailable or not verified."),
        VolumeTraversalEndReason.BoundaryUnavailable => L("Граница обхода изменилась или недоступна.", "Traversal boundary changed or became unavailable."),
        _ => L("Причина завершения неизвестна.", "End reason unknown.")
    };

    private static string AgeName(VolumeFileAge age) => age switch
    {
        VolumeFileAge.Under30Days => L("Меньше 30 дней", "Less than 30 days"),
        VolumeFileAge.From30To89Days => L("30–89 дней", "30–89 days"),
        VolumeFileAge.From90To179Days => L("90–179 дней", "90–179 days"),
        VolumeFileAge.AtLeast180Days => L("180 дней и больше", "180 days or older"),
        _ => L("Дата записи неизвестна", "Modification time unknown")
    };

    internal static string CategoryName(VolumeFileClass category) => category switch
    {
        VolumeFileClass.SystemLocation => L("Системные пути по имени", "System paths by name"),
        VolumeFileClass.ApplicationLocation => L("Каталоги программ по имени", "Application paths by name"),
        VolumeFileClass.DevelopmentLocation => L("Каталоги разработки", "Development paths"),
        VolumeFileClass.Documents => L("Документы", "Documents"),
        VolumeFileClass.Images => L("Изображения", "Images"),
        VolumeFileClass.Video => L("Видео", "Video"),
        VolumeFileClass.Audio => L("Аудио", "Audio"),
        VolumeFileClass.Archives => L("Архивы", "Archives"),
        VolumeFileClass.TemporaryOrLogType => L("Временные / журналы по расширению", "Temporary / log extensions"),
        VolumeFileClass.GameLocation => L("Игровые каталоги по пути", "Game paths by name"),
        VolumeFileClass.CacheLocation => L("Кэши по имени каталога", "Cache paths by name"),
        VolumeFileClass.SourceCode => L("Исходный код и проекты", "Source code and projects"),
        VolumeFileClass.CadModel => L("CAD и 3D-модели", "CAD and 3D models"),
        VolumeFileClass.VirtualDisk => L("Виртуальные диски", "Virtual disks"),
        VolumeFileClass.Database => L("Файлы баз данных", "Database files"),
        VolumeFileClass.Installer => L("Установочные пакеты", "Installer packages"),
        VolumeFileClass.BackupType => L("Резервные копии по расширению", "Backup extensions"),
        VolumeFileClass.Other => L("Прочее", "Other"),
        _ => L("Неизвестно", "Unknown")
    };
}
