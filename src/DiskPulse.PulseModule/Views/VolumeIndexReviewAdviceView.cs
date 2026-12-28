using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Cleaner;

namespace DiskPulse.PulseModule.Views;

/// <summary>Советы по просмотру сохранённых записей; единственное действие — открыть категорию снимка.</summary>
internal static class VolumeIndexReviewAdviceView
{
    internal static Control Create(VolumeFileIndexCategoryResult result, Action<VolumeFileClass> openCategory)
    {
        bool russian = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
        string L(string ru, string en) => russian ? ru : en;
        var advice = VolumeIndexReviewAdvice.Build(result);
        var panel = new StackPanel { Spacing = 6 };
        static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.9 };

        if (!advice.Available)
            panel.Children.Add(Note(L("Данные для рекомендаций не подтверждены. Откройте категории заново.",
                "Review data is not confirmed. Open categories again.")));
        else
        {
            panel.Children.Add(Note(L("Сначала крупные наблюдаемые категории, затем отдельные признаки кэша, журналов, разработки и резервных копий. Это направления проверки, не список удаления. Размеры логические по именам; физически освобождаемое место и давность файлов в снимке неизвестны.",
                "Large observed categories first, then cache, log, development and backup path/type clues. These are review suggestions, not a deletion list. Sizes are logical per name; reclaimable physical space and file age in this snapshot are unknown.")));
            if (advice.RankingLimited)
                panel.Children.Add(Note(L("Покрытие или размеры неполны: порядок отражает только доступные суммы, а не размеры всего диска.",
                    "Coverage or size data is incomplete: ordering reflects the available totals only, not the entire disk.")));
            if (advice.Items.Count == 0)
                panel.Children.Add(Note(L("Нет категорий с положительным известным логическим объёмом.",
                    "No categories with a positive known logical total.")));

            foreach (var item in advice.Items)
            {
                string risk = item.Risk switch
                {
                    VolumeReviewRisk.High => L("Высокий риск", "High risk"),
                    VolumeReviewRisk.Caution => L("Осторожная проверка", "Review with caution"),
                    _ => L("Риск неизвестен", "Risk unknown")
                };
                var observed = item.Observed;
                string bytes = (observed.LogicalSizeOverflow ? "≥ " : "") + $"{observed.LogicalBytesByName:N0} {L("Б", "B")}";
                string summary = $"{VolumeAnalysisView.CategoryName(observed.Class)} · {bytes} · {risk}";
                var card = new StackPanel { Spacing = 3 };
                var open = new Button
                {
                    Content = Note(summary),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(6)
                };
                open.Classes.Add("secondary-btn");
                open.Click += (_, _) => openCategory(observed.Class);
                ToolTip.SetTip(open, L("Открыть записи той же категории в сохранённом снимке", "Open records in this saved snapshot category"));
                card.Children.Add(open);
                card.Children.Add(Note(L(
                    $"{observed.ObservedFiles:N0} записей, известный размер у {observed.KnownLogicalFiles:N0}. ",
                    $"{observed.ObservedFiles:N0} records, size known for {observed.KnownLogicalFiles:N0}. ") + Explain(item.Reason, russian)));
                panel.Children.Add(card);
            }
        }

        return new Expander
        {
            Header = L($"Рекомендации по проверке ({advice.Items.Count:N0})", $"Review suggestions ({advice.Items.Count:N0})"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsExpanded = advice.Available && advice.Items.Count is > 0 and <= 3,
            Content = panel
        };
    }

    private static string Explain(VolumeReviewReason reason, bool russian)
    {
        string L(string ru, string en) => russian ? ru : en;
        return reason switch
        {
            VolumeReviewReason.SystemLocation => L(
                "Признак системного расположения. Не удаляйте вручную: проверяйте только штатными средствами системы.",
                "System-location clue. Do not remove manually; review through the operating system's own tools."),
            VolumeReviewReason.ApplicationLocation => L(
                "Признак каталога программ. Уточните владельца; используйте штатное управление установленными приложениями.",
                "Application-folder clue. Identify the owner; use normal installed-app management."),
            VolumeReviewReason.GameLocation => L(
                "Признак игровой библиотеки. Уточните принадлежность игры, сохранений и модов; пользуйтесь менеджером игры.",
                "Game-library clue. Identify the game, saves and mods; use the game's manager."),
            VolumeReviewReason.DevelopmentLocation => L(
                "Имя каталога похоже на данные разработки. Уточните, что является воспроизводимым результатом сборки; используйте команду очистки проекта. Не трогайте историю Git, исходники и конфигурацию.",
                "Folder-name clue for development data. Identify reproducible build output and use the project's clean command. Preserve Git history, source and configuration."),
            VolumeReviewReason.CacheLocation => L(
                "Имя похоже на кэш. Проверьте владельца и возможность восстановления; используйте штатную очистку после закрытия приложения.",
                "Cache-like folder name. Check ownership and reconstructability; use the application's cleanup after closing it."),
            VolumeReviewReason.TemporaryOrLogType => L(
                "Расширение похоже на временный файл, журнал или дамп. Проверьте активные записи и требования к хранению диагностики перед любыми действиями.",
                "Extension resembles a temporary file, log or dump. Check active writers and diagnostic retention requirements before any action."),
            VolumeReviewReason.BackupType => L(
                "Расширение похоже на резервную копию. Подтвердите восстановление и политику хранения; не удаляйте единственную копию.",
                "Backup-like extension. Verify recovery and retention policy; do not remove the only copy."),
            VolumeReviewReason.DatabaseOrVirtualDisk => L(
                "Расширение похоже на БД или виртуальный диск. Проверяйте через управляющее приложение и его резервные копии.",
                "Database/virtual-disk extension clue. Review through the owning application and its backups."),
            VolumeReviewReason.Archive => L(
                "Расширение архива или образа. Проверьте назначение, наличие другой независимой копии и восстановление.",
                "Archive/image extension clue. Check its purpose, independent copies, and recovery."),
            VolumeReviewReason.Installer => L(
                "Расширение установщика. Уточните, нужен ли пакет для ремонта, обновления или офлайн-установки.",
                "Installer extension clue. Check if needed for repair, update, or offline installation."),
            VolumeReviewReason.PersonalOrProjectData => L(
                "Расширение указывает на пользовательские или проектные данные. Проверьте необходимость и резервную копию; размер не определяет ценность.",
                "Extension indicates possible personal or project data. Check need and backups; size does not determine value."),
            _ => L("Назначение не подтверждено. Изучите записи и владельца, не принимайте решение по одному размеру.",
                "Purpose is unknown. Review records and ownership; never decide based on size alone.")
        };
    }
}
