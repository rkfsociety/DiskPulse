namespace Cleaner;

internal enum LinuxUpdateSource
{
    UserInstallation,
    SystemInstallation,
    Flatpak,
    AppImage,
    Portable
}

internal static class LinuxUpdateSources
{
    internal static LinuxUpdateSource Detect(string executable, string home, bool flatpak, bool appImage)
    {
        if (flatpak) return LinuxUpdateSource.Flatpak;
        if (appImage) return LinuxUpdateSource.AppImage;
        var path = Path.GetFullPath(executable);
        var userDirectory = Path.Combine(home, ".local", "share", "diskpulse");
        if (string.Equals(path, Path.Combine(userDirectory, "DiskPulse"), StringComparison.Ordinal))
            return LinuxUpdateSource.UserInstallation;
        if (path.StartsWith("/usr/", StringComparison.Ordinal) || path.StartsWith("/opt/", StringComparison.Ordinal))
            return LinuxUpdateSource.SystemInstallation;
        return LinuxUpdateSource.Portable;
    }

    internal static string Instructions()
    {
        var source = Detect(Environment.ProcessPath ?? "/", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            File.Exists("/.flatpak-info"), !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APPIMAGE")));
        return source switch
        {
            LinuxUpdateSource.UserInstallation => "Скачайте архив для своей архитектуры, проверьте SHA-256 и запустите install.sh из распакованного архива.",
            LinuxUpdateSource.SystemInstallation => "Для системной установки используйте пакетный менеджер, которым установлено приложение. Автоматическая замена системных файлов отключена.",
            LinuxUpdateSource.Flatpak => "Обновите приложение через Flatpak или менеджер приложений.",
            LinuxUpdateSource.AppImage => "Обновите AppImage способом, предусмотренным его поставщиком.",
            _ => "Скачайте архив для своей архитектуры, проверьте SHA-256 и распакуйте оба файла DiskPulse и DiskPulse.Helper в новый каталог."
        };
    }
}
