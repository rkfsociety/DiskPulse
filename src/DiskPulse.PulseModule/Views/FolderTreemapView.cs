using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Cleaner;

namespace DiskPulse.PulseModule.Views;

/// <summary>
/// Read-only map of the largest verified logical folder weights from one analysis.
/// Native toggle controls and a keyboard picker share the same exact relative-path selection.
/// </summary>
public sealed class FolderTreemapView : UserControl
{
    private static readonly string[] Palette =
    [
        "#254C64", "#354A70", "#2B5661", "#49436D", "#34576B", "#3B4966"
    ];
    private static readonly IBrush SelectedBackground = Brush.Parse("#296D80");
    private static readonly IBrush SelectedBorder = Brush.Parse("#D7F5FF");
    private static readonly IBrush TileBorder = Brush.Parse("#101A27");

    private readonly TextBlock _title = new() { FontSize = 15, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _description = Note("");
    private readonly TextBlock _coverage = Note("");
    private bool _browsePage;
    private readonly TextBlock _omissions = Note("");
    private readonly TextBlock _selectedLabel = Note("");
    private readonly Canvas _canvas = new()
    {
        Height = 220,
        MinWidth = 0,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        ClipToBounds = true
    };
    private readonly ComboBox _picker = new()
    {
        MinWidth = 0,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly Dictionary<string, TileControl> _tiles = new(StringComparer.Ordinal);
    private FolderTreemapProjection _data = FolderTreemapLayout.Project(null);
    private FolderChoice[] _choices = [];
    private bool _changingSelection;

    private sealed record FolderChoice(string? RelativePath, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record TileControl(
        ToggleButton Button, StackPanel Content, IBrush BaseBackground);

    private static bool Russian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
    private static string L(string ru, string en) => Russian ? ru : en;

    /// <summary>
    /// Exact analyzer relative path. Null means all folders; never a filesystem command.
    /// Use SetSelection(path, notify: false) to synchronize an external filter without loops.
    /// </summary>
    public string? SelectedRelativePath { get; private set; }

    /// <summary>Raised on user selection (null clears the external filter).</summary>
    public event Action<string?>? SelectionChanged;

    public FolderTreemapView()
    {
        AutomationProperties.SetName(_picker, L("Выбор папки на карте", "Select folder on the map"));

        var frame = new Border
        {
            Background = Brush.Parse("#101A27"),
            CornerRadius = new Avalonia.CornerRadius(8),
            ClipToBounds = true,
            Child = _canvas
        };
        var panel = new StackPanel { Spacing = 6, MinWidth = 0 };
        panel.Children.Add(_title);
        panel.Children.Add(_description);
        panel.Children.Add(_coverage);
        panel.Children.Add(frame);
        panel.Children.Add(_omissions);
        panel.Children.Add(_picker);
        panel.Children.Add(_selectedLabel);
        Content = panel;

        _picker.SelectionChanged += (_, _) =>
        {
            if (_changingSelection || _picker.SelectedItem is not FolderChoice choice) return;
            SetSelection(choice.RelativePath, notify: true);
        };
        _canvas.SizeChanged += (_, _) => Reflow();
        SetResult(null);
    }

    public FolderTreemapView(VolumeAnalysisResult result) : this() => SetResult(result);

    /// <summary>Replace the snapshot and clear any obsolete selection.</summary>
    public void SetResult(VolumeAnalysisResult? result)
    {
        SetProjection(FolderTreemapLayout.Project(result), browsePage: false);
    }

    /// <summary>Show only the folder weights on this already verified index page.</summary>
    public void SetBrowsePage(VolumeFileIndexBrowseResult result) =>
        SetProjection(FolderTreemapLayout.ProjectBrowsePage(result), browsePage: true);

    private void SetProjection(FolderTreemapProjection projection, bool browsePage)
    {
        _browsePage = browsePage;
        _title.Text = browsePage ? L("Карта папок текущей страницы", "Folders map for this page") :
            L("Карта крупных папок", "Largest folders map");
        _description.Text = browsePage ? L(
            "Только папки этой страницы снимка. Площадь — наблюдаемые рекурсивные логические байты по именам, не весь каталог и не физический объём. Выберите папку для перехода.",
            "Only folders on this snapshot page. Area is observed recursive logical bytes by name, not the entire directory or physical allocation. Select a folder to browse.") : L(
            "Площадь пропорциональна наблюдаемым логическим байтам по именам, не физическому месту. Папки с неизвестными размерами файлов и слишком маленькие плитки не дорисовываются.",
            "Area is proportional to observed logical bytes by name, not physical allocation. Folders with unknown file lengths and very small tiles are not drawn.");
        bool hadSelection = SelectedRelativePath is not null;
        _data = projection;
        SelectedRelativePath = null;
        _tiles.Clear();
        _canvas.Children.Clear();

        int index = 0;
        foreach (var entry in _data.Entries)
        {
            var name = new TextBlock
            {
                Text = entry.RelativePath, Foreground = Brushes.White,
                FontSize = 12, FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap
            };
            var size = new TextBlock
            {
                Text = FormatBytes(entry.LogicalBytes), Foreground = Brushes.White,
                Opacity = 0.9, FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var content = new StackPanel { Spacing = 2, MinWidth = 0, ClipToBounds = true };
            content.Children.Add(name);
            content.Children.Add(size);
            var background = Brush.Parse(Palette[index++ % Palette.Length]);
            var button = new ToggleButton
            {
                Content = content,
                Background = background,
                BorderBrush = TileBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new Avalonia.CornerRadius(4),
                Padding = new Thickness(4),
                MinWidth = 0,
                MinHeight = 0,
                Width = 0,
                Height = 0,
                ClipToBounds = true,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                Focusable = true,
                IsVisible = false
            };
            string detail = L($"{entry.RelativePath} · {entry.LogicalBytes:N0} логических байт",
                $"{entry.RelativePath} · {entry.LogicalBytes:N0} logical bytes");
            AutomationProperties.SetName(button, detail);
            ToolTip.SetTip(button, detail);
            button.Click += (_, _) =>
            {
                string? next = string.Equals(SelectedRelativePath, entry.RelativePath, StringComparison.Ordinal)
                    ? null : entry.RelativePath;
                SetSelection(next, notify: true);
            };
            _tiles.Add(entry.RelativePath, new(button, content, background));
            _canvas.Children.Add(button);
        }

        _choices = new[] { new FolderChoice(null, (_browsePage ? L("Выберите папку для перехода", "Choose a folder to browse") : L("Все папки (без фильтра)", "All folders (no filter)"))) }
            .Concat(_data.Entries.Select(item => new FolderChoice(item.RelativePath,
                $"{item.RelativePath} · {FormatBytes(item.LogicalBytes)}"))).ToArray();
        _changingSelection = true;
        try
        {
            _picker.ItemsSource = _choices;
            _picker.SelectedIndex = 0;
            _picker.IsEnabled = _data.Entries.Count > 0;
        }
        finally { _changingSelection = false; }

        _canvas.IsVisible = _data.Entries.Count > 0;
        UpdateSelectedLabel();
        Reflow();
        if (hadSelection) SelectionChanged?.Invoke(null);
    }

    /// <summary>
    /// Select a represented folder, or clear with null. Returns false for a path
    /// outside this snapshot's mapping; preserves selection in that case.
    /// </summary>
    public bool SetSelection(string? relativePath, bool notify = false)
    {
        if (relativePath is not null && !_tiles.ContainsKey(relativePath)) return false;
        bool changed = !string.Equals(SelectedRelativePath, relativePath, StringComparison.Ordinal);
        SelectedRelativePath = relativePath;
        _changingSelection = true;
        try
        {
            int index = Array.FindIndex(_choices,
                choice => string.Equals(choice.RelativePath, relativePath, StringComparison.Ordinal));
            _picker.SelectedIndex = index;
            foreach (var (path, tile) in _tiles)
            {
                bool selected = string.Equals(path, relativePath, StringComparison.Ordinal);
                tile.Button.IsChecked = selected;
                tile.Button.Background = selected ? SelectedBackground : tile.BaseBackground;
                tile.Button.BorderBrush = selected ? SelectedBorder : TileBorder;
                tile.Button.BorderThickness = new Thickness(selected ? 3 : 1);
            }
        }
        finally { _changingSelection = false; }
        UpdateSelectedLabel();
        if (changed && notify) SelectionChanged?.Invoke(relativePath);
        return true;
    }

    private void Reflow()
    {
        double width = _canvas.Bounds.Width;
        if (double.IsFinite(width) && width > 0)
        {
            double desiredHeight = Math.Clamp(width * 0.42, 170, 340);
            if (Math.Abs(_canvas.Height - desiredHeight) > 1)
                _canvas.Height = desiredHeight;
        }

        var layout = FolderTreemapLayout.Arrange(_data, width, _canvas.Bounds.Height);
        // Keep existing controls while resizing so their keyboard state is not rebuilt.
        var plotted = layout.Tiles.ToDictionary(tile => tile.Entry.RelativePath, StringComparer.Ordinal);
        foreach (var (path, tile) in _tiles)
        {
            if (!plotted.TryGetValue(path, out var rectangle))
            {
                tile.Button.IsVisible = false;
                continue;
            }

            // Inset by one DIP inside each non-overlapping mathematical rectangle.
            Canvas.SetLeft(tile.Button, rectangle.X + 1);
            Canvas.SetTop(tile.Button, rectangle.Y + 1);
            tile.Button.Width = rectangle.Width - 2;
            tile.Button.Height = rectangle.Height - 2;
            tile.Content.IsVisible = rectangle.Width >= 80 && rectangle.Height >= 36;
            tile.Button.IsVisible = true;
        }
        UpdateCoverage(layout);
    }

    private void UpdateCoverage(FolderTreemapLayoutResult layout)
    {
        if (_data.AggregateOverflow)
            _coverage.Text = L("Сумма размеров превышает поддерживаемый диапазон; карта недоступна.",
                "The size sum exceeds the supported range; the map is unavailable.");
        else if (layout.Tiles.Count == 0)
            _coverage.Text = L("Нет папок, которые можно достоверно отобразить в текущем размере карты.",
                "No folders can be reliably plotted at the current map size.");
        else
        {
            string plotted = FormatBytes(layout.DisplayedLogicalBytes);
            _coverage.Text = L(
                $"На карте: {layout.Tiles.Count:N0} из {_data.SourceCount:N0} папок списка · {plotted} логически",
                $"Plotted: {layout.Tiles.Count:N0} of {_data.SourceCount:N0} listed folders · {plotted} logical");
            if (layout.ObservedKnownCoveragePercent is double percent &&
                _data.ObservedKnownLogicalBytes is long denominator)
            {
                string coverage = layout.DisplayedLogicalBytes < denominator && percent >= 99.995
                    ? $">{99.99:0.##}%" : percent > 0 && percent < 0.01
                    ? $"<{0.01:0.##}%" : $"≈{percent:0.##}%";
                _coverage.Text += _browsePage
                    ? L($" · {coverage} известных логических байтов папок этой страницы",
                        $" · {coverage} of known logical bytes in folders on this page")
                    : L($" · {coverage} известных наблюдаемых логических байтов",
                        $" · {coverage} of known observed logical bytes");
            }
            else _coverage.Text += L(" · доля неизвестна", " · coverage unknown");
        }

        var notes = new List<string>();
        if (_data.PartialScan)
            notes.Add(_browsePage
                ? L("Снимок неполный: размеры охватывают только наблюдавшихся потомков.",
                    "Snapshot is partial: sizes cover observed descendants only.")
                : L("Анализ неполный: размеры охватывают только наблюдавшихся потомков.",
                    "Analysis is partial: sizes cover observed descendants only."));
        if (_data.UnknownCount > 0)
            notes.Add(L($"Неизвестны размеры: {_data.UnknownCount:N0}", $"Unknown sizes: {_data.UnknownCount:N0}"));
        if (_data.OverflowCount > 0)
            notes.Add(L($"Переполнение размера: {_data.OverflowCount:N0}", $"Size overflow: {_data.OverflowCount:N0}"));
        if (_data.ZeroCount > 0)
            notes.Add(L($"Нулевой размер: {_data.ZeroCount:N0}", $"Zero size: {_data.ZeroCount:N0}"));
        if (_data.InvalidCount > 0)
            notes.Add(L($"Некорректные данные: {_data.InvalidCount:N0}", $"Invalid data: {_data.InvalidCount:N0}"));
        if (_data.BeyondDisplayLimitCount > 0)
            notes.Add(L($"За пределом карты (до {FolderTreemapLayout.MaximumDisplayedFolders}): {_data.BeyondDisplayLimitCount:N0}",
                $"Beyond map limit (up to {FolderTreemapLayout.MaximumDisplayedFolders}): {_data.BeyondDisplayLimitCount:N0}"));
        if (layout.OmittedSmallCount > 0)
            notes.Add(L($"Слишком маленькие плитки: {layout.OmittedSmallCount:N0}. Выберите папку в списке ниже.",
                $"Tiles too small to draw: {layout.OmittedSmallCount:N0}. Select the folder in the picker below."));
        _omissions.Text = string.Join(" · ", notes);
        _omissions.IsVisible = notes.Count > 0;
    }

    private void UpdateSelectedLabel() =>
        _selectedLabel.Text = SelectedRelativePath is string path
            ? L($"Выбрано: {path}", $"Selected: {path}")
            : (_browsePage ? L("Выберите папку для перехода.", "Choose a folder to browse.") : L("Фильтр по папке не выбран.", "No folder filter selected."));

    private static TextBlock Note(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.82
    };

    private static string FormatBytes(long bytes)
    {
        string[] units = Russian
            ? ["Б", "КиБ", "МиБ", "ГиБ", "ТиБ", "ПиБ", "ЭиБ"]
            : ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        decimal value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }
}
