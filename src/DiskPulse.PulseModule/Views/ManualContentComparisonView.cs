using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Cleaner;
using PCPulse.Contracts;

namespace DiskPulse.PulseModule.Views;

/// <summary>Только два отдельных выбора пользователя и подтверждение конкретной пары.</summary>
internal sealed class ManualContentComparisonView : UserControl
{
    private readonly IPulseDialogService _dialogs;
    private readonly ModuleOperationAdmission _admission;
    private readonly RetainedOperationLifetime _lifetime = new();
    private readonly Button _first = new(), _second = new(), _compare = new(), _cancel = new();
    private readonly TextBlock _firstPath = Note(""), _secondPath = Note(""), _status = Note("");
    private readonly ProgressBar _progress = new() { Height = 6, IsIndeterminate = true, IsVisible = false };
    private string? _selectedFirst, _selectedSecond;
    private CancellationTokenSource? _active;
    private IDisposable? _lease;
    private bool _canOperate, _pending;

    internal bool IsBusy => _active is not null;
    internal event Action? BusyChanged;

    private static bool Russian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
    private static string L(string ru, string en) => Russian ? ru : en;
    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.9 };

    internal ManualContentComparisonView(IPulseDialogService dialogs, ModuleOperationAdmission admission)
    {
        _dialogs = dialogs;
        _admission = admission;
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock
        {
            Text = L("Ручное сравнение содержимого двух файлов", "Manual comparison of two file contents"),
            FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(Note(L(
            "Локальные обычные файлы NTFS, до 64 МиБ на файл. Только по явному подтверждению выбранной пары. Известные облачные и виртуальные файлы отклоняются, но Windows не даёт абсолютной гарантии, что данные не будут скачаны при открытии или чтении. DiskPulse не записывает и не удаляет файлы, не отправляет их содержимое. ОС может обновить метаданные или локальное состояние хранения.",
            "Ordinary local NTFS files, up to 64 MiB per file. Only after explicit confirmation of the selected pair. Known cloud and virtual files are rejected, but Windows cannot absolutely guarantee that data will not be recalled during open or read. DiskPulse does not write or delete files or upload their contents. The operating system may update metadata or local storage state.")));
        _first.Content = L("Выбрать первый файл", "Select first file");
        _second.Content = L("Выбрать второй файл", "Select second file");
        _compare.Content = L("Сравнить содержимое", "Compare contents");
        _cancel.Content = L("Отменить", "Cancel");
        foreach (var button in new[] { _first, _second, _compare, _cancel })
        {
            button.Classes.Add("secondary-btn");
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        panel.Children.Add(_first);
        panel.Children.Add(_firstPath);
        panel.Children.Add(_second);
        panel.Children.Add(_secondPath);
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        _compare.Margin = new Thickness(0, 0, 8, 4);
        _cancel.Margin = new Thickness(0, 0, 8, 4);
        actions.Children.Add(_compare);
        actions.Children.Add(_cancel);
        panel.Children.Add(actions);
        panel.Children.Add(_progress);
        panel.Children.Add(_status);
        Content = panel;
        _first.Click += (_, _) => _ = PickAsync(first: true);
        _second.Click += (_, _) => _ = PickAsync(first: false);
        _compare.Click += (_, _) => _ = CompareAsync();
        _cancel.Click += (_, _) =>
        {
            _active?.Cancel();
            _status.Text = L("Остановка… Ожидаем завершения системного запроса.",
                "Stopping… waiting for the system operation to complete.");
            UpdateControls();
        };
        AttachedToVisualTree += (_, _) => { _lifetime.Attach(); UpdateControls(); };
        DetachedFromVisualTree += (_, _) => { _lifetime.Detach(_pending ? _active : null); UpdateControls(); };
        RefreshPaths();
        UpdateControls();
    }

    internal void SetCanOperate(bool value)
    {
        _canOperate = value;
        UpdateControls();
    }

    internal void DisposeResources()
    {
        if (!_lifetime.Dispose(_active)) return;
        _selectedFirst = _selectedSecond = null;
        _status.Text = "";
        RefreshPaths();
        UpdateControls();
    }

    private bool Ready => OperatingSystem.IsWindows() && _canOperate && _lifetime.IsAttached &&
        !_lifetime.IsDisposed && !IsBusy && _admission.CanAnalyze;

    private void RefreshPaths()
    {
        _firstPath.Text = _selectedFirst ?? L("Файл не выбран", "No file selected");
        _secondPath.Text = _selectedSecond ?? L("Файл не выбран", "No file selected");
    }

    private void UpdateControls()
    {
        _first.IsEnabled = _second.IsEnabled = Ready;
        _compare.IsEnabled = Ready && _selectedFirst is not null && _selectedSecond is not null &&
            !string.Equals(_selectedFirst, _selectedSecond, StringComparison.Ordinal);
        _cancel.IsEnabled = _lifetime.IsAttached && !_lifetime.IsDisposed && _active is { IsCancellationRequested: false } && !_pending;
        _progress.IsVisible = _lifetime.IsAttached && !_lifetime.IsDisposed && IsBusy && !_pending;
    }

    private CancellationTokenSource? Begin()
    {
        if (!Ready) return null;
        var lease = _admission.TryEnterAnalysis();
        if (lease is null) return null;
        var cts = new CancellationTokenSource();
        _lease = lease;
        _active = cts;
        _pending = true;
        try { UpdateControls(); BusyChanged?.Invoke(); return cts; }
        catch
        {
            _active = null; _pending = false; _lease = null;
            try { lease.Dispose(); }
            finally { cts.Dispose(); }
            throw;
        }
    }

    private void End(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_active, cts))
        {
            if (!_lifetime.IsDisposed && cts.IsCancellationRequested)
                _status.Text = L("Операция отменена. Содержимое не подтверждено.", "Operation cancelled. Content is not verified.");
            _pending = false;
            _active = null;
            var lease = _lease;
            _lease = null;
            lease?.Dispose();
        }
        cts.Dispose();
        UpdateControls();
        BusyChanged?.Invoke();
    }

    private async Task PickAsync(bool first)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } picker ||
            Begin() is not { } cts) return;
        try
        {
            var files = await picker.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = first ? L("Первый файл для сравнения", "First file to compare") :
                    L("Второй файл для сравнения", "Second file to compare"),
                AllowMultiple = false
            });
            try
            {
                if (!_lifetime.CanAcceptConfirmation(_active, cts) || files.Count == 0) return;
                // Системный выбор может вернуть URI без обычного локального пути.
                if (files.Count != 1 || files[0].TryGetLocalPath() is not { } chosen ||
                    !ManualWindowsPath.TryParse(chosen, out _))
                {
                    if (first) _selectedFirst = null; else _selectedSecond = null;
                    RefreshPaths();
                    _status.Text = L("Выберите обычный локальный файл с буквой диска.",
                        "Select an ordinary local file with a drive letter.");
                    return;
                }
                if (first) _selectedFirst = chosen; else _selectedSecond = chosen;
                RefreshPaths();
                _status.Text = L("Файлы ещё не открывались приложением для сравнения.",
                    "The application has not opened the files for comparison yet.");
            }
            finally { foreach (var file in files) file.Dispose(); }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_lifetime.CanPublish(_active, cts))
                _status.Text = L("Выбор файла недоступен.", "File selection unavailable.");
        }
        finally { End(cts); }
    }

    private async Task CompareAsync()
    {
        if (_selectedFirst is not { } first || _selectedSecond is not { } second ||
            string.Equals(first, second, StringComparison.Ordinal) || Begin() is not { } cts) return;
        try
        {
            // Вопрос на каждую конкретную пару, по умолчанию отмена.
            bool confirmed = await _dialogs.ConfirmAsync(L("Открыть содержимое двух файлов?", "Open the contents of two files?"),
                L($"Выбраны:\n{first}\n{second}\n\nDiskPulse откроет эти два файла для чтения основной последовательности байтов (до 64 МиБ каждый). Известные placeholders и ссылки отклоняются, но Windows может скачать облачные данные при открытии или чтении. Абсолютной гарантии отсутствия скачивания нет. DiskPulse не записывает данные, не отправляет содержимое и не удаляет файлы. ОС может обновить метаданные или локальное состояние хранения. Продолжить?",
                  $"Selected:\n{first}\n{second}\n\nDiskPulse will open these two files to read their default data streams (up to 64 MiB each). Known placeholders and links are rejected, but Windows may recall cloud data during open or read. No absolute no-download guarantee exists. DiskPulse does not write data, upload file contents, or delete files. The OS may update metadata or local storage state. Continue?"),
                L("Открыть и сравнить", "Open and compare"), L("Отмена", "Cancel"), false, cts.Token);
            if (!confirmed || !_lifetime.CanAcceptConfirmation(_active, cts)) return;
            _pending = false;
            _status.Text = L("Сравнение… До 30 секунд; системный вызов может задержать остановку.",
                "Comparing… up to 30 seconds; system I/O may delay stopping.");
            UpdateControls();
            var result = await ManualContentComparison.CompareAsync(first, second, true, cts.Token);
            if (_lifetime.CanPublish(_active, cts)) _status.Text = Explain(result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_lifetime.CanPublish(_active, cts))
                _status.Text = L("Сравнение недоступно. Содержимое не подтверждено.", "Comparison unavailable. Content is not verified.");
        }
        finally { End(cts); }
    }

    internal static string Explain(ManualContentComparisonResult result)
    {
        string message = result.Status switch
        {
            ManualContentComparisonStatus.EqualDefaultStream => L(
                "Байты основных потоков совпали. Наблюдались разные идентификаторы файлов; это не подтверждает одинаковые права, альтернативные потоки или физические блоки.",
                "Default-stream bytes matched. Different file identities were observed; this does not establish equal permissions, alternate streams, or physical blocks."),
            ManualContentComparisonStatus.DifferentDefaultStream => L("Основные потоки различаются по содержимому.", "Default-stream contents differ."),
            ManualContentComparisonStatus.SameFileIdentity => L(
                "Наблюдается один и тот же идентификатор файла. Возможно, это жёсткие ссылки одного объекта. Содержимое не сравнивалось.",
                "The same file identity was observed. These may be hard links to one object. Content was not compared."),
            ManualContentComparisonStatus.DifferentLength => L(
                "Наблюдаемые длины файлов различаются. Сравнение байтов не требуется.", "Observed file lengths differ. Byte comparison is not needed."),
            ManualContentComparisonStatus.LimitReached => L("Размер превышает предел 64 МиБ на файл.", "Size exceeds the 64 MiB per-file limit."),
            ManualContentComparisonStatus.LengthMismatchOrChanged => L(
                "Метаданные или длина изменились. Содержимое не подтверждено.", "Metadata or length changed. Content is not verified."),
            ManualContentComparisonStatus.Cancelled => L("Сравнение отменено.", "Comparison cancelled."),
            ManualContentComparisonStatus.TimeLimit => L("Лимит времени достигнут. Содержимое не подтверждено.", "Time limit reached. Content is not verified."),
            ManualContentComparisonStatus.InvalidSelection => L("Нужны два разных обычных выбранных пути.", "Two different ordinary selected paths are required."),
            ManualContentComparisonStatus.UnsafePathOrMetadata => L(
                "Не удалось подтвердить обычные локальные файлы NTFS. Возможны ссылки, виртуализация, недоступные или неподтверждённые атрибуты. Содержимое не подтверждено.",
                "Ordinary local NTFS files could not be confirmed. Links, virtualization, unavailable or unconfirmed attributes may be present. Content is not verified."),
            _ => L("Сравнение недоступно. Содержимое не подтверждено.", "Comparison unavailable. Content is not verified.")
        };
        if (result.FirstLength is long first && result.SecondLength is long second)
            message += L($"\nНаблюдаемые логические длины: {first:N0} и {second:N0} Б.",
                $"\nObserved logical lengths: {first:N0} and {second:N0} B.");
        if (result.MultipleLinksObserved)
            message += L(" У одного или обоих объектов есть дополнительные жёсткие ссылки.",
                " One or both objects have additional hard links.");
        return message + L("\nОсвобождаемое физическое место неизвестно. Не удаляйте файл на основании только этого сравнения.",
            "\nReclaimable physical space is unknown. Do not remove a file merely on the basis of this comparison.");
    }
}
