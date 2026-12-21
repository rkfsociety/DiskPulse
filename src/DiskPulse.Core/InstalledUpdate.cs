using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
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

    private static async Task DownloadSetupAsync(string product, string setup, Version version, string destination,
        IProgress<(long Bytes, long? Total)>? progress)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PulseFam-Updater/1.0");
        string tag = "v" + version.ToString(3);
        string root = $"https://github.com/rkfsociety/{product}/releases/download/{tag}/";
        using var release = JsonDocument.Parse(await client.GetStringAsync(
            $"https://api.github.com/repos/rkfsociety/{product}/releases/tags/{tag}").ConfigureAwait(false));
        var asset = release.RootElement.GetProperty("assets").EnumerateArray()
            .Single(a => a.GetProperty("name").GetString() == setup);
        if (asset.GetProperty("browser_download_url").GetString() != root + setup)
            throw new InvalidDataException("Некорректный адрес установщика.");
        string? digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
        string expected;
        if (digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            expected = digest[7..];
        else
        {
            bool hasSidecar = release.RootElement.GetProperty("assets").EnumerateArray()
                .Any(a => a.GetProperty("name").GetString() == setup + ".sha256");
            string sums = await client.GetStringAsync(root + (hasSidecar ? setup + ".sha256" : "SHA256SUMS.txt")).ConfigureAwait(false);
            expected = sums.Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length > 0 && (hasSidecar && parts.Length == 1 ||
                    parts.Length == 2 && parts[1].TrimStart('*') == setup))
                .Select(parts => parts[0]).Single();
        }
        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
            throw new InvalidDataException("Некорректная контрольная сумма.");
        using var response = await client.GetAsync(root + setup, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        const long limit = 512L * 1024 * 1024;
        long? total = response.Content.Headers.ContentLength;
        if (total > limit) throw new InvalidDataException("Пакет слишком велик.");
        await using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
        {
            byte[] buffer = new byte[81920];
            long bytes = 0, last = 0;
            int count;
            while ((count = await input.ReadAsync(buffer).ConfigureAwait(false)) != 0)
            {
                if ((bytes += count) > limit) throw new InvalidDataException("Пакет слишком велик.");
                await output.WriteAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
                long now = Environment.TickCount64;
                if (now - last >= 200) { progress?.Report((bytes, total)); last = now; }
            }
            progress?.Report((bytes, total));
        }
        await using var file = File.OpenRead(destination);
        string actual = Convert.ToHexString(await SHA256.HashDataAsync(file).ConfigureAwait(false));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Контрольная сумма SHA-256 не совпала.");
    }

    public static async Task StartAsync(string product, string appId, string setup, string executable, Version version,
        IProgress<(long Bytes, long? Total)>? progress = null, string? preparedPath = null)
    {
        if (!OperatingSystem.IsWindows() || !IsInstalled(appId))
            throw new InvalidOperationException("Установка Inno Setup не найдена.");
        var work = Path.Combine(Path.GetTempPath(), product + "-updater-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var payload = Path.Combine(work, setup);
            if (preparedPath is null)
                await DownloadSetupAsync(product, setup, version, payload, progress).ConfigureAwait(false);
            else
                await Task.Run(() => File.Copy(preparedPath, payload)).ConfigureAwait(false);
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
                "-TargetDirectory", AppContext.BaseDirectory, "-SetupPath", payload })
                info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new IOException("Не удалось запустить обновление.");
            await Task.Delay(500).ConfigureAwait(false);
            if (process.HasExited) throw new IOException("Помощник обновления завершился преждевременно.");
        }
        catch { Directory.Delete(work, true); throw; }
    }
}
