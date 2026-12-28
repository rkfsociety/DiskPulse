using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cleaner;
using Cleaner.App;
using DiskPulse.PulseModule;
using DiskPulse.PulseModule.Views;
using PCPulse.Contracts;

namespace DiskPulse.UiSmoke;

// Separate executable: no production startup switch, no real volume/device reads.
// Exercises the actual compiled index control with injected delegates in a visible
// Avalonia desktop window; the surrounding host is only a disposable frame.
internal static class Program
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(8);
    private static readonly VolumeInventoryEntry Volume = new(
        @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\", [@"T:\"],
        "Synthetic volume", "NTFS", VolumeInventoryKind.Fixed, VolumeInventoryAvailability.Available,
        1000, 500, 500, null);
    private static readonly VolumeFileIndexDescriptor Descriptor = new(Key(), 135,
        VolumeTraversalEndReason.Exhausted, true, DateTimeOffset.UtcNow)
    { SnapshotChecksum = new string('A', 64), SkippedExcludedDirectories = 0 };

    [STAThread]
    public static int Main(string[] args)
    {
        bool hostedSmall = args.Length == 1 && args[0] == "--hosted-small";
        if (args.Length != 0 && !hostedSmall) return 2;
        if (hostedSmall) Console.WriteLine("Hosted-small fallback is 1000x700 only: NOT the full requested display sizes.");
        if (!OperatingSystem.IsWindows() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            Console.Error.WriteLine("UI fixture requires an X11 DISPLAY (use xvfb-run); no GUI result.");
            return 2;
        }
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace().SetupWithoutStarting();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var completed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    var modes = hostedSmall
                        ? new[] { (Width: 1000, Height: 700, Embedded: false), (Width: 1000, Height: 700, Embedded: true) }
                        : new[] { (Width: 1280, Height: 720, Embedded: false), (Width: 1920, Height: 1080, Embedded: true) };
                    foreach (var culture in new[] { "ru-RU", "en-US" })
                    foreach (var mode in modes)
                        await Run(culture, mode.Width, mode.Height, mode.Embedded, timeout.Token);
                    Console.WriteLine(hostedSmall ? "All four hosted-small 1000x700 synthetic UI scenarios passed, not full-sized or installed-host validation." : "All four visible synthetic index-panel UI scenarios passed. Not an installed host or hardware validation.");
                    completed.TrySetResult(0);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"UI fixture failed: {ex}");
                    completed.TrySetResult(1);
                }
                finally { timeout.Cancel(); }
            });
            try { Dispatcher.UIThread.MainLoop(timeout.Token); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            return completed.Task.IsCompletedSuccessfully ? completed.Task.Result : 3;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"UI platform initialization failed: {ex}");
            return 1;
        }
    }

    private static string Key()
    {
        if (!VolumeCapacityHistoryService.TryGetVolumeKey(Volume, out string key))
            throw new InvalidOperationException("Synthetic stable GUID invalid.");
        return key;
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Ui(Action action) =>
        await Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Background);

    private static async Task<T> Ui<T>(Func<T> action) =>
        await Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Background);

    private static async Task Wait(Func<bool> condition, string label, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < StepTimeout)
        {
            token.ThrowIfCancellationRequested();
            if (await Ui(condition)) return;
            await Task.Delay(20, token);
        }
        throw new TimeoutException(label);
    }

    private static T Field<T>(Control panel, string name) where T : class =>
        panel.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(panel) as T
        ?? throw new InvalidOperationException($"Actual panel field not found: {name}");

    private static bool Busy(Control panel) =>
        (bool)(panel.GetType().GetProperty("IsBusy")?.GetValue(panel)
            ?? throw new InvalidOperationException("Actual panel IsBusy missing."));

    private static void Bind(Control panel) =>
        (panel.GetType().GetMethod("BindSelection") ?? throw new InvalidOperationException("Actual panel BindSelection missing."))
            .Invoke(panel, [Volume, @"T:\", true]);

    private static void DisposePanel(Control panel) =>
        (panel.GetType().GetMethod("DisposeResources") ?? throw new InvalidOperationException("Actual panel DisposeResources missing."))
            .Invoke(panel, null);

    private static void Click(Button button)
    {
        Ensure(button.IsEnabled && button.IsVisible && TopLevel.GetTopLevel(button) is not null &&
            button.Bounds.Width > 0 && button.Bounds.Height > 0, $"Fixture button is not available: {button.Content}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task Run(string cultureName, int width, int height, bool embedded, CancellationToken token)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        var fake = new SyntheticSource();
        var dialogs = new FixtureDialogs();
        var admission = new ModuleOperationAdmission();
        Control? panel = null;
        Window? window = null;
        Button? otherTab = null, indexTab = null;
        ContentControl? pageHost = null;
        Control? indexPage = null;
        try
        {
            await Ui(() =>
            {
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;
                panel = CreatePanel(fake, dialogs, admission);
                Bind(panel);
                ((Expander)((UserControl)panel).Content!).IsExpanded = true;
                indexPage = new ScrollViewer
                {
                    Content = panel, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
                };
                pageHost = new ContentControl { Content = indexPage, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
                otherTab = new Button { Content = "Other synthetic page", Margin = new Thickness(4) };
                indexTab = new Button { Content = "Index panel", Margin = new Thickness(4) };
                var nav = new StackPanel
                { Orientation = embedded ? Orientation.Horizontal : Orientation.Vertical, Spacing = 4 };
                nav.Children.Add(indexTab); nav.Children.Add(otherTab);
                indexTab.Click += (_, _) => pageHost.Content = indexPage;
                otherTab.Click += (_, _) => pageHost.Content = new TextBlock { Text = "Synthetic unrelated page" };
                var layout = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions(embedded ? "*" : "180,*"),
                    RowDefinitions = new RowDefinitions(embedded ? "Auto,*" : "*")
                };
                layout.Children.Add(nav);
                if (embedded) Grid.SetRow(pageHost, 1); else Grid.SetColumn(pageHost, 1);
                layout.Children.Add(pageHost);
                window = new Window
                {
                    Title = "DiskPulse synthetic UI fixture",
                    Width = width, Height = height, SizeToContent = SizeToContent.Manual,
                    CanResize = false, Content = layout
                };
                window.Show();
            });
            await Wait(() => window!.IsVisible && TopLevel.GetTopLevel(panel!) == window &&
                panel!.Bounds.Width > 0 && panel.Bounds.Height > 0, "Visible index panel layout", token);
            await Ui(() =>
            {
                var size = window!.ClientSize;
                Ensure(size.Width >= width - 2 && size.Height >= height - 2,
                    $"Requested {width}x{height}, actual client {size.Width}x{size.Height}; display is too small.");
                string findLabel = Convert.ToString(Field<Button>(panel!, "_find").Content, CultureInfo.CurrentUICulture) ?? "";
                Ensure(findLabel == (cultureName.StartsWith("ru") ? "Найти в снимке" : "Search snapshot"), "Unexpected locale label");
                Ensure(Field<Button>(panel!, "_find").Focus(), "Search button could not receive focus");
                Console.WriteLine($"Visible client {size.Width}x{size.Height}, {cultureName}, {(embedded ? "embedded-style frame" : "standalone-style frame")}");
                Click(Field<Button>(panel!, "_find"));
            });
            await Wait(() => !Busy(panel!) && Field<Button>(panel!, "_next").IsEnabled, "Search first page", token);
            await Ui(() =>
            {
                Ensure(fake.SearchOffsets.SequenceEqual(new[] { 0 }), "Initial search offset");
                Click(Field<Button>(panel!, "_next"));
            });
            await Wait(() => !Busy(panel!) && Field<Button>(panel!, "_previous").IsEnabled &&
                !Field<Button>(panel!, "_next").IsEnabled, "Search second page", token);
            await Ui(() =>
            {
                Ensure(fake.SearchOffsets.SequenceEqual(new[] { 0, 100 }), "Second page offset");
                Ensure(Field<StackPanel>(panel!, "_rows").Children.Count == 30, "Second page rows");
                fake.HeldSearch = new TaskCompletionSource<VolumeFileIndexSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                Click(Field<Button>(panel!, "_find"));
            });
            await Wait(() => admission.AnalysisActive && fake.LastSearchToken.CanBeCanceled, "In-flight retained search", token);
            await Ui(() =>
            {
                Click(otherTab!);
                Ensure(!fake.LastSearchToken.IsCancellationRequested, "Confirmed query was cancelled by navigation");
                fake.HeldSearch!.SetResult(fake.Page(0));
            });
            await Wait(() => !Busy(panel!) && !admission.AnalysisActive, "Background search finished off tab", token);
            await Ui(() =>
            {
                fake.HeldSearch = null;
                Click(indexTab!);
            });
            await Wait(() => TopLevel.GetTopLevel(panel!) == window && Field<Button>(panel!, "_next").IsEnabled,
                "Retained result after return", token);
            await Ui(() =>
            {
                Ensure(fake.SearchOffsets.Count == 3, "Navigation unexpectedly repeated search");
                Click(Field<Button>(panel!, "_build"));
            });
            await Wait(() => dialogs.Pending is not null, "Pending snapshot confirmation", token);
            await Ui(() => Click(otherTab!));
            await Wait(() => dialogs.LastToken.IsCancellationRequested && !Busy(panel!) && !admission.AnalysisActive,
                "Unconfirmed request cancelled on navigation", token);
            await Ui(() =>
            {
                Ensure(fake.SaveCalls == 0, "Unconfirmed action called save");
                Click(indexTab!);
            });
            await Wait(() => Field<Button>(panel!, "_build").IsEnabled, "Return to index after cancelled confirmation", token);
            await Ui(() => Click(Field<Button>(panel!, "_build")));
            await Wait(() => dialogs.Confirmations == 2 && dialogs.Pending is not null, "Second explicit confirmation", token);
            await Ui(() => dialogs.Pending!.TrySetResult(true));
            await Wait(() => !Busy(panel!) && fake.SaveCalls == 1, "Confirmed fixture save", token);
            await Ui(() => Click(Field<Button>(panel!, "_browseRoot")));
            await Wait(() => !Busy(panel!) && fake.BrowsePaths.Count == 1, "Browse root", token);
            await Ui(() =>
            {
                var tableButton = Field<StackPanel>(panel!, "_rows").GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => b.Content is Grid && b.GetVisualDescendants().OfType<TextBlock>()
                        .Any(t => t.Text == "assets"));
                Ensure(tableButton is not null, "Expected real table folder button not in visual tree");
                Click(tableButton!);
            });
            await Wait(() => !Busy(panel!) && fake.BrowsePaths.Count == 2, "Browse selected folder", token);
            await Ui(() => Ensure(fake.BrowsePaths.SequenceEqual(new[] { "", "assets" }), "Folder transition ignored selected path"));
            await Ui(() =>
            {
                var history = Field<StackPanel>(panel!, "_folderNavigation").Children.OfType<Expander>().Single();
                history.IsExpanded = true;
            });
            await Wait(() => Field<Button>(panel!, "_folderHistoryRecord").IsEnabled &&
                Field<Button>(panel!, "_folderHistoryRecord").Bounds.Width > 0, "Folder history action layout", token);
            await Ui(() => Click(Field<Button>(panel!, "_folderHistoryRecord")));
            await Wait(() => dialogs.Confirmations == 3 && dialogs.Pending is not null, "Folder history confirmation", token);
            await Ui(() => dialogs.Pending!.TrySetResult(true));
            await Wait(() => !Busy(panel!) && fake.HistoryRecords == 1, "Record synthetic folder history", token);
            await Wait(() => Field<StackPanel>(panel!, "_rows").GetVisualDescendants()
                .Any(v => v.GetType().Name == "FolderHistoryChart" && v.Bounds.Width > 0),
                "Actual history chart control laid out", token);
            await Ui(() =>
            {
                var picker = Field<ComboBox>(panel!, "_historyPicker");
                // Two saved path labels: assets then old, both on this volume.
                Ensure(picker.SelectedIndex == 0, "Expected selected asset history");
                picker.SelectedIndex = 1;
            });
            await Wait(() => !Busy(panel!) && fake.HistoryReads.SequenceEqual(new[] { "old" }),
                "Select previous folder history", token);
            await Ui(() => Ensure(fake.SaveCalls == 1, "History unexpectedly replaced the file snapshot"));

            await Ui(() =>
            {
                fake.HeldSearch = new TaskCompletionSource<VolumeFileIndexSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                Click(Field<Button>(panel!, "_find"));
            });
            await Wait(() => admission.AnalysisActive && Field<Button>(panel!, "_cancel").IsEnabled, "Cancelable query", token);
            await Ui(() => Click(Field<Button>(panel!, "_cancel")));
            await Wait(() => fake.LastSearchToken.IsCancellationRequested && !Busy(panel!) && !admission.AnalysisActive,
                "Explicit cancel releases operation", token);
            Console.WriteLine($"PASS {cultureName} {width}x{height}: layout, focus, paging, navigation, retained query, confirmation cancellation/acceptance, folder browse, history/graph and cancellation");
        }
        finally
        {
            await Ui(() =>
            {
                if (panel is not null) DisposePanel(panel);
                window?.Close();
            });
        }
    }

    private static Control CreatePanel(SyntheticSource fake, FixtureDialogs dialogs, ModuleOperationAdmission admission)
    {
        // Reflection deliberately tests the actual compiled internal control, without
        // making production internals public or shipping a special startup path.
        var type = typeof(DiskPulseModule).Assembly.GetType("DiskPulse.PulseModule.Views.VolumeFileIndexPanel", throwOnError: true)!;
        object[] args =
        [
            dialogs, admission,
            (Func<VolumeInventoryEntry, string, VolumeFileIndexLimits, CancellationToken, Task<VolumeFileIndexWriteResult>>)fake.Save,
            (Func<VolumeInventoryEntry, string, string, VolumeFileIndexSearchFilter, int, int, CancellationToken, Task<VolumeFileIndexSearchResult>>)fake.Search,
            (Func<VolumeInventoryEntry, string, string, int, int, CancellationToken, Task<VolumeFileIndexBrowseResult>>)fake.Browse,
            (Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexSizeCandidateResult>>)((_, _, _) => Unexpected<VolumeFileIndexSizeCandidateResult>()),
            (Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexLargestFilesResult>>)((_, _, _) => Unexpected<VolumeFileIndexLargestFilesResult>()),
            (Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexCategoryResult>>)((_, _, _) => Unexpected<VolumeFileIndexCategoryResult>()),
            (Func<VolumeInventoryEntry, string, VolumeFileClass, int, int, CancellationToken, Task<VolumeFileIndexSearchResult>>)((_, _, _, _, _, _) => Unexpected<VolumeFileIndexSearchResult>()),
            (Func<VolumeInventoryEntry, string, long, int, int, CancellationToken, Task<VolumeFileIndexSearchResult>>)((_, _, _, _, _, _) => Unexpected<VolumeFileIndexSearchResult>()),
            (Func<CancellationToken, Task<string>>)(_ => Unexpected<string>()),
            (Func<VolumeInventoryEntry, string, CancellationToken, Task<VolumeFileIndexWriteResult>>)((_, _, _) => Unexpected<VolumeFileIndexWriteResult>()),
            (Func<VolumeInventoryEntry, string, int, CancellationToken, Task<VolumeFileIndexComparison>>)((_, _, _, _) => Unexpected<VolumeFileIndexComparison>()),
            (Func<VolumeInventoryEntry, string, string, CancellationToken, Task<VolumeFolderHistoryResult>>)fake.ReadHistory,
            (Func<VolumeInventoryEntry, string, string, VolumeFileIndexDescriptor, VolumeFolderHistorySettings, CancellationToken, Task<VolumeFolderHistoryResult>>)fake.RecordHistory
        ];
        return Activator.CreateInstance(type, args) as Control
            ?? throw new InvalidOperationException("Actual index panel constructor failed.");
    }

    private static Task<T> Unexpected<T>() =>
        Task.FromException<T>(new InvalidOperationException("Unexpected operation in synthetic UI fixture. No live fallback."));

    private sealed class SyntheticSource
    {
        public List<int> SearchOffsets { get; } = [];
        public List<string> BrowsePaths { get; } = [];
        public CancellationToken LastSearchToken { get; private set; }
        public TaskCompletionSource<VolumeFileIndexSearchResult>? HeldSearch { get; set; }
        public int SaveCalls { get; private set; }
        public int HistoryRecords { get; private set; }
        public List<string> HistoryReads { get; } = [];

        public Task<VolumeFileIndexWriteResult> Save(VolumeInventoryEntry volume, string mount,
            VolumeFileIndexLimits limits, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            SaveCalls++;
            return Task.FromResult(new VolumeFileIndexWriteResult(VolumeFileIndexStatus.SavedComplete, Descriptor));
        }

        public VolumeFileIndexSearchResult Page(int offset) =>
            new(VolumeFileIndexStatus.AvailableComplete, Descriptor,
                Enumerable.Range(offset, Math.Min(100, 130 - offset)).Select(i =>
                    new VolumeFileIndexEntry($"fixture/item-{i:000}.dat", VolumeTraversalEntryKind.File, i + 1)).ToArray(), 130)
            { Offset = offset };

        public Task<VolumeFileIndexSearchResult> Search(VolumeInventoryEntry volume, string mount, string query,
            VolumeFileIndexSearchFilter filter, int offset, int pageSize, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Ensure(pageSize == 100, "Unexpected page size");
            SearchOffsets.Add(offset);
            LastSearchToken = token;
            return HeldSearch is { } held ? held.Task.WaitAsync(token) : Task.FromResult(Page(offset));
        }
        public Task<VolumeFileIndexBrowseResult> Browse(VolumeInventoryEntry volume, string mount, string folder,
            int offset, int pageSize, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            BrowsePaths.Add(folder);
            VolumeFileIndexBrowseResult page = folder switch
            {
                "" => new(VolumeFileIndexStatus.AvailableComplete, Descriptor, "",
                    [new("assets", VolumeTraversalEntryKind.Directory, null),
                     new("root.bin", VolumeTraversalEntryKind.File, 2)], 2, 0, 1, 1, 2)
                    { RecursiveObservedFiles = 2, RecursiveObservedDirectories = 1, RecursiveObservedLogicalBytes = 14,
                      ChildFolders = [new("assets", false, 1, 0, 12)] },
                "assets" => new(VolumeFileIndexStatus.AvailableComplete, Descriptor, "assets",
                    [new("assets/item.bin", VolumeTraversalEntryKind.File, 12)], 1, 0, 1, 0, 12)
                    { RecursiveObservedFiles = 1, RecursiveObservedDirectories = 0, RecursiveObservedLogicalBytes = 12 },
                _ => throw new InvalidOperationException($"Unexpected synthetic folder {folder}")
            };
            return Task.FromResult(page);
        }

        private static VolumeFolderHistoryResult History(string folder, bool recorded) =>
            new(VolumeFileIndexStatus.AvailableComplete, new(30, 512),
                [new(Descriptor.VolumeKey, folder, new string('B', 64), Descriptor.SavedAtUtc.AddDays(-1), true, 1, 0, 4),
                 new(Descriptor.VolumeKey, folder, Descriptor.SnapshotChecksum!, Descriptor.SavedAtUtc, true, 1, 0, 12)],
                ["assets", "old"], recorded);

        public Task<VolumeFolderHistoryResult> RecordHistory(VolumeInventoryEntry volume, string mount, string folder,
            VolumeFileIndexDescriptor snapshot, VolumeFolderHistorySettings settings, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Ensure(folder == "assets" && snapshot == Descriptor && settings.IsValid, "History record did not use selected snapshot");
            HistoryRecords++;
            return Task.FromResult(History(folder, true));
        }

        public Task<VolumeFolderHistoryResult> ReadHistory(VolumeInventoryEntry volume, string mount, string folder,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            HistoryReads.Add(folder);
            return Task.FromResult(History(folder, false));
        }
    }

    private sealed class FixtureDialogs : IPulseDialogService
    {
        public TaskCompletionSource<bool>? Pending { get; private set; }
        public CancellationToken LastToken { get; private set; }
        public int Confirmations { get; private set; }
        public Task ShowInfoAsync(string title, string message, CancellationToken ct = default) => Unexpected<object>();
        public Task ShowErrorAsync(string title, string message, CancellationToken ct = default) => Unexpected<object>();
        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "Continue",
            string cancelText = "Cancel", bool isDestructive = false, CancellationToken ct = default)
        {
            Confirmations++;
            LastToken = ct;
            Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return Pending.Task.WaitAsync(ct);
        }
    }
}
