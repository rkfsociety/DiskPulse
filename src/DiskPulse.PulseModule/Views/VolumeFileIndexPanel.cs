using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;
using Cleaner;
using PCPulse.Contracts;

namespace DiskPulse.PulseModule.Views;

/// <summary>
/// Явно управляемый локальный снимок: без фонового сканирования, открытия путей
/// и разрешений на очистку. Все операции начинаются кнопкой пользователя.
/// </summary>
internal sealed class VolumeFileIndexPanel : UserControl
{
    private const int PageSize = 100;
    private readonly IPulseDialogService _dialogs;
    private readonly Func<VolumeInventoryEntry, string, VolumeFileIndexLimits, CancellationToken, Task<VolumeFileIndexWriteResult>> _save;
    private readonly Func<VolumeInventoryEntry, string, string, VolumeFileIndexSearchFilter, int, int, CancellationToken, Task<VolumeFileIndexSearchResult>> _search;
    private readonly Func<VolumeInventoryEntry, string, string, int, int, CancellationToken, Task<VolumeFileIndexBrowseResult>> _browse;
    private readonly Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexSizeCandidateResult>> _sizeCandidates;
    private readonly Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexLargestFilesResult>> _largestFiles;
    private readonly Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexCategoryResult>> _categories;
    private readonly Func<VolumeInventoryEntry, string, VolumeFileClass, int, int, CancellationToken, Task<VolumeFileIndexSearchResult>> _categoryPage;
    private readonly Func<VolumeInventoryEntry, string, long, int, int, CancellationToken, Task<VolumeFileIndexSearchResult>> _sameSizePage;
    private readonly Func<CancellationToken, Task<string>> _clear;
    private readonly Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexWriteResult>> _pinBaseline;
    private readonly Func<VolumeInventoryEntry, string, int, CancellationToken, Task<VolumeFileIndexComparison>> _compareBaseline;
    private readonly Button _pin = new(), _compare = new(), _folderHistoryOpen = new(), _folderHistoryRecord = new();
    private readonly Func<VolumeInventoryEntry, string, string, CancellationToken, Task<VolumeFolderHistoryResult>> _readFolderHistory;
    private readonly Func<VolumeInventoryEntry, string, string, VolumeFileIndexDescriptor, VolumeFolderHistorySettings, CancellationToken, Task<VolumeFolderHistoryResult>> _recordFolderHistory;
    private readonly ComboBox _folderRetentionDays = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _folderMaxPoints = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private static readonly int[] FolderRetentionChoices = [7, 30, 90];
    private static readonly int[] FolderPointChoices = [128, 512, 1024];
    private ComboBox? _historyPicker;
    private sealed record HistoryFolderChoice(string Path, string Label)
    {
        public override string ToString() => Label;
    }
    private readonly ComboBox _baselineAge = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private static readonly int[] BaselineAgeDays = [7, 30, 90];
    private readonly Button _build = new(), _find = new(), _clearIndex = new(), _cancel = new(), _previous = new(), _next = new();
    private readonly Button _browseRoot = new(), _up = new(), _candidateGroups = new(), _largest = new(), _categoryGroups = new();
    private readonly ComboBox _preset = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _searchFilter = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _query = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MaxLength = 256 };
    private readonly TextBlock _status = Note(""), _range = Note(""), _folderText = Note("");
    private readonly StackPanel _folderNavigation = new() { Spacing = 3, IsVisible = false };
    private readonly StackPanel _rows = new() { Spacing = 5 };
    private readonly ScrollViewer _scroll;
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, IsVisible = false, Height = 6 };
    private readonly RetainedOperationLifetime _lifetime = new();
    private readonly ModuleOperationAdmission _admission;
    private IDisposable? _admissionLease;
    private CancellationTokenSource? _active;
    private bool _awaitingConfirmation;
    private VolumeInventoryEntry? _volume;
    private string? _mount;
    private VolumeFileIndexDescriptor? _descriptor;
    private FolderTreemapView? _browseMap;
    private string _lastQuery = "";
    private VolumeFileIndexSearchFilter _lastSearchFilter;
    private string _folder = "";
    private bool _browseMode;
    private long? _sameSize;
    private VolumeFileClass? _category;
    private int _offset;
    private long _total;
    private bool _canOperate;

    public bool IsBusy => _active is not null;
    public event Action? BusyChanged;

    private static bool Russian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
    private static string L(string ru, string en) => Russian ? ru : en;

    public VolumeFileIndexPanel(IPulseDialogService dialogs, ModuleOperationAdmission admission,
        Func<VolumeInventoryEntry, string, VolumeFileIndexLimits, CancellationToken, Task<VolumeFileIndexWriteResult>> save,
        Func<VolumeInventoryEntry, string, string, VolumeFileIndexSearchFilter, int, int, CancellationToken, Task<VolumeFileIndexSearchResult>> search,
        Func<VolumeInventoryEntry, string, string, int, int, CancellationToken, Task<VolumeFileIndexBrowseResult>> browse,
        Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexSizeCandidateResult>> sizeCandidates,
        Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexLargestFilesResult>> largestFiles,
        Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexCategoryResult>> categories,
        Func<VolumeInventoryEntry, string, VolumeFileClass, int, int, CancellationToken, Task<VolumeFileIndexSearchResult>> categoryPage,
        Func<VolumeInventoryEntry, string, long, int, int, CancellationToken, Task<VolumeFileIndexSearchResult>> sameSizePage,
        Func<CancellationToken, Task<string>> clear,
        Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexWriteResult>> pinBaseline,
        Func<VolumeInventoryEntry, string, int, CancellationToken, Task<VolumeFileIndexComparison>> compareBaseline,
        Func<VolumeInventoryEntry, string, string, CancellationToken, Task<VolumeFolderHistoryResult>> readFolderHistory,
        Func<VolumeInventoryEntry, string, string, VolumeFileIndexDescriptor, VolumeFolderHistorySettings, CancellationToken, Task<VolumeFolderHistoryResult>> recordFolderHistory)
    {
        _dialogs = dialogs;
        _admission = admission;
        _save = save;
        _search = search;
        _browse = browse;
        _sizeCandidates = sizeCandidates;
        _largestFiles = largestFiles;
        _categories = categories;
        _categoryPage = categoryPage;
        _sameSizePage = sameSizePage;
        _clear = clear;
        _pinBaseline = pinBaseline;
        _compareBaseline = compareBaseline;
        _readFolderHistory = readFolderHistory;
        _recordFolderHistory = recordFolderHistory;
        _folderHistoryOpen.Content = L("История папок", "Folder history");
        _folderHistoryRecord.Content = L("Записать точку выбранной папки", "Record selected folder observation");
        _folderRetentionDays.ItemsSource = FolderRetentionChoices.Select(days => L($"{days} дней", $"{days} days")).ToArray();
        _folderRetentionDays.SelectedIndex = 1;
        _folderMaxPoints.ItemsSource = FolderPointChoices.Select(points => L($"{points:N0} точек", $"{points:N0} points")).ToArray();
        _folderMaxPoints.SelectedIndex = 1;
        Avalonia.Automation.AutomationProperties.SetName(_folderRetentionDays, L("Срок хранения истории папок", "Folder history retention"));
        Avalonia.Automation.AutomationProperties.SetName(_folderMaxPoints, L("Предел точек всей истории папок", "Total folder history point limit"));
        _pin.Content = L("Закрепить эталон", "Pin baseline");
        _compare.Content = L("Сравнить с эталоном", "Compare with baseline");
        _baselineAge.ItemsSource = BaselineAgeDays.Select(days => L($"{days} дней", $"{days} days")).ToArray();
        _baselineAge.SelectedIndex = 1;
        Avalonia.Automation.AutomationProperties.SetName(_baselineAge, L("Максимальная давность эталона", "Maximum baseline age"));
        _preset.ItemsSource = new[]
        {
            L("Стандартный · 250 тыс. записей / 64 МиБ", "Standard · 250,000 records / 64 MiB"),
            L("Расширенный · 1 млн записей / 128 МиБ", "Extended · 1,000,000 records / 128 MiB")
        };
        _preset.SelectedIndex = 0;
        Avalonia.Automation.AutomationProperties.SetName(_preset, L("Предел размера файлового снимка", "File snapshot size limit"));
        _build.Content = L("Создать / обновить снимок", "Create / refresh snapshot");
        _find.Content = L("Найти в снимке", "Search snapshot");
        _browseRoot.Content = L("Папки снимка", "Browse snapshot");
        _candidateGroups.Content = L("Похожие размеры", "Same-size candidates");
        _largest.Content = L("Крупнейшие файлы", "Largest files");
        _categoryGroups.Content = L("Категории файлов", "File categories");
        _up.Content = L("↑ Уровень выше", "↑ Parent folder");
        _clearIndex.Content = L("Удалить сохранённый снимок", "Clear saved snapshot");
        _cancel.Content = L("Отменить", "Cancel");
        _previous.Content = L("Назад", "Previous");
        _next.Content = L("Далее", "Next");
        _query.Watermark = L("Имя файла или часть пути", "File name or part of path");
        _searchFilter.ItemsSource = Enum.GetValues<VolumeFileIndexSearchFilter>().Select(SearchFilterLabel).ToArray();
        _searchFilter.SelectedIndex = 0;
        Avalonia.Automation.AutomationProperties.SetName(_searchFilter,
            L("Фильтр записей снимка", "Snapshot record filter"));
        Avalonia.Automation.AutomationProperties.SetName(_query, L("Поиск по снимку", "Snapshot search"));
        foreach (var b in new[] { _build, _find, _clearIndex, _cancel, _previous, _next, _browseRoot, _up, _candidateGroups, _largest, _categoryGroups, _pin, _compare, _folderHistoryOpen, _folderHistoryRecord })
        {
            b.Classes.Add(b == _build ? "primary-btn" : "secondary-btn");
            b.Margin = new Thickness(0, 0, 8, 4);
        }
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var button in new[] { _build, _clearIndex, _cancel }) actions.Children.Add(button);
        var queryBar = new StackPanel { Spacing = 5 };
        queryBar.Children.Add(_query);
        queryBar.Children.Add(_searchFilter);
        var queryActions = new WrapPanel { Orientation = Orientation.Horizontal };
        queryActions.Children.Add(_find);
        queryActions.Children.Add(_browseRoot);
        queryActions.Children.Add(_largest);
        queryActions.Children.Add(_categoryGroups);
        queryActions.Children.Add(_candidateGroups);
        queryBar.Children.Add(queryActions);
        _folderNavigation.Children.Add(_folderText);
        _folderNavigation.Children.Add(_up);
        var historyRecord = new Expander
        {
            Header = L("Сохранить наблюдение папки", "Save folder observation"),
            IsExpanded = false, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        var historyRecordContent = new StackPanel { Spacing = 3 };
        historyRecordContent.Children.Add(Note(L("Одна числовая точка из уже сохранённого снимка, без обхода диска. Пределы применяются ко всей локальной истории при подтверждённой записи.",
            "One numerical point from the saved snapshot, no new disk scan. Limits apply to all local history on confirmed recording.")));
        historyRecordContent.Children.Add(Note(L("Срок хранения", "Retention period")));
        historyRecordContent.Children.Add(_folderRetentionDays);
        historyRecordContent.Children.Add(Note(L("Предел точек по всем томам и папкам (файл до 2 МиБ)", "Point limit across all volumes and folders (file up to 2 MiB)")));
        historyRecordContent.Children.Add(_folderMaxPoints);
        historyRecordContent.Children.Add(_folderHistoryRecord);
        historyRecord.Content = historyRecordContent;
        _folderNavigation.Children.Add(historyRecord);
        var pages = new WrapPanel { Orientation = Orientation.Horizontal };
        pages.Children.Add(_previous);
        pages.Children.Add(_next);
        var content = new StackPanel { Spacing = 7, Margin = new Thickness(8) };
        content.Children.Add(Note(L(
            "Снимок хранит только имена, относительные пути и логические размеры локально на этом ПК. Один текущий снимок и один явно закреплённый эталон. Без автообновления. Обычный анализ ничего не сохраняет.",
            "The snapshot stores only names, relative paths and logical lengths locally on this PC. One current snapshot and one explicitly pinned baseline. No automatic updates. Normal analysis does not save it.")));
        content.Children.Add(Note(L("Предел нового снимка", "New snapshot limit")));
        content.Children.Add(_preset);
        content.Children.Add(Note(L(
            "Оба режима: до 10 минут обхода, глубина 64; системный вызов может задержать завершение. Текущий снимок и эталон — до 128 МиБ каждый; временные копии также по 128 МиБ.",
            "Both modes: up to 10 minutes of traversal, depth 64; an OS call may delay completion. Current snapshot and baseline are up to 128 MiB each; temporary copies are also up to 128 MiB.")));
        content.Children.Add(actions);
        content.Children.Add(_progress);
        content.Children.Add(_status);
        content.Children.Add(queryBar);
        var historyActions = new WrapPanel { Orientation = Orientation.Horizontal };
        historyActions.Children.Add(_pin);
        historyActions.Children.Add(_compare);
        historyActions.Children.Add(_folderHistoryOpen);
        content.Children.Add(Note(L("История снимков: закрепите текущий эталон, обновите снимок и сравните. Сравнение не сканирует диск и не читает содержимое файлов. Старый эталон хранится до явной замены или очистки.",
            "Snapshot history: pin the current baseline, refresh the snapshot and compare. Comparison neither scans the disk nor reads file contents. The old baseline is retained until explicit replacement or clearing.")));
        content.Children.Add(Note(L("Максимальная давность эталона для сравнения", "Maximum baseline age for comparison")));
        content.Children.Add(_baselineAge);
        content.Children.Add(historyActions);
        content.Children.Add(_folderNavigation);
        content.Children.Add(_range);
        content.Children.Add(pages);
        _scroll = new ScrollViewer
        {
            MaxHeight = 440, Content = _rows,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        content.Children.Add(_scroll);
        Content = new Expander
        {
            Header = L("Локальный файловый индекс", "Local file index"),
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = content
        };
        _build.Click += (_, _) => _ = CreateSnapshotAsync();
        _pin.Click += (_, _) => _ = PinBaselineAsync();
        _compare.Click += (_, _) => _ = CompareBaselineAsync();
        _folderHistoryOpen.Click += (_, _) => _ = ShowFolderHistoryAsync(_browseMode ? _folder : "");
        _folderHistoryRecord.Click += (_, _) => _ = RecordFolderHistoryAsync();
        _folderRetentionDays.SelectionChanged += (_, _) => UpdateControls();
        _folderMaxPoints.SelectionChanged += (_, _) => UpdateControls();
        _baselineAge.SelectionChanged += (_, _) => UpdateControls();
        _clearIndex.Click += (_, _) => _ = ClearSnapshotAsync();
        _find.Click += (_, _) => _ = SearchAsync(0, _query.Text?.Trim() ?? "", CurrentSearchFilter, expected: null);
        _browseRoot.Click += (_, _) => _ = BrowseAsync(0, "", expected: null);
        _candidateGroups.Click += (_, _) => _ = ShowSizeCandidatesAsync();
        _largest.Click += (_, _) => _ = ShowLargestFilesAsync();
        _categoryGroups.Click += (_, _) => _ = ShowCategoriesAsync();
        _up.Click += (_, _) => _ = BrowseAsync(0, ParentFolder(_folder), _descriptor);
        _previous.Click += (_, _) => _ = MovePageAsync(Math.Max(0, _offset - PageSize));
        _next.Click += (_, _) => _ = MovePageAsync(_offset + PageSize);
        _cancel.Click += (_, _) => { _active?.Cancel(); UpdateControls(); };
        _preset.SelectionChanged += (_, _) => UpdateControls();
        _query.TextChanged += (_, _) => UpdateControls();
        _searchFilter.SelectionChanged += (_, _) =>
        {
            // Старые страницы текстового поиска не относятся к новому фильтру.
            // Навигация по папкам и по групповому размеру от фильтра независима.
            if (_descriptor is not null && !_browseMode && !_sameSize.HasValue && !_category.HasValue &&
                CurrentSearchFilter != _lastSearchFilter)
            {
                ResetResults();
                _status.Text = L("Фильтр изменён. Нажмите «Найти в снимке».", "Filter changed. Select Search snapshot.");
            }
            UpdateControls();
        };
        _query.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || !CanSelect) return;
            e.Handled = true;
            _ = SearchAsync(0, _query.Text?.Trim() ?? "", CurrentSearchFilter, expected: null);
        };
        AttachedToVisualTree += (_, _) => { _lifetime.Attach(); UpdateControls(); };
        DetachedFromVisualTree += (_, _) =>
        {
            // До подтверждения закрытие вкладки отменяет запрос. Начатый
            // подтверждённый обход или поиск сохраняет результат в модуле.
            _lifetime.Detach(_awaitingConfirmation ? _active : null);
            UpdateControls();
        };
        UpdateControls();
    }

    /// <summary>Привязка только к точному подтверждённому выбору из инвентаризации, не к букве из произвольного ввода.</summary>
    public void BindSelection(VolumeInventoryEntry? volume, string? mount, bool canOperate)
    {
        bool changed = !string.Equals(_volume?.LogicalId, volume?.LogicalId, StringComparison.OrdinalIgnoreCase) ||
                       !string.Equals(_mount, mount, StringComparison.OrdinalIgnoreCase);
        _volume = volume;
        _mount = mount;
        _canOperate = canOperate;
        if (changed)
        {
            _active?.Cancel();
            ResetResults();
            _status.Text = L("Снимок не открыт. Поиск выполняется только по кнопке.", "Snapshot is not open. Search starts only on request.");
        }
        UpdateControls();
    }

    public void DisposeResources()
    {
        if (!_lifetime.Dispose(_active)) return;
        ResetResults();
        UpdateControls();
    }

    private bool Ready => _lifetime.IsAttached && !_lifetime.IsDisposed && _canOperate && !IsBusy && _admission.CanAnalyze;
    private bool CanSelect => Ready && _volume is not null && _mount is not null &&
        VolumeCapacityHistoryService.TryGetVolumeKey(_volume, out _);

    private VolumeFileIndexSearchFilter? CurrentSearchFilter
    {
        get
        {
            var value = (VolumeFileIndexSearchFilter)_searchFilter.SelectedIndex;
            return Enum.IsDefined(value) ? value : null;
        }
    }

    private static string SearchFilterLabel(VolumeFileIndexSearchFilter filter) => filter switch
    {
        VolumeFileIndexSearchFilter.Files => L("Только файлы", "Files only"),
        VolumeFileIndexSearchFilter.Folders => L("Только папки", "Folders only"),
        VolumeFileIndexSearchFilter.FilesAtLeast100MiB => L("Файлы ≥ 100 МиБ", "Files ≥ 100 MiB"),
        VolumeFileIndexSearchFilter.FilesAtLeast1GiB => L("Файлы ≥ 1 ГиБ", "Files ≥ 1 GiB"),
        VolumeFileIndexSearchFilter.FilesAtLeast10GiB => L("Файлы ≥ 10 ГиБ", "Files ≥ 10 GiB"),
        _ => L("Все записи", "All records")
    };

    private void UpdateControls()
    {
        _preset.IsEnabled = CanSelect;
        _pin.IsEnabled = CanSelect;
        _folderHistoryOpen.IsEnabled = CanSelect;
        _folderRetentionDays.IsEnabled = CanSelect && _browseMode && _descriptor is not null;
        _folderMaxPoints.IsEnabled = _folderRetentionDays.IsEnabled;
        _folderHistoryRecord.IsEnabled = _folderRetentionDays.IsEnabled &&
            _folderRetentionDays.SelectedIndex >= 0 && _folderRetentionDays.SelectedIndex < FolderRetentionChoices.Length &&
            _folderMaxPoints.SelectedIndex >= 0 && _folderMaxPoints.SelectedIndex < FolderPointChoices.Length;
        if (_historyPicker is not null) _historyPicker.IsEnabled = CanSelect;
        _baselineAge.IsEnabled = CanSelect;
        _compare.IsEnabled = CanSelect && _baselineAge.SelectedIndex >= 0 && _baselineAge.SelectedIndex < BaselineAgeDays.Length;
        _build.IsEnabled = CanSelect && VolumeFileIndexLimits.ForPreset((VolumeFileIndexPreset)_preset.SelectedIndex) is not null;
        _searchFilter.IsEnabled = CanSelect;
        _find.IsEnabled = CanSelect && CurrentSearchFilter.HasValue;
        _browseRoot.IsEnabled = CanSelect;
        _candidateGroups.IsEnabled = CanSelect;
        _largest.IsEnabled = CanSelect;
        _categoryGroups.IsEnabled = CanSelect;
        _up.IsEnabled = CanSelect && _browseMode && _descriptor is not null && _folder.Length > 0;
        _query.IsEnabled = CanSelect;
        _clearIndex.IsEnabled = Ready;
        _cancel.IsEnabled = _active is { IsCancellationRequested: false } && _lifetime.IsAttached && !_lifetime.IsDisposed;
        _progress.IsVisible = IsBusy && _lifetime.IsAttached && !_lifetime.IsDisposed;
        bool sameQuery = _descriptor is not null && (_browseMode || _sameSize.HasValue || _category.HasValue || (CurrentSearchFilter == _lastSearchFilter && string.Equals(_lastQuery, _query.Text?.Trim() ?? "", StringComparison.Ordinal)));
        _previous.IsEnabled = CanSelect && sameQuery && _offset > 0;
        _next.IsEnabled = CanSelect && sameQuery && (long)_offset + PageSize < _total;
    }

    private CancellationTokenSource? Begin(bool awaitingConfirmation = false)
    {
        if (!Ready) return null;
        var lease = _admission.TryEnterAnalysis();
        if (lease is null) return null;
        var cts = new CancellationTokenSource();
        _admissionLease = lease;
        _active = cts;
        _awaitingConfirmation = awaitingConfirmation;
        try
        {
            UpdateControls();
            BusyChanged?.Invoke();
            return cts;
        }
        catch
        {
            _active = null;
            _awaitingConfirmation = false;
            _admissionLease = null;
            try { lease.Dispose(); }
            finally { cts.Dispose(); }
            throw;
        }
    }

    private bool CanPublish(CancellationTokenSource cts) => _lifetime.CanPublish(_active, cts);

    private bool AcceptConfirmation(bool yes, CancellationTokenSource cts)
    {
        if (!yes || !_awaitingConfirmation || !_lifetime.CanAcceptConfirmation(_active, cts)) return false;
        _awaitingConfirmation = false;
        return true;
    }

    private void End(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_active, cts))
        {
            if (!_lifetime.IsDisposed && cts.IsCancellationRequested)
                _status.Text = L("Операция отменена. Для проверки снимка снова нажмите поиск.", "Operation cancelled. Search again to check the snapshot.");
            _active = null;
            _awaitingConfirmation = false;
            var lease = _admissionLease;
            _admissionLease = null;
            lease?.Dispose();
        }
        cts.Dispose();
        UpdateControls();
        BusyChanged?.Invoke();
    }

    private void ResetResults()
    {
        _descriptor = null;
        _historyPicker = null;
        _browseMap = null;
        _browseMode = false;
        _sameSize = null;
        _category = null;
        _folder = "";
        _folderNavigation.IsVisible = false;
        _folderText.Text = "";
        _offset = 0;
        _total = 0;
        _rows.Children.Clear();
        _scroll.Offset = default;
        _range.Text = "";
    }

    private async Task CreateSnapshotAsync()
    {
        if (!CanSelect || _volume is not { } volume || _mount is not { } mount ||
            VolumeFileIndexLimits.ForPreset((VolumeFileIndexPreset)_preset.SelectedIndex) is not { } limits) return;
        // Фиксируем пределы до диалога, чтобы исполнение соответствовало подтверждению.
        if (Begin(awaitingConfirmation: true) is not { } cts) return;
        try
        {
            bool yes = await _dialogs.ConfirmAsync(L("Сохранить локальный снимок", "Save local snapshot"),
                L($"Предел нового снимка: {limits.MaxRecords:N0} записей, {limits.MaxBytes / (1024 * 1024):N0} МиБ. Имена и относительные пути выбранного тома будут записаны локально. Новый готовый снимок заменит предыдущий, даже если он от другого тома. Файлы пользователя не удаляются. Продолжить?",
                  $"New snapshot limit: {limits.MaxRecords:N0} records, {limits.MaxBytes / (1024 * 1024):N0} MiB. Names and relative paths from the selected volume will be saved locally. A new finished snapshot replaces the previous one, even for another volume. User files are not deleted. Continue?"),
                L("Создать снимок", "Create snapshot"), L("Отмена", "Cancel"), false, cts.Token);
            if (!AcceptConfirmation(yes, cts)) return;
            ResetResults();
            _status.Text = L("Идёт ограниченный обход и запись снимка…", "Scanning within limits and writing the snapshot…");
            var result = await _save(volume, mount, limits, cts.Token);
            if (!CanPublish(cts)) return;
            _status.Text = result.Snapshot is { } snapshot ?
                StatusText(result.Status) + " · " + Describe(snapshot) : StatusText(result.Status);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    private async Task SearchAsync(int offset, string query, VolumeFileIndexSearchFilter? filter, VolumeFileIndexDescriptor? expected)
    {
        if (!CanSelect || filter is not { } selectedFilter || _volume is not { } volume || _mount is not { } mount) return;
        if (Begin() is not { } cts) return;
        try
        {
            ResetResults();
            _status.Text = L("Проверка сохранённого снимка и поиск…", "Validating and searching saved snapshot…");
            var result = await _search(volume, mount, query, selectedFilter, offset, PageSize, cts.Token);
            if (!CanPublish(cts)) return;
            _status.Text = StatusText(result.Status);
            if (result.Snapshot is not { } snapshot || result.Offset != offset) return;
            if (expected is not null && expected != snapshot)
            {
                _status.Text = L("Снимок изменился. Запустите поиск заново.", "The snapshot changed. Run a new search.");
                return;
            }
            _descriptor = snapshot;
            _lastQuery = query;
            _lastSearchFilter = selectedFilter;
            _offset = offset;
            _total = result.TotalMatches;
            _status.Text += " · " + Describe(snapshot);
            long start = result.Matches.Count == 0 ? 0 : (long)offset + 1;
            long end = result.Matches.Count == 0 ? 0 : (long)offset + result.Matches.Count;
            _range.Text = SearchFilterLabel(selectedFilter) + " · " + L($"Совпадения {start:N0}–{end:N0} из {_total:N0}", $"Matches {start:N0}–{end:N0} of {_total:N0}") + L(" · логические размеры", " · logical sizes");
            foreach (var item in result.Matches) AddIndexRow(item, snapshot);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    private Task MovePageAsync(int offset) =>
        _category is VolumeFileClass category && _descriptor is { } categorySnapshot
            ? ReadCategoryAsync(offset, category, categorySnapshot)
            : _sameSize is long length && _descriptor is { } snapshot
                ? ReadSameSizeAsync(offset, length, snapshot)
                : _browseMode
                    ? BrowseAsync(offset, _folder, _descriptor)
                    : SearchAsync(offset, _lastQuery, _lastSearchFilter, _descriptor);

    private async Task ShowCategoriesAsync()
    {
        if (!CanSelect || _volume is not { } volume || _mount is not { } mount) return;
        if (Begin() is not { } cts) return;
        try
        {
            ResetResults();
            _status.Text = L("Проверка снимка и подсчёт категорий…", "Validating snapshot and counting categories…");
            var result = await _categories(volume, mount, cts.Token);
            if (!CanPublish(cts)) return;
            _status.Text = StatusText(result.Status);
            if (result.Snapshot is not { } snapshot) return;
            _status.Text += " · " + Describe(snapshot);
            _range.Text = L(
                $"Все наблюдаемые файловые записи: {result.Categories.Sum(c => c.ObservedFiles):N0}. Один файл-путь — одна категория по имени/пути. Логические размеры; не физические байты и не рекомендации удалить.",
                $"All observed file records: {result.Categories.Sum(c => c.ObservedFiles):N0}. One file path record per category by name/path. Logical sizes; not physical allocation or deletion advice.");
            if (!snapshot.Complete)
                _range.Text += "\n" + L("Неполный снимок: другие файлы могли быть пропущены.", "Partial snapshot: other files may have been missed.");
            _rows.Children.Add(VolumeIndexReviewAdviceView.Create(result, category => _ = ReadCategoryAsync(0, category, snapshot)));
            foreach (var category in result.Categories)
            {
                string bytes = category.KnownLogicalFiles == 0 ? "—" :
                    (category.LogicalSizeOverflow ? "≥ " : "") + $"{category.LogicalBytesByName:N0} {L("Б", "B")}";
                var open = new Button
                {
                    Content = Note(VolumeAnalysisView.CategoryName(category.Class) + " · " +
                        L($"{category.ObservedFiles:N0} записей · {bytes}", $"{category.ObservedFiles:N0} records · {bytes}")),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(6)
                };
                open.Classes.Add("secondary-btn");
                open.Click += (_, _) => _ = ReadCategoryAsync(0, category.Class, snapshot);
                _rows.Children.Add(open);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    private async Task ReadCategoryAsync(int offset, VolumeFileClass category, VolumeFileIndexDescriptor expected)
    {
        if (!CanSelect || _volume is not { } volume || _mount is not { } mount) return;
        if (Begin() is not { } cts) return;
        try
        {
            ResetResults();
            _status.Text = L("Проверка снимка и файлов категории…", "Validating snapshot and category records…");
            var result = await _categoryPage(volume, mount, category, offset, PageSize, cts.Token);
            if (!CanPublish(cts)) return;
            _status.Text = StatusText(result.Status);
            if (result.Snapshot is not { } snapshot || result.Offset != offset) return;
            if (expected != snapshot)
            {
                _status.Text = L("Снимок изменился. Откройте категории заново.", "The snapshot changed. Open the categories again.");
                return;
            }
            _descriptor = snapshot;
            _category = category;
            _offset = offset;
            _total = result.TotalMatches;
            _status.Text += " · " + Describe(snapshot);
            long start = result.Matches.Count == 0 ? 0 : (long)offset + 1;
            long end = result.Matches.Count == 0 ? 0 : (long)offset + result.Matches.Count;
            _range.Text = VolumeAnalysisView.CategoryName(category) + " · " +
                L($"Записи {start:N0}–{end:N0} из {_total:N0} · логические размеры", $"Records {start:N0}–{end:N0} of {_total:N0} · logical sizes") +
                (snapshot.Complete ? "" : L(" · неполный снимок", " · partial snapshot"));
            foreach (var item in result.Matches) AddIndexRow(item, snapshot);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    private async Task ShowLargestFilesAsync()
    {
        if (!CanSelect || _volume is not { } volume || _mount is not { } mount) return;
        if (Begin() is not { } cts) return;
        try
        {
            ResetResults();
            _status.Text = L("Проверка снимка и поиск крупнейших файлов…", "Validating snapshot and finding largest files…");
            var result = await _largestFiles(volume, mount, cts.Token);
            if (!CanPublish(cts)) return;
            _status.Text = StatusText(result.Status);
            if (result.Snapshot is not { } snapshot) return;
            _status.Text += " · " + Describe(snapshot);
            _range.Text = L(
                $"Крупнейшие файлы во всём сохранённом снимке (без текстового фильтра): {result.Files.Count:N0} из {result.ObservedFileRecords:N0} записей. По логической длине, не по физически занятому месту.",
                $"Largest files across the saved snapshot (without text filter): {result.Files.Count:N0} of {result.ObservedFileRecords:N0} records. By logical length, not physical allocation.");
            if (!snapshot.Complete)
                _range.Text += "\n" + L("Неполный снимок: другие файлы могли быть пропущены.", "Partial snapshot: other files may have been missed.");
            // Не устанавливаем _descriptor для пагинации: это отдельный
            // ограниченный список, а не страница текстового поиска.
            foreach (var item in result.Files) AddIndexRow(item, snapshot);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    private async Task ShowSizeCandidatesAsync()
    {
        if (!CanSelect || _volume is not { } volume || _mount is not { } mount) return;
        if (Begin() is not { } cts) return;
        try
        {
            ResetResults();
            _status.Text = L("Проверка снимка и группировка размеров…", "Validating snapshot and grouping sizes…");
            var result = await _sizeCandidates(volume, mount, cts.Token);
            if (!CanPublish(cts)) return;
            _status.Text = StatusText(result.Status);
            if (result.Snapshot is not { } snapshot) return;
            _status.Text += " · " + Describe(snapshot);
            _range.Text = L(
                $"Кандидаты: только одинаковая ненулевая длина. Содержимое не сравнивалось. Показано {result.Groups.Count:N0} из {result.CandidateGroupsInTrackedSizes:N0} групп в {result.TrackedDistinctSizes:N0} рассмотренных размерах.",
                $"Candidates: equal nonzero length only. Contents were not compared. Showing {result.Groups.Count:N0} of {result.CandidateGroupsInTrackedSizes:N0} groups among {result.TrackedDistinctSizes:N0} considered sizes.");
            if (result.DistinctSizeLimitReached)
                _range.Text += "\n" + L(
                    "Рассмотрены только 4096 наибольших различных размеров. Остальные группы неизвестны.",
                    "Only the 4,096 largest distinct sizes were considered. Other groups are unknown.");
            if (!snapshot.Complete)
                _range.Text += "\n" + L("Неполный снимок: отсутствие группы ничего не доказывает.", "Partial snapshot: an absent group proves nothing.");
            foreach (var group in result.Groups)
            {
                var open = new Button
                {
                    Content = Note(L($"{group.LogicalBytes:N0} Б · {group.RecordCount:N0} записей путей одинакового размера",
                        $"{group.LogicalBytes:N0} B · {group.RecordCount:N0} same-size path records")),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(6)
                };
                open.Classes.Add("secondary-btn");
                open.Click += (_, _) => _ = ReadSameSizeAsync(0, group.LogicalBytes, snapshot);
                _rows.Children.Add(open);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    private async Task ReadSameSizeAsync(int offset, long length, VolumeFileIndexDescriptor expected)
    {
        if (!CanSelect || _volume is not { } volume || _mount is not { } mount) return;
        if (Begin() is not { } cts) return;
        try
        {
            ResetResults();
            _status.Text = L("Проверка снимка и записей размера…", "Validating snapshot and same-size records…");
            var result = await _sameSizePage(volume, mount, length, offset, PageSize, cts.Token);
            if (!CanPublish(cts)) return;
            _status.Text = StatusText(result.Status);
            if (result.Snapshot is not { } snapshot || result.Offset != offset) return;
            // Точное совпадение проверенного checksum входит в дескриптор снимка.
            if (expected != snapshot)
            {
                _status.Text = L("Снимок изменился. Откройте группы заново.", "The snapshot changed. Open the candidate groups again.");
                return;
            }
            _descriptor = snapshot;
            _sameSize = length;
            _offset = offset;
            _total = result.TotalMatches;
            _status.Text += " · " + Describe(snapshot);
            long start = result.Matches.Count == 0 ? 0 : (long)offset + 1;
            long end = result.Matches.Count == 0 ? 0 : (long)offset + result.Matches.Count;
            _range.Text = L(
                $"Размер {length:N0} Б · записи {start:N0}–{end:N0} из {_total:N0}. Это не подтверждённые дубликаты.",
                $"Size {length:N0} B · records {start:N0}–{end:N0} of {_total:N0}. These are not confirmed duplicates.");
            foreach (var item in result.Matches) AddIndexRow(item, snapshot);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    // Канонический путь снимка использует "/". Не преобразуем его в путь ОС
    // и никогда не открываем такой файл или папку на реальном накопителе.
    internal static string ParentFolder(string canonicalFolder)
    {
        int slash = canonicalFolder.LastIndexOf('/');
        return slash < 0 ? "" : canonicalFolder[..slash];
    }

    private async Task BrowseAsync(int offset, string folder, VolumeFileIndexDescriptor? expected)
    {
        if (!CanSelect || _volume is not { } volume || _mount is not { } mount) return;
        if (Begin() is not { } cts) return;
        try
        {
            ResetResults();
            _status.Text = L("Проверка снимка и папки…", "Validating snapshot and folder…");
            var result = await _browse(volume, mount, folder, offset, PageSize, cts.Token);
            if (!CanPublish(cts)) return;
            _status.Text = StatusText(result.Status);
            if (result.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial) ||
                result.Snapshot is not { } snapshot || result.Offset != offset || result.CanonicalFolderPath is not { } actualFolder)
            {
                if (result.Snapshot is { } known)
                    _status.Text += " · " + Describe(known) + (known.Complete ? "" : L(" · неполный снимок", " · partial snapshot"));
                return;
            }
            if (expected is not null && expected != snapshot)
            {
                _status.Text = L("Снимок изменился. Откройте папки снимка заново.", "The snapshot changed. Open the snapshot browser again.");
                return;
            }
            _descriptor = snapshot;
            _browseMode = true;
            _folder = actualFolder;
            _offset = offset;
            _total = result.TotalMatches;
            _folderNavigation.IsVisible = true;
            _folderText.Text = L("Снимок / ", "Snapshot / ") + (_folder.Length == 0 ? L("корень", "root") : _folder);
            _status.Text += " · " + Describe(snapshot);
            long start = result.Entries.Count == 0 ? 0 : (long)offset + 1;
            long end = result.Entries.Count == 0 ? 0 : (long)offset + result.Entries.Count;
            string bytes = result.DirectObservedLogicalBytes is long logical ? $"{logical:N0} {L("Б", "B")}" : "—";
            string fileCount = result.DirectObservedFiles?.ToString("N0") ?? "—";
            string folderCount = result.DirectObservedDirectories?.ToString("N0") ?? "—";
            _range.Text = L($"Записи {start:N0}–{end:N0} из {_total:N0} · файлы: {fileCount}, папки: {folderCount} · непосредственно наблюдаемые файлы: {bytes} (не размер поддерева)",
                $"Entries {start:N0}–{end:N0} of {_total:N0} · files: {fileCount}, folders: {folderCount} · directly observed files: {bytes} (not subtree size)");
            string recursiveBytes = result.RecursiveObservedLogicalBytes is long subtreeLogical ?
                $"{subtreeLogical:N0} {L("Б", "B")}" : "—";
            string recursiveFiles = result.RecursiveObservedFiles?.ToString("N0") ?? "—";
            string recursiveFolders = result.RecursiveObservedDirectories?.ToString("N0") ?? "—";
            _range.Text += "\n" + L(
                $"Все наблюдаемые потомки в снимке: файловых записей {recursiveFiles}, записей папок {recursiveFolders} · логически {recursiveBytes} (по путям, не физический объём)",
                $"All observed descendants in snapshot: {recursiveFiles} file records, {recursiveFolders} folder records · {recursiveBytes} logical (by path, not physical allocation)") +
                (snapshot.Complete ? "" : L(" · неполные данные", " · partial data"));
            var navigation = VolumeFileIndexNavigation.Project(result);
            if (navigation is not null) AddNavigationTree(navigation, result, snapshot);
            if (result.Entries.Any(item => item.Kind == VolumeTraversalEntryKind.Directory))
            {
                var map = new FolderTreemapView();
                // Карта не должна предлагать неоднозначную папку, недоступную в дереве и таблице.
                map.SetBrowsePage(result with { ChildFolders = result.ChildFolders.Where(child =>
                    navigation?.Children.Any(node => node.IsNavigable && node.RelativePath == child.RelativePath) == true).ToArray() });
                _browseMap = map;
                map.SelectionChanged += path =>
                {
                    if (path is not null && ReferenceEquals(_browseMap, map) &&
                        navigation?.Children.Any(node => node.IsNavigable && node.RelativePath == path) == true)
                        OpenSnapshotFolder(path, snapshot, actualFolder);
                };
                _rows.Children.Add(map);
            }
            AddBrowseTable(result, navigation, snapshot);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    // Все три представления используют одну проверенную страницу и тот же checksum.
    // Компоненты пути проверяются сервисом при переходе; не разрешаем пути на томе.
    private void OpenSnapshotFolder(string path, VolumeFileIndexDescriptor snapshot, string activeFolder)
    {
        if (CanSelect && _browseMode && _descriptor == snapshot &&
            string.Equals(_folder, activeFolder, StringComparison.Ordinal))
            _ = BrowseAsync(0, path, snapshot);
    }

    private void AddNavigationTree(VolumeFileIndexNavigation navigation,
        VolumeFileIndexBrowseResult page, VolumeFileIndexDescriptor snapshot)
    {
        var tree = new StackPanel { Spacing = 2 };
        string current = page.CanonicalFolderPath!;
        tree.Children.Add(Note(L("Ветка пути и наблюдаемые папки этой страницы. Родители проверяются при открытии.",
            "Path branch and observed folders on this page. Ancestors are checked on open.")));
        void AddNode(VolumeFileIndexNavigationNode node, int depth, bool isBranch)
        {
            string label = node.Label.Length == 0 ? L("Корень снимка", "Snapshot root") : node.Label;
            var button = new Button
            {
                Content = new TextBlock
                {
                    Text = (node.IsCurrent ? "● " : isBranch ? "▾ " : "▸ ") + label,
                    FontWeight = node.IsCurrent ? FontWeight.SemiBold : FontWeight.Normal,
                    TextWrapping = TextWrapping.Wrap
                },
                Margin = new Thickness(Math.Min(depth, 5) * 12, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(5), IsEnabled = node.IsNavigable
            };
            button.Classes.Add("secondary-btn");
            if (!node.IsCurrent && !node.IsNavigable)
                ToolTip.SetTip(button, L("Неоднозначная папка. Переход недоступен.", "Ambiguous folder. Navigation unavailable."));
            else ToolTip.SetTip(button, node.RelativePath.Length == 0 ? label : node.RelativePath);
            button.Click += (_, _) => OpenSnapshotFolder(node.RelativePath, snapshot, current);
            tree.Children.Add(button);
        }
        for (int i = 0; i < navigation.Branch.Count; i++)
            AddNode(navigation.Branch[i], i, true);
        foreach (var child in navigation.Children)
            AddNode(child, navigation.Branch.Count, false);
        if (navigation.Children.Count == 0)
            tree.Children.Add(Note(L("На этой странице нет наблюдаемых дочерних папок.", "No observed child folders on this page.")));
        _rows.Children.Add(new Expander
        {
            Header = L("Дерево папок · текущая ветка", "Folder tree · current branch"),
            IsExpanded = false, Content = tree,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        });
    }

    private void AddBrowseTable(VolumeFileIndexBrowseResult page, VolumeFileIndexNavigation? navigation,
        VolumeFileIndexDescriptor snapshot)
    {
        string current = page.CanonicalFolderPath!;
        var children = page.ChildFolders.ToLookup(child => child.RelativePath, StringComparer.Ordinal);
        var navigable = navigation?.Children.Where(child => child.IsNavigable)
            .Select(child => child.RelativePath).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        var table = new StackPanel { Spacing = 3 };
        Grid MakeRow(Control left, Control right)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            grid.Children.Add(left);
            Grid.SetColumn(right, 1);
            grid.Children.Add(right);
            return grid;
        }
        table.Children.Add(MakeRow(Note(L("Имя / тип", "Name / kind")), Note(L("Логический размер", "Logical length"))));
        foreach (var entry in page.Entries)
        {
            string name = entry.RelativePath[(entry.RelativePath.LastIndexOf('/') + 1)..];
            bool folder = entry.Kind == VolumeTraversalEntryKind.Directory;
            VolumeFileIndexChildFolderSummary[] summary = folder ? children[entry.RelativePath].ToArray() : [];
            long? bytes = folder ? summary.Length == 1 && !summary[0].Ambiguous ? summary[0].LogicalBytesByName : null : entry.LogicalBytes;
            var entryLabel = new StackPanel { Spacing = 2 };
            entryLabel.Children.Add(new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
            if (folder)
            {
                entryLabel.Children.Add(Note(navigable.Contains(entry.RelativePath)
                    ? L("Папка", "Folder")
                    : L("Папка · переход недоступен", "Folder · navigation unavailable")));
                if (summary.Length == 1 && !summary[0].Ambiguous)
                {
                    var child = summary[0];
                    string files = child.ObservedFiles?.ToString("N0") ?? "—";
                    string folders = child.ObservedDirectories?.ToString("N0") ?? "—";
                    entryLabel.Children.Add(Note(L($"Наблюдаемые потомки: {files} файлов, {folders} папок",
                        $"Observed descendants: {files} file records, {folders} folder records") +
                        (snapshot.Complete ? "" : L(" · неполные данные", " · partial data"))));
                }
            }
            else entryLabel.Children.Add(Note(L("Наблюдаемая файловая запись", "Observed file record")));
            var right = Note(bytes is long value ? $"{value:N0} {L("Б", "B")}" : "—");
            right.VerticalAlignment = VerticalAlignment.Center;
            var row = MakeRow(entryLabel, right);
            if (folder && navigable.Contains(entry.RelativePath))
            {
                var open = new Button
                {
                    Content = row, Padding = new Thickness(5),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                open.Classes.Add("secondary-btn");
                open.Click += (_, _) => OpenSnapshotFolder(entry.RelativePath, snapshot, current);
                table.Children.Add(open);
            }
            else table.Children.Add(new Border { Child = row, Padding = new Thickness(5) });
        }
        _rows.Children.Add(table);
    }

    private void AddIndexRow(VolumeFileIndexEntry item, VolumeFileIndexDescriptor snapshot,
        VolumeFileIndexChildFolderSummary? childSummary = null)
    {
        var row = new StackPanel { Spacing = 2 };
        string label = _browseMode ? item.RelativePath[(item.RelativePath.LastIndexOf('/') + 1)..] : item.RelativePath;
        row.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
        if (item.Kind == VolumeTraversalEntryKind.Directory)
        {
            row.Children.Add(Note(L("Папка в снимке · открыть список", "Folder in snapshot · browse")));
            if (childSummary is { } child)
            {
                string childBytes = child.LogicalBytesByName is long logical ? $"{logical:N0} {L("Б", "B")}" : "—";
                string files = child.ObservedFiles?.ToString("N0") ?? "—";
                string folders = child.ObservedDirectories?.ToString("N0") ?? "—";
                row.Children.Add(Note(child.Ambiguous
                    ? L("Неоднозначное имя папки · итоги неизвестны", "Ambiguous folder name · totals unknown")
                    : L($"Наблюдаемые потомки: {files} файловых записей, {folders} записей папок · логически {childBytes}",
                        $"Observed descendants: {files} file records, {folders} folder records · {childBytes} logical") +
                      (snapshot.Complete ? "" : L(" · неполные данные", " · partial data"))));
            }
            var open = new Button
            {
                Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6)
            };
            open.Classes.Add("secondary-btn");
            open.IsEnabled = childSummary?.Ambiguous != true;
            open.Click += (_, _) => _ = BrowseAsync(0, item.RelativePath, snapshot);
            _rows.Children.Add(open);
            return;
        }
        row.Children.Add(Note(item.LogicalBytes is long bytes ? $"{bytes:N0} {L("Б логически", "logical B")}" : L("Размер неизвестен", "Size unknown")));
        _rows.Children.Add(new Border { Child = row, Padding = new Thickness(6), CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(Color.FromArgb(22, 120, 140, 180)) });
    }

    private async Task PinBaselineAsync()
    {
        if (!CanSelect || _volume is not { } volume || _mount is not { } mount) return;
        if (Begin(awaitingConfirmation: true) is not { } cts) return;
        try
        {
            bool yes = await _dialogs.ConfirmAsync(L("Закрепить текущий снимок", "Pin current snapshot"),
                L("Относительные пути и логические размеры текущего снимка будут сохранены в одном локальном эталоне (до 128 МиБ). Предыдущий эталон будет заменён, даже если он от другого тома. Файлы пользователя не читаются и не удаляются.",
                  "Relative paths and logical lengths from the current snapshot will be retained in one local baseline (up to 128 MiB). Any previous baseline will be replaced, even if it is from another volume. User files are neither read nor deleted."),
                L("Закрепить", "Pin"), L("Отмена", "Cancel"), false, cts.Token);
            if (!AcceptConfirmation(yes, cts)) return;
            ResetResults();
            _status.Text = L("Проверка и сохранение эталона…", "Validating and saving baseline…");
            var result = await _pinBaseline(volume, mount, cts.Token);
            if (!CanPublish(cts)) return;
            _status.Text = result.Snapshot is { } snapshot
                ? L("Эталон закреплён · ", "Baseline pinned · ") + Describe(snapshot)
                : StatusText(result.Status);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    private async Task CompareBaselineAsync()
    {
        if (!CanSelect || _volume is not { } volume || _mount is not { } mount ||
            _baselineAge.SelectedIndex < 0 || _baselineAge.SelectedIndex >= BaselineAgeDays.Length) return;
        int age = BaselineAgeDays[_baselineAge.SelectedIndex];
        if (Begin() is not { } cts) return;
        try
        {
            ResetResults();
            _status.Text = L("Проверка двух сохранённых снимков…", "Validating both saved snapshots…");
            var result = await _compareBaseline(volume, mount, age, cts.Token);
            if (!CanPublish(cts)) return;
            _status.Text = result.Status switch
            {
                VolumeFileIndexStatus.Empty => L("Нужны текущий снимок и закреплённый эталон.", "A current snapshot and pinned baseline are required."),
                VolumeFileIndexStatus.SnapshotChanged => L("Срок сравнения истёк или порядок дат снимков не подтверждён.", "Comparison age exceeded or snapshot dates could not be ordered."),
                VolumeFileIndexStatus.LimitReached => L("Достигнут предел памяти сравнения (250 тыс. записей на снимок, 16 млн символов путей суммарно). Снимки сохранены без изменений.", "Comparison memory limit reached (250,000 records per snapshot, 16 million path characters in total). Saved snapshots are unchanged."),
                _ => StatusText(result.Status)
            };
            if (result.Baseline is not { } baseline || result.Current is not { } current) return;
            _status.Text = L("Сопоставлены сохранённые снимки одного тома.", "Compared saved snapshots of the same volume.");
            _rows.Children.Add(Note(L($"Эталон: {Describe(baseline)}\nТекущий: {Describe(current)}",
                $"Baseline: {Describe(baseline)}\nCurrent: {Describe(current)}")));
            _rows.Children.Add(Note(result.CompleteCoverage
                ? L("Оба обхода отметили полное покрытие. Это сравнение записей пути, типа и логической длины, не содержимого файлов или идентичности объектов.", "Both traversals reported complete coverage. This compares path, kind and logical length, not file contents or object identity.")
                : L("Неполное покрытие: отсутствие пути в одном снимке не подтверждает создание или удаление. Разность размеров папок отражает только наблюдаемые записи.", "Partial coverage: a missing path in one snapshot does not confirm creation or deletion. Folder size differences reflect observed records only.")));
            _rows.Children.Add(Note(L($"Только в эталоне: {result.OnlyBefore:N0} · только в текущем: {result.OnlyAfter:N0} · изменился тип/размер: {result.Changed:N0}",
                $"Baseline only: {result.OnlyBefore:N0} · current only: {result.OnlyAfter:N0} · kind/length changed: {result.Changed:N0}")));
            _rows.Children.Add(Note(L("Разница наблюдаемых логических сумм верхних папок (до 100 крупнейших изменений)", "Difference in observed logical totals of top-level folders (up to 100 largest changes)")));
            foreach (var row in result.FolderChanges ?? [])
                _rows.Children.Add(Note($"{row.Folder} · {row.BeforeLogicalBytes:N0} → {row.AfterLogicalBytes:N0} · {row.Delta:+#,0;-#,0;0} {L("Б логически", "logical B")}"));
            _rows.Children.Add(Note(L("Примеры изменившихся записей (до 100 каждого вида, в порядке обхода)", "Examples of changed records (up to 100 per kind, in traversal order)")));
            foreach (var row in result.Changes ?? [])
            {
                string kind = row.Change switch
                {
                    VolumeFileIndexChangeKind.OnlyBefore => L("Только в эталоне", "Baseline only"),
                    VolumeFileIndexChangeKind.OnlyAfter => L("Только в текущем", "Current only"),
                    _ => L("Размер/тип изменился", "Length/kind changed")
                };
                string EntryLabel(VolumeFileIndexEntry? entry) => entry == null ? "—" :
                    entry.Kind == VolumeTraversalEntryKind.Directory ? L("папка", "folder") : $"{entry.LogicalBytes:N0} {L("Б", "B")}";
                _rows.Children.Add(Note($"{kind} · {row.RelativePath} · {EntryLabel(row.Before)} → {EntryLabel(row.After)}"));
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    private async Task ShowFolderHistoryAsync(string folder)
    {
        if (!CanSelect || _volume is not { } volume || _mount is not { } mount ||
            !VolumeCapacityHistoryService.TryGetVolumeKey(volume, out var key)) return;
        if (Begin() is not { } cts) return;
        try
        {
            ResetResults();
            _status.Text = L("Чтение сохранённых наблюдений…", "Reading saved observations…");
            var result = await _readFolderHistory(volume, mount, folder, cts.Token);
            if (!CanPublish(cts)) return;
            RenderFolderHistory(result, key, folder, false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    private async Task RecordFolderHistoryAsync()
    {
        if (!CanSelect || !_browseMode || _descriptor is not { } snapshot ||
            _volume is not { } volume || _mount is not { } mount ||
            !VolumeCapacityHistoryService.TryGetVolumeKey(volume, out var key) ||
            _folderRetentionDays.SelectedIndex < 0 || _folderRetentionDays.SelectedIndex >= FolderRetentionChoices.Length ||
            _folderMaxPoints.SelectedIndex < 0 || _folderMaxPoints.SelectedIndex >= FolderPointChoices.Length) return;
        string folder = _folder;
        var settings = new VolumeFolderHistorySettings(FolderRetentionChoices[_folderRetentionDays.SelectedIndex],
            FolderPointChoices[_folderMaxPoints.SelectedIndex]);
        if (Begin(awaitingConfirmation: true) is not { } cts) return;
        try
        {
            bool yes = await _dialogs.ConfirmAsync(L("Записать локальное наблюдение папки", "Record local folder observation"),
                L($"Сохраняются относительный путь папки, дата снимка, числовые итоги и неполнота. Срок {settings.RetentionDays} дней, до {settings.MaximumPoints} точек и 2 МиБ для всей истории; старые точки за этими пределами удалятся при успешной записи. Снимки и пользовательские файлы не удаляются. Нового обхода нет.",
                  $"Retains relative folder path, snapshot date, numeric totals and coverage. {settings.RetentionDays} days, up to {settings.MaximumPoints} points and 2 MiB for all history; old points beyond these limits are removed on successful recording. Snapshots and user files are not deleted. No new scan."),
                L("Записать точку", "Record observation"), L("Отмена", "Cancel"), false, cts.Token);
            if (!AcceptConfirmation(yes, cts)) return;
            ResetResults();
            _status.Text = L("Проверка снимка и локальная запись наблюдения…", "Validating snapshot and recording observation locally…");
            var result = await _recordFolderHistory(volume, mount, folder, snapshot, settings, cts.Token);
            if (!CanPublish(cts)) return;
            RenderFolderHistory(result, key, folder, true);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    private void RenderFolderHistory(VolumeFolderHistoryResult result, string volumeKey, string folder, bool record)
    {
        _status.Text = result.Status switch
        {
            VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial =>
                record ? (result.Recorded ? L("Наблюдение записано локально.", "Observation recorded locally.")
                    : L("Точка уже сохранена. Пределы хранения применены.", "Observation already saved. Retention applied."))
                    : L("Показана локальная история.", "Showing local history."),
            VolumeFileIndexStatus.Empty => L("Сохранённых наблюдений нет.", "No stored observations."),
            VolumeFileIndexStatus.SnapshotChanged =>
                L("Снимок изменился, устарел или нарушен порядок дат. Старые наблюдения не заменены.",
                    "Snapshot changed, expired or timestamps are out of order. Previous observations were not replaced."),
            _ => StatusText(result.Status)
        };
        if (result.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial or VolumeFileIndexStatus.Empty))
            return;
        if (result.Settings is { } settings)
        {
            _folderRetentionDays.SelectedIndex = Array.IndexOf(FolderRetentionChoices, settings.RetentionDays);
            _folderMaxPoints.SelectedIndex = Array.IndexOf(FolderPointChoices, settings.MaximumPoints);
        }
        // Можно открыть сохранённую папку, которой уже нет в текущем снимке.
        var choices = (result.AvailableFolders ?? []).Append(folder).Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal).Select(path => new HistoryFolderChoice(path,
                path.Length == 0 ? L("Корень тома", "Volume root") : path)).ToArray();
        var picker = new ComboBox
        {
            ItemsSource = choices, SelectedIndex = Array.FindIndex(choices, choice => choice.Path == folder),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Avalonia.Automation.AutomationProperties.SetName(picker, L("Сохранённые папки", "Saved folders"));
        _historyPicker = picker;
        picker.SelectionChanged += (_, _) =>
        {
            if (ReferenceEquals(_historyPicker, picker) && CanSelect &&
                picker.SelectedItem is HistoryFolderChoice choice && choice.Path != folder)
                _ = ShowFolderHistoryAsync(choice.Path);
        };
        _rows.Children.Add(Note(L("Сохранённые папки выбранного тома", "Saved folders on selected volume")));
        _rows.Children.Add(picker);
        _rows.Children.Add(VolumeFolderHistoryView.Create(result, volumeKey, folder));
    }

    private async Task ClearSnapshotAsync()
    {
        if (!Ready) return;
        if (Begin(awaitingConfirmation: true) is not { } cts) return;
        try
        {
            bool yes = await _dialogs.ConfirmAsync(L("Удалить локальный снимок", "Clear local snapshot"),
                L("Будут удалены только сохранённый индекс DiskPulse, закреплённый эталон, история папок и их временные файлы, не файлы на томах. Это нельзя отменить.",
                  "Only the DiskPulse saved index, pinned baseline, folder history and their temporary files will be removed, not files on volumes. This cannot be undone."),
                L("Удалить снимок", "Clear snapshot"), L("Отмена", "Cancel"), true, cts.Token);
            if (!AcceptConfirmation(yes, cts)) return;
            ResetResults();
            var message = await _clear(cts.Token);
            if (CanPublish(cts)) _status.Text = message;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (CanPublish(cts)) _status.Text = StatusText(VolumeFileIndexStatus.Unavailable); }
        finally { End(cts); }
    }

    private static string Describe(VolumeFileIndexDescriptor snapshot) =>
        L($"{snapshot.Records:N0} записей · {snapshot.SavedAtUtc.ToLocalTime():g}", $"{snapshot.Records:N0} entries · {snapshot.SavedAtUtc.ToLocalTime():g}") +
        (snapshot.SkippedExcludedDirectories is long skipped && skipped > 0
            ? L($" · исключено служебных папок: {skipped:N0}", $" · skipped internal folders: {skipped:N0}") : "") +
        (snapshot.EndReason switch
        {
            VolumeTraversalEndReason.EntryLimit => L(" · лимит записей обхода", " · traversal entry limit"),
            VolumeTraversalEndReason.TimeLimit => L(" · лимит времени", " · time limit"),
            _ => ""
        });

    private static string StatusText(VolumeFileIndexStatus status) => status switch
    {
        VolumeFileIndexStatus.SavedComplete => L("Снимок сохранён.", "Snapshot saved."),
        VolumeFileIndexStatus.SavedPartial => L("Сохранён неполный снимок. Некоторые пути не были охвачены.", "Partial snapshot saved. Some paths were not covered."),
        VolumeFileIndexStatus.AvailableComplete => L("Сохранённый снимок доступен.", "Saved snapshot available."),
        VolumeFileIndexStatus.AvailablePartial => L("Доступен неполный снимок.", "Partial snapshot available."),
        VolumeFileIndexStatus.Empty => L("Сохранённого снимка нет.", "No saved snapshot."),
        VolumeFileIndexStatus.IdentityUnavailable => L("Не удалось подтвердить точный том.", "Exact volume could not be verified."),
        VolumeFileIndexStatus.VolumeMismatch => L("Снимок относится к другому тому или том изменился.", "Snapshot belongs to another volume or volume changed."),
        VolumeFileIndexStatus.LimitReached => L("Лимит хранения достигнут. Старый снимок не заменён.", "Storage limit reached. Previous snapshot retained."),
        VolumeFileIndexStatus.Cancelled => L("Операция отменена.", "Operation cancelled."),
        VolumeFileIndexStatus.Busy => L("Индекс или анализ выполняется в другом экземпляре.", "Index or analysis is busy in another instance."),
        VolumeFileIndexStatus.RecoveryRequired => L("Найден незавершённый или неизвестный файл снимка. Очистка удаляет только распознанные файлы индекса.", "An unfinished or unknown snapshot file exists. Clearing only removes recognized index files."),
        VolumeFileIndexStatus.FolderNotObserved => L("Эта папка не наблюдалась в сохранённом снимке.", "This folder was not observed in the saved snapshot."),
        VolumeFileIndexStatus.FolderAmbiguous => L("Неоднозначное соответствие папки в снимке.", "Folder match in snapshot is ambiguous."),
        VolumeFileIndexStatus.SnapshotChanged => L("Снимок изменился во время чтения. Откройте папки снимка заново.", "The snapshot changed during reading. Open the snapshot browser again."),
        VolumeFileIndexStatus.InvalidFolderPath => L("Некорректный путь папки в снимке.", "Invalid snapshot folder path."),
        VolumeFileIndexStatus.Corrupt => L("Снимок повреждён. Данные не показаны.", "Snapshot is corrupt. No data displayed."),
        _ => L("Сведения недоступны. Сохранённые данные не считаются актуальными.", "Data unavailable. Saved data is not assumed current.")
    };

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
}
