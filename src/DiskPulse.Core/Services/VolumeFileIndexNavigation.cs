namespace Cleaner;

/// <summary>Компоненты подтверждённого пути и наблюдаемые папки только текущей страницы.
/// Родители пути проверяются при открытии; наличие компонента пути не доказывает его отдельное наблюдение.</summary>
public sealed record VolumeFileIndexNavigationNode(string RelativePath, string Label, bool IsNavigable, bool IsCurrent);

public sealed record VolumeFileIndexNavigation(
    IReadOnlyList<VolumeFileIndexNavigationNode> Branch,
    IReadOnlyList<VolumeFileIndexNavigationNode> Children)
{
    /// <summary>Проекция проверенной страницы. Не открывает индекс, каталог или файл.</summary>
    public static VolumeFileIndexNavigation? Project(VolumeFileIndexBrowseResult page)
    {
        if (page.Status is not (VolumeFileIndexStatus.AvailableComplete or VolumeFileIndexStatus.AvailablePartial) ||
            page.Snapshot is null || page.CanonicalFolderPath is not { } folder ||
            (folder.Length != 0 && (!VolumeFileIndexService.TryNormalizeRelativePath(folder, out var canonical) || canonical != folder)))
            return null;

        var branch = new List<VolumeFileIndexNavigationNode> { new("", "", folder.Length != 0, folder.Length == 0) };
        string relative = "";
        if (folder.Length != 0)
        {
            foreach (string component in folder.Split('/'))
            {
                relative = relative.Length == 0 ? component : relative + "/" + component;
                bool selected = relative == folder;
                branch.Add(new(relative, component, !selected, selected));
            }
        }

        string prefix = folder.Length == 0 ? "" : folder + "/";
        var children = new List<VolumeFileIndexNavigationNode>();
        var summaries = page.ChildFolders.ToLookup(x => x.RelativePath, StringComparer.Ordinal);
        // Путь может быть неоднозначен даже внутри одной страницы. Не выбираем случайный экземпляр.
        foreach (var group in page.Entries.GroupBy(x => x.RelativePath, StringComparer.Ordinal))
        {
            string path = group.Key;
            if (!group.Any(x => x.Kind == VolumeTraversalEntryKind.Directory) ||
                !path.StartsWith(prefix, StringComparison.Ordinal) || path.Length <= prefix.Length ||
                path.AsSpan(prefix.Length).Contains('/') ||
                !VolumeFileIndexService.TryNormalizeRelativePath(path, out var canonicalChild) || canonicalChild != path)
                continue;
            var summary = summaries[path].ToArray();
            bool canOpen = group.Count() == 1 && summary.Length == 1 && !summary[0].Ambiguous;
            children.Add(new(path, path[prefix.Length..], canOpen, false));
        }
        return new(branch, children);
    }
}
