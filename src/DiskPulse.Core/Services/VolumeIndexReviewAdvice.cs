namespace Cleaner;

internal enum VolumeReviewRisk { Unassessed, Caution, High }
internal enum VolumeReviewReason
{
    SystemLocation, ApplicationLocation, GameLocation, DevelopmentLocation,
    CacheLocation, TemporaryOrLogType, BackupType, DatabaseOrVirtualDisk,
    Archive, Installer, PersonalOrProjectData, UnknownPurpose
}

/// <summary>Не план очистки: объём относится лишь к наблюдаемым именам в снимке.</summary>
internal sealed record VolumeIndexReviewAdviceItem(
    VolumeAnalysisCategory Observed, VolumeReviewReason Reason, VolumeReviewRisk Risk)
{
    internal long? ReclaimablePhysicalBytes => null;
}

internal sealed record VolumeIndexReviewAdvice(
    bool Available, bool CompleteCoverage, bool RankingLimited,
    IReadOnlyList<VolumeIndexReviewAdviceItem> Items)
{
    internal static VolumeIndexReviewAdvice Unavailable { get; } = new(false, false, true, []);

    /// <summary>
    /// Ранжируем небольшое число направлений проверки уже подсчитанных категорий.
    /// Ни файлов, ни индекса повторно не читаем; давность/использование/содержимое
    /// в данном снимке неизвестны. Никаких действий очистки не формируем.
    /// </summary>
    internal static VolumeIndexReviewAdvice Build(VolumeFileIndexCategoryResult result)
    {
        if (result?.Snapshot is not { } snapshot || snapshot.Records < 0 ||
            result.Status != (snapshot.Complete ? VolumeFileIndexStatus.AvailableComplete : VolumeFileIndexStatus.AvailablePartial) ||
            snapshot.SnapshotChecksum is not { Length: 64 } checksum || !checksum.All(Uri.IsHexDigit) ||
            snapshot.VolumeKey is not { Length: 64 } key || !key.All(Uri.IsHexDigit) ||
            result.Categories is not { } categories || categories.Count > Enum.GetValues<VolumeFileClass>().Length)
            return Unavailable;

        long remaining = snapshot.Records;
        var seen = new HashSet<VolumeFileClass>();
        bool limited = !snapshot.Complete;
        foreach (var category in categories)
        {
            if (category is null || !Enum.IsDefined(category.Class) || !seen.Add(category.Class) ||
                category.ObservedFiles <= 0 || category.ObservedFiles > remaining ||
                category.KnownLogicalFiles < 0 || category.KnownLogicalFiles > category.ObservedFiles ||
                category.LogicalBytesByName < 0 ||
                (category.KnownLogicalFiles == 0 && category.LogicalBytesByName != 0) ||
                (category.LogicalSizeOverflow && category.LogicalBytesByName != long.MaxValue))
                return Unavailable;
            remaining -= category.ObservedFiles;
            limited |= category.KnownLogicalFiles != category.ObservedFiles || category.LogicalSizeOverflow;
        }

        // Сначала три наибольшие наблюдаемые суммы; затем до четырёх конкретных
        // направлений проверки (даже если они меньше), без повторения категорий.
        var ranked = categories.Where(x => x.KnownLogicalFiles > 0 && x.LogicalBytesByName > 0)
            .OrderByDescending(x => x.LogicalSizeOverflow).ThenByDescending(x => x.LogicalBytesByName)
            .ThenBy(x => x.Class).ToArray();
        var selected = ranked.Take(3).ToList();
        foreach (var item in ranked.Where(x => x.Class is VolumeFileClass.CacheLocation or VolumeFileClass.TemporaryOrLogType
            or VolumeFileClass.DevelopmentLocation or VolumeFileClass.BackupType))
        {
            if (selected.All(x => x.Class != item.Class)) selected.Add(item);
        }

        return new(true, snapshot.Complete, limited, Array.AsReadOnly(selected.Select(Advise).ToArray()));
    }

    private static VolumeIndexReviewAdviceItem Advise(VolumeAnalysisCategory category)
    {
        // Риск — осторожная оценка для ручной проверки, а не утверждение, что
        // эвристика имени/расширения доказала назначение или владельца файла.
        (VolumeReviewReason reason, VolumeReviewRisk risk) = category.Class switch
        {
            VolumeFileClass.SystemLocation => (VolumeReviewReason.SystemLocation, VolumeReviewRisk.High),
            VolumeFileClass.ApplicationLocation => (VolumeReviewReason.ApplicationLocation, VolumeReviewRisk.High),
            VolumeFileClass.GameLocation => (VolumeReviewReason.GameLocation, VolumeReviewRisk.High),
            VolumeFileClass.DevelopmentLocation => (VolumeReviewReason.DevelopmentLocation, VolumeReviewRisk.High),
            VolumeFileClass.CacheLocation => (VolumeReviewReason.CacheLocation, VolumeReviewRisk.Caution),
            VolumeFileClass.TemporaryOrLogType => (VolumeReviewReason.TemporaryOrLogType, VolumeReviewRisk.Caution),
            VolumeFileClass.BackupType => (VolumeReviewReason.BackupType, VolumeReviewRisk.High),
            VolumeFileClass.Database or VolumeFileClass.VirtualDisk => (VolumeReviewReason.DatabaseOrVirtualDisk, VolumeReviewRisk.High),
            VolumeFileClass.Archives => (VolumeReviewReason.Archive, VolumeReviewRisk.High),
            VolumeFileClass.Installer => (VolumeReviewReason.Installer, VolumeReviewRisk.High),
            VolumeFileClass.Documents or VolumeFileClass.Images or VolumeFileClass.Video or VolumeFileClass.Audio
                or VolumeFileClass.SourceCode or VolumeFileClass.CadModel =>
                (VolumeReviewReason.PersonalOrProjectData, VolumeReviewRisk.High),
            _ => (VolumeReviewReason.UnknownPurpose, VolumeReviewRisk.Unassessed)
        };
        return new(category, reason, risk);
    }
}
