using System.IO.Enumeration;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace Cleaner;

/// <summary>
/// Ищет остатки только внутри каталога установки и явно связанных папок профиля.
/// На не-Windows платформах делегирует поиск/удаление пользовательских остатков Linux-реализации.
/// </summary>
public sealed class ResidualCleanupService : IResidualCleanupService
{
    private const int MaxFiles = 100_000;
    private readonly ISafeDeleteService _safeDeleteService;

    public ResidualCleanupService() : this(PlatformServices.CreateSafeDeleteService())
    {
    }

    internal ResidualCleanupService(ISafeDeleteService safeDeleteService)
    {
        _safeDeleteService = safeDeleteService;
    }

    public IReadOnlyList<ResidualFile> Find(InstalledProgram program)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new LinuxResidualCleanupService().Find(program);
        }

        var roots = GetRoots(program);
        return EnumerateResidualsInRoots(roots);
    }

    internal static IReadOnlyList<ResidualFile> EnumerateResidualsInRoots(IReadOnlyList<string> roots)
    {
        var files = new List<ResidualFile>();
        var seen = new HashSet<string>(CleanerPaths.PathComparer);

        foreach (var root in roots)
        {
            EnumerateFiles(root, root, files, seen);
            if (files.Count >= MaxFiles)
            {
                break;
            }
        }

        return files;
    }

    public ResidualCleanupResult Delete(IEnumerable<ResidualFile> files) => Delete(files, CancellationToken.None, null);

    public Task<ResidualCleanupResult> DeleteAsync(
        IEnumerable<ResidualFile> files,
        CancellationToken cancellationToken = default,
        IProgress<CleanupProgress>? progress = null)
    {
        return Task.Run(() => Delete(files, cancellationToken, progress), cancellationToken);
    }

    public ResidualCleanupResult Delete(
        IEnumerable<ResidualFile> files,
        CancellationToken cancellationToken,
        IProgress<CleanupProgress>? progress = null)
    {
        var fileList = files as IReadOnlyList<ResidualFile> ?? files.ToArray();
        var deleted = 0;
        var skipped = 0;
        long bytes = 0;
        var skippedByReason = new Dictionary<CleanupSkipReason, int>();

        foreach (var file in fileList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = _safeDeleteService.TryDelete(file.Path, file.Root, snapshot: new FileSnapshot(file.Size, file.LastWriteTimeUtc));
            if (attempt.Succeeded)
            {
                deleted++;
                bytes += file.Size;
            }
            else
            {
                skipped++;
                skippedByReason[attempt.Reason] = skippedByReason.GetValueOrDefault(attempt.Reason) + 1;
            }

            if (((deleted + skipped) & 31) == 0)
            {
                progress?.Report(new CleanupProgress("Удаление остатков", deleted, skipped, bytes));
            }
        }

        // Leave directories intact: paths can change after file deletion.
        progress?.Report(new CleanupProgress("Удаление остатков", deleted, skipped, bytes));
        return new ResidualCleanupResult(deleted, skipped, bytes, skippedByReason);
    }

    public IReadOnlyList<ResidualRegistryEntry> FindRegistryEntries(InstalledProgram program)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        return FindRegistryEntriesWindows(program);
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<ResidualRegistryEntry> FindRegistryEntriesWindows(InstalledProgram program)
    {
        var results = new List<ResidualRegistryEntry>();
        foreach (var (hive, view) in RegistryScopes())
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;

                foreach (var name in uninstall.GetSubKeyNames())
                {
                    using var key = uninstall.OpenSubKey(name);
                    var displayName = key?.GetValue("DisplayName") as string;
                    var installLocation = (key?.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                    var exactKey = string.Equals(key?.Name, program.RegistryKeyPath, StringComparison.OrdinalIgnoreCase);
                    var exactProgram = string.Equals(displayName?.Trim(), program.Name, StringComparison.OrdinalIgnoreCase) &&
                                       (exactKey || SameLocation(installLocation, program.InstallLocation));
                    if (string.IsNullOrWhiteSpace(displayName) || !exactProgram)
                    {
                        continue;
                    }

                    results.Add(new ResidualRegistryEntry(hive, view, key!.Name, displayName.Trim()));
                }
            }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        return results.GroupBy(entry => $"{entry.Hive}:{entry.View}:{entry.KeyPath}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First()).ToArray();
    }

    public ResidualRegistryCleanupResult DeleteRegistryEntries(IEnumerable<ResidualRegistryEntry> entries)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ResidualRegistryCleanupResult(0, 0, new Dictionary<CleanupSkipReason, int>());
        }

        return DeleteRegistryEntriesWindows(entries);
    }

    [SupportedOSPlatform("windows")]
    private static ResidualRegistryCleanupResult DeleteRegistryEntriesWindows(IEnumerable<ResidualRegistryEntry> entries)
    {
        var deleted = 0;
        var skipped = 0;
        var skippedByReason = new Dictionary<CleanupSkipReason, int>();
        foreach (var entry in entries)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(entry.Hive, entry.View);
                using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: true);
                var name = Path.GetFileName(entry.KeyPath.TrimEnd('\\'));
                if (uninstall is null || string.IsNullOrWhiteSpace(name))
                {
                    skipped++;
                    skippedByReason[CleanupSkipReason.NotFound] = skippedByReason.GetValueOrDefault(CleanupSkipReason.NotFound) + 1;
                    continue;
                }

                using var key = uninstall.OpenSubKey(name);
                var displayName = key?.GetValue("DisplayName") as string;
                if (!string.Equals(displayName?.Trim(), entry.DisplayName, StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    skippedByReason[CleanupSkipReason.Changed] = skippedByReason.GetValueOrDefault(CleanupSkipReason.Changed) + 1;
                    continue;
                }

                uninstall.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                deleted++;
            }
            catch (SecurityException) { skipped++; skippedByReason[CleanupSkipReason.AccessDenied] = skippedByReason.GetValueOrDefault(CleanupSkipReason.AccessDenied) + 1; }
            catch (UnauthorizedAccessException) { skipped++; skippedByReason[CleanupSkipReason.AccessDenied] = skippedByReason.GetValueOrDefault(CleanupSkipReason.AccessDenied) + 1; }
            catch (IOException) { skipped++; skippedByReason[CleanupSkipReason.Unknown] = skippedByReason.GetValueOrDefault(CleanupSkipReason.Unknown) + 1; }
        }

        return new ResidualRegistryCleanupResult(deleted, skipped, skippedByReason);
    }

    internal static IReadOnlyList<string> GetRoots(InstalledProgram program)
    {
        var roots = new List<string>();
        var installLeaf = GetLeaf(program.InstallLocation);
        if (IsRelatedName(installLeaf, installLeaf, program.Name) && IsDedicatedWindowsInstall(program.InstallLocation))
            AddInstallRoot(roots, program.InstallLocation);
        if (string.IsNullOrWhiteSpace(installLeaf))
        {
            return roots;
        }

        var profileRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        };

        foreach (var profileRoot in profileRoots.Distinct(CleanerPaths.PathComparer))
        {
            if (string.IsNullOrWhiteSpace(profileRoot) || !Directory.Exists(profileRoot))
            {
                continue;
            }

            FindRelatedDirectories(profileRoot, installLeaf, program.Name, roots);
        }

        return roots.Distinct(CleanerPaths.PathComparer).ToArray();
    }

    private static bool IsDedicatedWindowsInstall(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        try
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
            var leaf = GetLeaf(path);
            if (new[] { "Common Files", "WindowsApps", "Windows Defender", "Internet Explorer" }
                .Contains(leaf, StringComparer.OrdinalIgnoreCase)) return false;
            var bases = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
            };
            return bases.Where(p => !string.IsNullOrWhiteSpace(p))
                .Any(p => string.Equals(Path.TrimEndingDirectorySeparator(p), parent, StringComparison.OrdinalIgnoreCase));
        }
        catch (ArgumentException) { return false; }
    }

    internal static void AddInstallRoot(List<string> roots, string path)
    {
        if (TryNormalizeDirectory(path, out var normalized) && !IsDriveRoot(normalized))
        {
            roots.Add(normalized);
        }
    }

    internal static void FindRelatedDirectories(string profileRoot, string installLeaf, string programName, List<string> roots)
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(profileRoot, "*", SearchOption.TopDirectoryOnly))
            {
                if (IsReparsePoint(directory) || !IsRelatedName(Path.GetFileName(directory), installLeaf, programName))
                {
                    continue;
                }

                roots.Add(CleanerPaths.TrimTrailingSeparator(Path.GetFullPath(directory)));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static bool IsRelatedName(string candidate, string installLeaf, string programName)
    {
        var candidateKey = NormalizeName(candidate);
        var installKey = NormalizeName(installLeaf);
        var programKey = NormalizeName(programName);
        return candidateKey.Length >= 4 && candidateKey == installKey && candidateKey == programKey;
    }

    private static readonly EnumerationOptions ResidualEnumerationOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
        ReturnSpecialDirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private static void EnumerateFiles(string directory, string root, List<ResidualFile> files, HashSet<string> seen)
    {
        if (files.Count >= MaxFiles || !Directory.Exists(directory) || IsReparsePoint(directory))
        {
            return;
        }

        try
        {
            var enumerable = new FileSystemEnumerable<ResidualFile>(
                directory,
                (ref FileSystemEntry entry) => new ResidualFile(entry.ToFullPath(), entry.Length, root, entry.LastWriteTimeUtc.UtcDateTime),
                ResidualEnumerationOptions)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) == 0,
                ShouldRecursePredicate = (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0
            };

            foreach (var item in enumerable)
            {
                if (files.Count >= MaxFiles)
                {
                    break;
                }

                if (seen.Add(item.Path))
                {
                    files.Add(item);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string GetLeaf(string path)
    {
        try { return Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)); }
        catch (ArgumentException) { return string.Empty; }
    }

    private static string NormalizeName(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static bool TryNormalizeDirectory(string path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            normalized = CleanerPaths.TrimTrailingSeparator(Path.GetFullPath(path));
            return Path.IsPathRooted(normalized) && Directory.Exists(normalized) && !IsReparsePoint(normalized);
        }
        catch (ArgumentException) { return false; }
        catch (IOException) { return false; }
    }

    private static bool IsDriveRoot(string path)
    {
        var root = Path.GetPathRoot(path);
        return root is not null && string.Equals(CleanerPaths.TrimTrailingSeparator(root), path, CleanerPaths.PathComparison);
    }

    private static bool SameLocation(string? left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(
                CleanerPaths.TrimTrailingSeparator(Path.GetFullPath(left)),
                CleanerPaths.TrimTrailingSeparator(Path.GetFullPath(right)),
                CleanerPaths.PathComparison);
        }
        catch (ArgumentException) { return false; }
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<(RegistryHive Hive, RegistryView View)> RegistryScopes()
    {
        yield return (RegistryHive.LocalMachine, RegistryView.Registry64);
        yield return (RegistryHive.LocalMachine, RegistryView.Registry32);
        yield return (RegistryHive.CurrentUser, RegistryView.Registry64);
        yield return (RegistryHive.CurrentUser, RegistryView.Registry32);
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }
}
