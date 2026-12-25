using Avalonia;
using Cleaner;
using DiskPulse.PulseModule;
using PCPulse.Contracts;

namespace Cleaner.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            // Захват до восстановления обновления, создания окна и подтверждения запуска.
            // Проверенный запуск новым обновлятором может кратко подождать освобождения
            // процесса, который только что завершал сеанс; остальные копии выходят сразу.
            var updateAck = UpdateInstallerService.HasValidStartupAck(args);
            var smokeTest = args.Contains("--startup-smoke-test", StringComparer.OrdinalIgnoreCase);
            using var instance = StandaloneInstanceLease.TryAcquire(StandaloneInstanceLease.InstanceName,
                updateAck ? TimeSpan.FromSeconds(5) : TimeSpan.Zero);
            if (instance is null)
                return updateAck || smokeTest ? 1 : 0;

            if (UpdateInstallerService.RecoverIfNeeded(args)) return 0;
            if (smokeTest) return RunStartupSmokeTest();
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            AppLogService.Write("Критическая ошибка запуска DiskPulse", ex);
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    private static int RunStartupSmokeTest()
    {
        try
        {
            var version = CleanerVersion.Current;
            var dialogs = new SmokeDialogService();
            var directory = Directory.CreateTempSubdirectory("diskpulse-smoke-").FullName;
            var context = new StandaloneHostContext(dialogs, directory);
            var module = new DiskPulseModule(isStandaloneHost: true);

            if (module.Descriptor.Id != "diskpulse" || module.Descriptor.ContractVersion != PulseContractVersion.Current)
            {
                return 2;
            }

            module.InitializeAsync(context).GetAwaiter().GetResult();
            var summary = module.GetSummaryAsync().GetAwaiter().GetResult();
            if (summary is null || string.IsNullOrWhiteSpace(summary.Headline))
            {
                return 3;
            }

            var hasDisplay = OperatingSystem.IsWindows() ||
                             !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                             !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

            if (hasDisplay)
            {
                BuildAvaloniaApp().SetupWithoutStarting();
                var view1 = module.CreateView();
                var view2 = module.CreateView();
                if (!ReferenceEquals(view1, view2))
                {
                    return 4;
                }
            }

            module.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Directory.Delete(directory, recursive: true);
            Console.WriteLine($"DiskPulse startup smoke test OK ({version}, platform={PulseContractVersion.GetCurrentPlatform()})");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Startup smoke test failed: {ex}");
            return 1;
        }
    }

    private sealed class SmokeDialogService : IPulseDialogService
    {
        public Task ShowInfoAsync(string title, string message, CancellationToken ct = default) => Task.CompletedTask;
        public Task ShowErrorAsync(string title, string message, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "Продолжить", string cancelText = "Отмена", bool isDestructive = false, CancellationToken ct = default) => Task.FromResult(false);
    }
}
