using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace Cleaner;

public sealed class UpdateInstallerService
{
    private const string InstallDirectory = "DiskPulse";
    private const string ExecutableFileName = "DiskPulse.exe";
    private const string InstallerFileName = "DiskPulse-Setup.exe";
    private const string ShortcutFileName = "DiskPulse.lnk";
    private const string InstallerResourceName = "Cleaner.ApplyUpdate.ps1";

    private static string DataRoot => CleanerPaths.GetDefaultStandaloneDataDirectory();

    public string TargetExecutablePath => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", InstallDirectory, ExecutableFileName)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "diskpulse", "DiskPulse");

    public string CurrentExecutablePath => Environment.ProcessPath
        ?? throw new InvalidOperationException($"Не удалось определить путь запущенного {ExecutableFileName}.");

    public bool IsInnoInstalled => OperatingSystem.IsWindows() && IsInnoInstalledAt(CurrentExecutablePath);

    public bool IsInstalled => OperatingSystem.IsWindows() && (IsInnoInstalled || PathsEqual(CurrentExecutablePath, TargetExecutablePath));

    internal static bool IsInnoInstalledAt(string executablePath)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(executablePath));
            return !string.IsNullOrEmpty(directory) &&
                File.Exists(Path.Combine(directory, "unins000.exe")) &&
                File.Exists(Path.Combine(directory, "unins000.dat"));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public bool CanInstallCurrentExecutable =>
        OperatingSystem.IsWindows() &&
        !IsInstalled &&
        File.Exists(CurrentExecutablePath) &&
        File.Exists(Path.Combine(Path.GetDirectoryName(CurrentExecutablePath)!, "DiskPulse.Helper.exe")) &&
        string.IsNullOrEmpty(Assembly.GetEntryAssembly()?.Location);

    public string InstallFailureMarkerPath => Path.Combine(DataRoot, "update-install-error.txt");

    public string StageCurrentExecutable()
    {
        if (!CanInstallCurrentExecutable)
        {
            throw new InvalidOperationException($"Установить можно только автономный {ExecutableFileName}, запущенный не из папки установки.");
        }

        var stagingDirectory = Path.Combine(DataRoot, "updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDirectory);
        var stagedPath = Path.Combine(stagingDirectory, ExecutableFileName);
        File.Copy(CurrentExecutablePath, stagedPath);
        File.Copy(Path.Combine(Path.GetDirectoryName(CurrentExecutablePath)!, "DiskPulse.Helper.exe"),
            Path.Combine(stagingDirectory, "DiskPulse.Helper.exe"));
        return stagedPath;
    }

    public void StartInstall(string stagedExecutablePath, bool installToDefault = false, CleanerVersion? expectedVersion = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Автоматическое самообновление exe поддерживается только на Windows.");
        }

        var targetPath = Path.GetFullPath(installToDefault ? TargetExecutablePath : CurrentExecutablePath);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var packagePath = Path.GetFullPath(stagedExecutablePath);
        if (!File.Exists(packagePath))
        {
            throw new FileNotFoundException($"Не найден подготовленный файл {ExecutableFileName}.", packagePath);
        }

        var stagingRoot = Path.GetFullPath(Path.Combine(DataRoot, "updates"));
        if (!packagePath.StartsWith(stagingRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Файл установки находится вне временной папки обновлений DiskPulse.");
        }

        var helperFile = Path.Combine(Path.GetDirectoryName(packagePath)!, "DiskPulse.Helper.exe");
        if (Path.GetFileName(packagePath) != ExecutableFileName || !File.Exists(helperFile))
            throw new InvalidDataException("В пакете отсутствует помощник DiskPulse.");
        if (expectedVersion is { } expected)
        {
            foreach (var file in new[] { packagePath, helperFile })
            {
                var version = FileVersionInfo.GetVersionInfo(file);
                if (new CleanerVersion(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart) != expected)
                    throw new InvalidDataException("Версия файла не соответствует релизу.");
            }
        }
        var appHash = PortableUpdatePackage.Hash(packagePath);
        var helperHash = PortableUpdatePackage.Hash(helperFile);
        LaunchUpdate(targetPath, packagePath, appHash, helperHash, recover: false, createShortcut: installToDefault);
    }

    public static bool RecoverIfNeeded(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var exe = Environment.ProcessPath;
        if (exe is null || !string.Equals(Path.GetFileName(exe), ExecutableFileName, StringComparison.OrdinalIgnoreCase)) return false;
        var transaction = Path.Combine(Path.GetDirectoryName(exe)!, ".diskpulse-update");
        if (!Directory.Exists(transaction)) return false;
        if (HasValidStartupAck(args)) return false;
        new UpdateInstallerService().LaunchUpdate(exe, null, null, null, recover: true);
        return true;
    }

    internal static bool HasValidStartupAck(string[] args)
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } exe ||
            !string.Equals(Path.GetFileName(exe), ExecutableFileName, StringComparison.OrdinalIgnoreCase))
            return false;
        int index = Array.IndexOf(args, "--update-ack");
        if (index < 0 || index + 1 >= args.Length || !Guid.TryParseExact(args[index + 1], "N", out _))
            return false;
        var token = Path.Combine(Path.GetDirectoryName(exe)!, ".diskpulse-update", "token");
        try { return File.Exists(token) && File.ReadAllText(token) == args[index + 1]; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static void ConfirmStartup(string[] args)
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } exe) return;
        int index = Array.IndexOf(args, "--update-ack");
        if (index < 0 || index + 1 >= args.Length || !Guid.TryParseExact(args[index + 1], "N", out _)) return;
        var transaction = Path.Combine(Path.GetDirectoryName(exe)!, ".diskpulse-update");
        var token = Path.Combine(transaction, "token");
        if (File.Exists(token) && File.ReadAllText(token) == args[index + 1])
            File.WriteAllText(Path.Combine(transaction, "healthy"), args[index + 1]);
    }

    private void LaunchUpdate(string targetPath, string? packagePath, string? appHash, string? helperHash, bool recover, bool createShortcut = false)
    {
        var localData = Path.GetFullPath(DataRoot);
        var helperDirectory = Path.Combine(localData, "installer", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(helperDirectory);
        var helperPath = Path.Combine(helperDirectory, "apply-update.ps1");
        using (var resource = typeof(UpdateInstallerService).Assembly.GetManifestResourceStream(InstallerResourceName)
            ?? throw new InvalidOperationException("Не найден помощник обновления DiskPulse."))
        using (var reader = new StreamReader(resource, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            File.WriteAllText(helperPath, reader.ReadToEnd(), new UTF8Encoding(true));

        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", helperPath,
            "-ProcessId", Environment.ProcessId.ToString(), "-TargetPath", targetPath, "-LogPath", Path.Combine(localData, "app.log"),
            "-FailureMarkerPath", InstallFailureMarkerPath, "-CleanupScript" }) info.ArgumentList.Add(arg);
        if (recover) info.ArgumentList.Add("-Recover");
        else
            foreach (var arg in new[] { "-PackagePath", packagePath!, "-AppHash", appHash!, "-HelperHash", helperHash! })
                info.ArgumentList.Add(arg);
        if (createShortcut) { info.ArgumentList.Add("-ShortcutPath"); info.ArgumentList.Add(GetStartMenuShortcutPath()); }
        try
        {
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить обновление.");
            if (process.WaitForExit(500)) throw new InvalidOperationException($"Помощник обновления завершился с кодом {process.ExitCode}.");
        }
        catch { DeleteHelperDirectory(helperDirectory); throw; }
    }

    public void StartInstallerUpdate(string stagedInstallerPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Запуск установщика exe поддерживается только на Windows.");
        }

        var installerPath = Path.GetFullPath(stagedInstallerPath);
        if (!File.Exists(installerPath))
        {
            throw new FileNotFoundException($"Не найден подготовленный установщик {InstallerFileName}.", installerPath);
        }

        var stagingRoot = Path.GetFullPath(Path.Combine(DataRoot, "updates"));
        if (!installerPath.StartsWith(stagingRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Файл установщика находится вне временной папки обновлений DiskPulse.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = installerPath,
            UseShellExecute = true
        };
        foreach (var argument in new[] { "/SP-", "/SILENT", "/SUPPRESSMSGBOXES", "/CLOSEAPPLICATIONS", "/relaunch=1" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        _ = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить установщик обновления DiskPulse.");
    }

    public void CleanupStaleUpdates()
    {
        var root = Path.Combine(DataRoot, "updates");
        try
        {
            if (!Directory.Exists(root) || HasReparseAncestor(root)) return;
            foreach (var directory in Directory.EnumerateDirectories(root))
                if (Directory.GetCreationTimeUtc(directory) < DateTime.UtcNow.AddMinutes(-10))
                    RemoveStagingDirectory(directory, root);
        }
        catch (IOException exception) { AppLogService.Write("Не удалось очистить файлы обновления", exception); }
        catch (UnauthorizedAccessException exception) { AppLogService.Write("Нет доступа к файлам обновления", exception); }
    }

    public void DeleteStagedExecutable(string stagedExecutablePath)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(stagedExecutablePath));
            if (directory is not null) RemoveStagingDirectory(directory, Path.Combine(DataRoot, "updates"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        { AppLogService.Write("Не удалось удалить файлы обновления", exception); }
    }

    private static void RemoveStagingDirectory(string directory, string root)
    {
        var full = Path.GetFullPath(directory);
        if (!Guid.TryParseExact(Path.GetFileName(full), "N", out _) ||
            !string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(root), CleanerPaths.PathComparison) ||
            HasReparseAncestor(full)) return;

        foreach (var name in new[] { "DiskPulse.exe", "DiskPulse.Helper.exe", "DiskPulse-win-x64.zip", "DiskPulse-Setup.exe" })
        {
            var path = Path.Combine(full, name);
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) File.Delete(path);
        }
        Directory.Delete(full, recursive: false);
    }

    private static bool HasReparseAncestor(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    public string? ConsumeInstallFailure()
    {
        if (!File.Exists(InstallFailureMarkerPath))
        {
            return null;
        }

        try
        {
            var message = File.ReadAllText(InstallFailureMarkerPath, Encoding.UTF8).Trim();
            File.Delete(InstallFailureMarkerPath);
            return string.IsNullOrWhiteSpace(message) ? "DiskPulse не удалось установить. Запущена предыдущая версия." : message;
        }
        catch (IOException)
        {
            return "DiskPulse не удалось установить. Запущена предыдущая версия.";
        }
        catch (UnauthorizedAccessException)
        {
            return "DiskPulse не удалось установить. Запущена предыдущая версия.";
        }
    }

    private static string GetStartMenuShortcutPath()
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        return Path.Combine(programs, ShortcutFileName);
    }

    private static void DeleteHelperDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !HasReparseAncestor(directory))
            {
                var script = Path.Combine(directory, "apply-update.ps1");
                if (File.Exists(script)) File.Delete(script);
                Directory.Delete(directory, recursive: false);
            }
        }
        catch (IOException exception) { AppLogService.Write("Не удалось удалить временный скрипт установки", exception); }
        catch (UnauthorizedAccessException exception) { AppLogService.Write("Нет доступа для удаления временного скрипта установки", exception); }
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), CleanerPaths.PathComparison);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
