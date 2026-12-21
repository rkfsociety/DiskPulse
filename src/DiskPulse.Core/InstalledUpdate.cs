using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace PulseInstallation;

public static class InstalledUpdate
{
    public static bool IsInstalled(string appId)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var key = Registry.CurrentUser.OpenSubKey(
            $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{{{appId}}}_is1");
        var command = (key?.GetValue("UninstallString") as string)?.Trim().Trim('"');
        var directory = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.IsNullOrEmpty(command) && Path.IsPathFullyQualified(command) &&
            string.Equals(Path.GetDirectoryName(command), directory, StringComparison.OrdinalIgnoreCase))
        {
            if (!File.Exists(command)) throw new IOException("Деинсталлятор Inno Setup отсутствует.");
            return true;
        }
        if (File.Exists(Path.Combine(directory, "pcpulse-install.ini")) || File.Exists(Path.Combine(directory, "netpulse-install.ini")) ||
            Directory.EnumerateFiles(directory, "unins*.dat").Any())
            throw new IOException("Регистрация Inno Setup не соответствует каталогу приложения.");
        return false;
    }

    public static void Start(string product, string appId, string setup, string executable, Version version)
    {
        if (!OperatingSystem.IsWindows() || !IsInstalled(appId))
            throw new InvalidOperationException("Установка Inno Setup не найдена.");
        var work = Path.Combine(Path.GetTempPath(), product + "-updater-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var script = Path.Combine(work, "installed-update.ps1");
            using var stream = typeof(InstalledUpdate).Assembly.GetManifestResourceStream("Pulse.InstalledUpdate.ps1")
                ?? throw new IOException("Помощник обновления отсутствует.");
            using var reader = new StreamReader(stream);
            File.WriteAllText(script, reader.ReadToEnd(), new UTF8Encoding(true));
            var info = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "WindowsPowerShell", "v1.0", "powershell.exe"),
                UseShellExecute = false, CreateNoWindow = true
            };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                "-Product", product, "-AppId", appId, "-SetupName", setup, "-Executable", executable,
                "-Version", version.ToString(3), "-ParentId", Environment.ProcessId.ToString(),
                "-TargetDirectory", AppContext.BaseDirectory })
                info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new IOException("Не удалось запустить обновление.");
            if (process.WaitForExit(500)) throw new IOException("Помощник обновления завершился преждевременно.");
        }
        catch { Directory.Delete(work, true); throw; }
    }
}
