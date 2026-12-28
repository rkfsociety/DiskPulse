using Cleaner;
using DiskPulse.PulseModule.Views;
using Xunit;

namespace Cleaner.Tests;

/// <summary>Pure eligibility and structural checks; no Avalonia runtime or real volume scan.</summary>
public sealed class VolumeAnalysisViewContractTests
{
    private static VolumeInventoryEntry Entry(
        string[] mounts, VolumeInventoryKind kind, VolumeInventoryAvailability availability,
        string? source = null, string? fs = "ntfs") =>
        new("synthetic", mounts, "test", fs, kind, availability, 100, 50, 50, source);

    [Fact]
    public void WindowsSelector_AcceptsOnlyExplicitReadyLocalDriveLetterRoot()
    {
        var local = Entry(["C:\\", "C:\\mounted\\"], VolumeInventoryKind.Fixed, VolumeInventoryAvailability.Available);
        Assert.True(VolumeAnalysisView.IsEligibleMount(local, "c:\\", windows: true));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local, "C:\\mounted\\", windows: true));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local, "D:\\", windows: true));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local, "C:", windows: true));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local, "\\\\host\\share\\", windows: true));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local with { Kind = VolumeInventoryKind.Network }, "C:\\", windows: true));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local with { Availability = VolumeInventoryAvailability.Partial }, "C:\\", windows: true));
    }

    [Fact]
    public void LinuxSelector_RequiresAvailableLocalBlockSourceWithoutGuessingKind()
    {
        var local = Entry(["/", "/mnt/disk"], VolumeInventoryKind.Unknown, VolumeInventoryAvailability.Available,
            "/dev/sda1", "ext4");
        Assert.True(VolumeAnalysisView.IsEligibleMount(local, "/", windows: false));
        Assert.True(VolumeAnalysisView.IsEligibleMount(local, "/mnt/disk", windows: false));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local, "/mnt/disk/../other", windows: false));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local, "/unlisted", windows: false));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local with { Source = "host:/share", FileSystem = "nfs" }, "/", windows: false));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local with { FileSystem = "fuse.sshfs" }, "/", windows: false));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local with { Source = null }, "/", windows: false));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local with { Kind = VolumeInventoryKind.Network }, "/", windows: false));
        Assert.False(VolumeAnalysisView.IsEligibleMount(local with { Availability = VolumeInventoryAvailability.Unknown }, "/", windows: false));
    }

    [Fact]
    public void TopFolderFilter_MatchesExactComponentNotPrefix()
    {
        char separator = Path.DirectorySeparatorChar;
        Assert.True(VolumeAnalysisView.IsFileInTopFolder($"data{separator}one.txt", "data"));
        Assert.True(VolumeAnalysisView.IsFileInTopFolder($"data{separator}sub{separator}two.txt", "data"));
        Assert.False(VolumeAnalysisView.IsFileInTopFolder($"database{separator}one.txt", "data"));
        Assert.False(VolumeAnalysisView.IsFileInTopFolder("data", "data"));
        var source = Source();
        Assert.Contains("treemap.SelectionChanged += ApplyFolder;", source);
        Assert.Contains("treemap.SetSelection(path, notify: false)", source);
        Assert.Contains("From overall top 100:", source);
    }

    [Fact]
    public void FilterTopFiles_CombinesFolderSearchAndStableSorting()
    {
        char separator = Path.DirectorySeparatorChar;
        VolumeAnalysisFile[] items =
        [
            new($"data{separator}B.log", 10), new($"data{separator}a.LOG", 10),
            new($"data{separator}small.log", 2), new($"database{separator}big.log", 99),
            new($"data{separator}pic.png", 50)
        ];
        var result = VolumeAnalysisView.FilterTopFiles(items, "data", " .log ", 1);
        Assert.Equal(new[] { $"data{separator}small.log", $"data{separator}B.log", $"data{separator}a.LOG" }, result.Select(item => item.RelativePath));
        Assert.Equal(3, VolumeAnalysisView.FilterTopFiles(items, "data", ".log", 2).Count);
        Assert.Single(VolumeAnalysisView.FilterTopFiles(items, "database", ".log", 0));
        Assert.Empty(VolumeAnalysisView.FilterTopFiles(items, "data", "missing", 0));
    }

    [Fact]
    public void FilterTopFiles_CategoryCombinesWithFolderAndSearch()
    {
        VolumeAnalysisFile[] items =
        [
            new(Path.Combine("project", "main.cs"), 20, VolumeFileClass.SourceCode),
            new(Path.Combine("project", "readme.md"), 10, VolumeFileClass.Documents),
            new(Path.Combine("other", "main.cs"), 100, VolumeFileClass.SourceCode),
            new(Path.Combine("project", "other.cs"), 50, VolumeFileClass.SourceCode)
        ];
        Assert.Equal(Path.Combine("project", "main.cs"), Assert.Single(
            VolumeAnalysisView.FilterTopFiles(items, "project", "main", 0, VolumeFileClass.SourceCode)).RelativePath);
        Assert.Equal(2, VolumeAnalysisView.FilterTopFiles(items, "project", ".cs", 0, VolumeFileClass.SourceCode).Count);
        Assert.Empty(VolumeAnalysisView.FilterTopFiles(items, "project", ".cs", 0, VolumeFileClass.CadModel));
    }

    private static string Source()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !System.IO.File.Exists(Path.Combine(directory.FullName, "DiskPulse.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return System.IO.File.ReadAllText(Path.Combine(directory!.FullName, "src", "DiskPulse.PulseModule", "Views", "VolumeAnalysisView.cs"));
    }

    [Theory]
    [InlineData(0, 250_000L, 64L)]
    [InlineData(1, 1_000_000L, 128L)]
    public void IndexPreset_UsesExplicitBoundedLimits(int selection, long records, long mib)
    {
        var limits = Assert.IsType<VolumeFileIndexLimits>(VolumeFileIndexLimits.ForPreset((VolumeFileIndexPreset)selection));
        Assert.Equal(records, limits.MaxRecords);
        Assert.Equal(mib * 1024 * 1024, limits.MaxBytes);
        Assert.Equal(4096, limits.MaxRelativePathBytes);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void IndexPreset_RejectsUnknownSelection(int selection)
    {
        Assert.Null(VolumeFileIndexLimits.ForPreset((VolumeFileIndexPreset)selection));
    }

    [Fact]
    public void PersistentIndex_RequiresSeparateConfirmedUserActionAndLocalHostPath()
    {
        string source = Source();
        Assert.Contains("Path.Combine(dataDirectory, \"file-index\")", source);
        Assert.Contains("OperatingSystem.IsWindows() && hostContext is not null", source);
        Assert.Contains("consentToPersistRelativePaths: true, indexLimits: limits", source);
        Assert.Contains("ClearAsync(confirmed: true", source);
        Assert.Contains("_indexPanel?.IsBusy != true", source);
        Assert.Contains("_indexPanel?.DisposeResources()", source);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !System.IO.File.Exists(Path.Combine(root.FullName, "DiskPulse.sln")))
            root = root.Parent;
        Assert.NotNull(root);
        string panel = System.IO.File.ReadAllText(Path.Combine(root!.FullName, "src", "DiskPulse.PulseModule", "Views", "VolumeFileIndexPanel.cs"));
        Assert.Contains("_build.Click += (_, _) => _ = CreateSnapshotAsync()", panel);
        Assert.Contains("_preset.SelectedIndex = 0", panel);
        Assert.Contains("_preset.IsEnabled = CanSelect", panel);
        Assert.Contains("VolumeFileIndexLimits.ForPreset((VolumeFileIndexPreset)_preset.SelectedIndex) is not { } limits", panel);
        Assert.Contains("_save(volume, mount, limits, cts.Token)", panel);
        Assert.Contains("_find.Click += (_, _) => _ = SearchAsync(0", panel);
        Assert.Contains("_searchFilter.SelectedIndex = 0", panel);
        Assert.Contains("_searchFilter.IsEnabled = CanSelect", panel);
        Assert.Contains("CurrentSearchFilter == _lastSearchFilter", panel);
        Assert.Contains("CurrentSearchFilter != _lastSearchFilter", panel);
        Assert.Contains("SearchAsync(offset, _lastQuery, _lastSearchFilter, _descriptor)", panel);
        Assert.Contains("_search(volume, mount, query, selectedFilter, offset, PageSize, cts.Token)", panel);
        Assert.Contains("SearchVolumeFilteredAsync(volume, mount, query, filter", source);
        Assert.Contains("_clearIndex.Click += (_, _) => _ = ClearSnapshotAsync()", panel);
        Assert.Contains("_pin.Click += (_, _) => _ = PinBaselineAsync()", panel);
        Assert.Contains("_compare.Click += (_, _) => _ = CompareBaselineAsync()", panel);
        Assert.Contains("_folderHistoryOpen.Click += (_, _) => _ = ShowFolderHistoryAsync", panel);
        Assert.Contains("_folderHistoryRecord.Click += (_, _) => _ = RecordFolderHistoryAsync()", panel);
        Assert.Contains("ReadFolderHistoryVolumeAsync(volume, mount, folder, ct)", source);
        Assert.Contains("RecordFolderHistoryVolumeAsync(volume, mount, folder, snapshot, settings, confirmed: true", source);
        int historyRead = panel.IndexOf("private async Task ShowFolderHistoryAsync(", StringComparison.Ordinal);
        int historyRecord = panel.IndexOf("private async Task RecordFolderHistoryAsync()", StringComparison.Ordinal);
        int historyRender = panel.IndexOf("private void RenderFolderHistory(", StringComparison.Ordinal);
        Assert.True(historyRead > 0 && historyRecord > historyRead && historyRender > historyRecord);
        string recordOperation = panel[historyRecord..historyRender];
        Assert.Contains("_dialogs.ConfirmAsync", recordOperation);
        Assert.Contains("AcceptConfirmation(yes, cts)", recordOperation);
        Assert.Contains("_recordFolderHistory(volume, mount, folder, snapshot, settings, cts.Token)", recordOperation);
        Assert.Contains("CanPublish(cts)", recordOperation);
        Assert.DoesNotContain("_save(", recordOperation);
        Assert.DoesNotContain("_save(", panel[historyRead..historyRecord]);
        Assert.Contains("VolumeFolderHistoryView.Create(result, volumeKey, folder)", panel);
        Assert.Contains("VolumeIndexReviewAdviceView.Create(result, category => _ = ReadCategoryAsync(0, category, snapshot))", panel);

        Assert.Contains("PinBaselineVolumeAsync(volume, mount, confirmed: true", source);
        Assert.Contains("CompareBaselineVolumeAsync(volume, mount, ageDays, ct)", source);
        int comparisonStart = panel.IndexOf("private async Task CompareBaselineAsync()", StringComparison.Ordinal);
        int clearStart = panel.IndexOf("private async Task ClearSnapshotAsync()", StringComparison.Ordinal);
        Assert.True(comparisonStart > 0 && clearStart > comparisonStart);
        string comparison = panel[comparisonStart..clearStart];
        Assert.Contains("_compareBaseline(volume, mount, age, cts.Token)", comparison);
        Assert.Contains("if (!CanPublish(cts)) return;", comparison);
        Assert.Contains("result.CompleteCoverage", comparison);
        Assert.Contains("does not confirm creation or deletion", comparison);
        Assert.DoesNotContain("_save(", comparison);

        Assert.Contains("if (!AcceptConfirmation(yes, cts)) return;", panel);
        Assert.Contains("_lifetime.CanAcceptConfirmation(_active, cts)", panel);
        Assert.Contains("_lifetime.Detach(_awaitingConfirmation ? _active : null)", panel);
        Assert.Contains("_lifetime.CanPublish(_active, cts)", panel);
        Assert.Contains("if (!_lifetime.Dispose(_active)) return;", panel);
        Assert.Contains("L(\"Отмена\", \"Cancel\"), true, cts.Token", panel);
        Assert.Contains("expected != snapshot", panel);
        Assert.Contains("result.Offset != offset", panel);
        Assert.Contains("_browseRoot.Click += (_, _) => _ = BrowseAsync(0, \"\"", panel);
        Assert.Contains("_up.Click += (_, _) => _ = BrowseAsync(0, ParentFolder(_folder), _descriptor)", panel);
        Assert.Contains("open.Click += (_, _) => _ = BrowseAsync(0, item.RelativePath, snapshot)", panel);
        Assert.Contains("result.CanonicalFolderPath", panel);
        Assert.Contains("result.DirectObservedLogicalBytes", panel);
        Assert.Contains("not subtree size", panel);
        Assert.Contains("result.RecursiveObservedFiles", panel);
        Assert.Contains("result.RecursiveObservedDirectories", panel);
        Assert.Contains("result.RecursiveObservedLogicalBytes", panel);
        Assert.Contains("by path, not physical allocation", panel);
        Assert.Contains("partial data", panel);
        Assert.Contains("BrowseVolumeWithChildFoldersAsync(volume, mount, folder", source);
        Assert.Contains("page.ChildFolders.ToLookup", panel);
        Assert.Contains("VolumeFileIndexNavigation.Project(result)", panel);
        Assert.Contains("AddNavigationTree(navigation, result, snapshot)", panel);
        Assert.Contains("AddBrowseTable(result, navigation, snapshot)", panel);
        Assert.Contains("OpenSnapshotFolder(node.RelativePath, snapshot, current)", panel);
        Assert.Contains("OpenSnapshotFolder(entry.RelativePath, snapshot, current)", panel);
        Assert.Contains("OpenSnapshotFolder(path, snapshot, actualFolder)", panel);
        Assert.Contains("navigation?.Children.Any(node => node.IsNavigable && node.RelativePath == path) == true", panel);
        Assert.Contains("string.Equals(_folder, activeFolder, StringComparison.Ordinal)", panel);
        Assert.Contains("_descriptor == snapshot", panel);
        Assert.Contains("child.LogicalBytesByName is long logical", panel);
        Assert.Contains("child.ObservedFiles?.ToString", panel);
        Assert.Contains("childSummary?.Ambiguous != true", panel);
        Assert.Contains("Observed descendants", panel);
        Assert.Contains("VolumeFileIndexStatus.SnapshotChanged", panel);
        Assert.Contains("FindVolumeSizeCandidatesAsync(volume, mount", source);
        Assert.Contains("FindVolumeLargestFilesAsync(volume, mount", source);
        Assert.Contains("FindVolumeCategoriesAsync(volume, mount", source);
        Assert.Contains("ReadVolumeCategoryAsync(volume, mount, category", source);
        Assert.Contains("_categoryGroups.Click += (_, _) => _ = ShowCategoriesAsync()", panel);
        Assert.Contains("_categoryGroups.IsEnabled = CanSelect", panel);
        Assert.Contains("_categories(volume, mount, cts.Token)", panel);
        Assert.Contains("ReadCategoryAsync(0, category.Class, snapshot)", panel);
        Assert.Contains("_categoryPage(volume, mount, category, offset, PageSize, cts.Token)", panel);
        Assert.Contains("ReadCategoryAsync(offset, category, categorySnapshot)", panel);
        Assert.Contains("!_category.HasValue", panel);
        Assert.Contains("_category = null", panel);
        int categoryRead = panel.IndexOf("private async Task ReadCategoryAsync(", StringComparison.Ordinal);
        int largestRead = panel.IndexOf("private async Task ShowLargestFilesAsync()", StringComparison.Ordinal);
        Assert.True(categoryRead > 0 && largestRead > categoryRead);
        string categoryOperation = panel[categoryRead..largestRead];
        Assert.Contains("expected != snapshot", categoryOperation);
        Assert.Contains("result.Offset != offset", categoryOperation);
        Assert.Contains("if (!CanPublish(cts)) return;", categoryOperation);
        Assert.DoesNotContain("_save(", categoryOperation);
        Assert.Contains("_largest.Click += (_, _) => _ = ShowLargestFilesAsync()", panel);
        Assert.Contains("_largest.IsEnabled = CanSelect", panel);
        int largest = panel.IndexOf("private async Task ShowLargestFilesAsync()", StringComparison.Ordinal);
        int groups = panel.IndexOf("private async Task ShowSizeCandidatesAsync()", StringComparison.Ordinal);
        Assert.True(largest > 0 && groups > largest);
        string largestOperation = panel[largest..groups];
        Assert.Contains("_largestFiles(volume, mount, cts.Token)", largestOperation);
        Assert.Contains("if (!CanPublish(cts)) return;", largestOperation);
        Assert.Contains("not physical allocation", largestOperation);
        Assert.Contains("!snapshot.Complete", largestOperation);
        Assert.DoesNotContain("_descriptor = snapshot", largestOperation);
        Assert.DoesNotContain("_save(", largestOperation);
        Assert.Contains("ReadVolumeSameSizeAsync(volume, mount, length", source);
        Assert.Contains("_candidateGroups.Click += (_, _) => _ = ShowSizeCandidatesAsync()", panel);
        Assert.Contains("ReadSameSizeAsync(0, group.LogicalBytes, snapshot)", panel);
        Assert.Contains("expected != snapshot", panel);
        Assert.Contains("not confirmed duplicates", panel);
        Assert.Contains("Other groups are unknown", panel);
        Assert.DoesNotContain("Path.GetFullPath", panel);
        Assert.DoesNotContain("File.Open", panel);
        Assert.Contains("DetachedFromVisualTree", panel);
        Assert.DoesNotContain("Process.Start(", panel);
        Assert.DoesNotContain("File.Delete(", panel);
        Assert.DoesNotContain("HttpClient", panel);
        string integration = System.IO.File.ReadAllText(Path.Combine(root!.FullName, "src", "DiskPulse.Core", "Services", "VolumeFileIndexIntegration.cs"));
        Assert.Contains("StandaloneInstanceLease.InstanceName + \".VolumeAnalysis\"", integration);
        Assert.Contains("cancellationToken).GetAwaiter().GetResult()", integration);
        Assert.Contains("consentToPersistRelativePaths", integration);
        Assert.Contains("ScanExcludingDirectoryAsync", integration);
    }

    [Fact]
    public void RootAllocationSelectionAndFormatDoNotInventWholeDiskUsage()
    {
        var local = Entry(["C:\\"], VolumeInventoryKind.Fixed, VolumeInventoryAvailability.Available) with
        { LogicalId = @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\" };
        Assert.True(VolumeAnalysisView.IsEligibleRootAllocation(local, "C:\\"));
        Assert.False(VolumeAnalysisView.IsEligibleRootAllocation(local with { FileSystem = "exFAT" }, "C:\\"));
        Assert.False(VolumeAnalysisView.IsEligibleRootAllocation(local with { Kind = VolumeInventoryKind.Removable }, "C:\\"));
        Assert.False(VolumeAnalysisView.IsEligibleRootAllocation(local, "D:\\"));
        Assert.False(VolumeAnalysisView.IsEligibleRootAllocation(local with { LogicalId = "synthetic" }, "C:\\"));
        var result = new VolumeRootAllocationResult(VolumeRootAllocationStatus.Observed)
        {
            KnownReportedAllocationBytes = 1024,
            KnownAllocationFiles = 1, UnknownAllocationFiles = 2,
            DirectoryEntriesNotIncluded = 42
        };
        string partial = VolumeAnalysisView.FormatRootAllocation(result);
        Assert.EndsWith("—", partial.Split('\n')[0]);
        Assert.Contains("42", partial);
        string observed = VolumeAnalysisView.FormatRootAllocation(result with
        { CompleteObservedRootFileAllocationBytes = 1024 });
        Assert.DoesNotContain("—", observed.Split('\n')[0]);
    }

    [Fact]
    public void RootAllocationIsAnExplicitSeparateBoundedObservation()
    {
        string source = Source();
        Assert.Contains("_rootAllocation.Click += (_, _) => _ = ObserveRootAllocationAsync()", source);
        int start = source.IndexOf("private async Task ObserveRootAllocationAsync()", StringComparison.Ordinal);
        int format = source.IndexOf("public static string FormatRootAllocation(", StringComparison.Ordinal);
        Assert.True(start > 0 && format > start);
        string operation = source[start..format];
        Assert.Contains("_dialogs.ConfirmAsync", operation);
        Assert.Contains("_lifetime.CanAcceptConfirmation(_activeScan, cts)", operation);
        Assert.Contains("_analysis.ObserveRootFileAllocationAsync(choice.Volume, choice.Path", operation);
        Assert.Contains("explicitConsent: true, cancellationToken: cts.Token", operation);
        Assert.Contains("_lifetime.CanPublish(_activeScan, cts)", operation);
        Assert.Contains("_admission.TryEnterAnalysis()", operation);
        Assert.DoesNotContain("ObserveRootFileAllocationAsync(", source[..start]);
        Assert.Contains("CompleteObservedRootFileAllocationBytes", source);
        Assert.Contains("KnownReportedAllocationBytes", source);
        Assert.Contains("DirectoryEntriesNotIncluded", source);
        Assert.Contains("Not physically unique volume blocks or reclaimable bytes.", source);
    }

    [Fact]
    public void UsnFormatterDoesNotExposeCountsOnIncompleteOrUnchangedIntervals()
    {
        var injected = new VolumeUsnObservedCounts(666, 555, 444, 333, 222, 111);
        string incomplete = VolumeAnalysisView.FormatUsnObservation(
            new(VolumeUsnObservationStatus.AdvancedIncomplete) { Counts = injected }, null);
        string unchanged = VolumeAnalysisView.FormatUsnObservation(
            new(VolumeUsnObservationStatus.CursorUnchanged) { Counts = injected }, null);
        Assert.DoesNotContain("666", incomplete);
        Assert.DoesNotContain("666", unchanged);
        string advanced = VolumeAnalysisView.FormatUsnObservation(
            new(VolumeUsnObservationStatus.Advanced) { Counts = new(7, 1, 2, 3, 4, 5), MoreRecentEventsPossible = true }, null);
        Assert.Contains("7", advanced);
        Assert.Contains("5", advanced);
        Assert.DoesNotContain("666", advanced);
    }

    [Fact]
    public void UsnUiUsesExplicitSessionCheckpointOnlyAndNeverUpdatesIndex()
    {
        string source = Source();
        Assert.Contains("_usnCapture.Click += (_, _) => _ = ObserveUsnAsync(check: false)", source);
        Assert.Contains("_usnCheck.Click += (_, _) => _ = ObserveUsnAsync(check: true)", source);
        Assert.Contains("_usnCheck.IsEnabled = _usnCapture.IsEnabled && _usnCheckpoint is not null", source);
        int start = source.IndexOf("private async Task ObserveUsnAsync(", StringComparison.Ordinal);
        int format = source.IndexOf("public static string FormatUsnObservation(", StringComparison.Ordinal);
        Assert.True(start > 0 && format > start);
        string operation = source[start..format];
        Assert.Contains("_dialogs.ConfirmAsync", operation);
        Assert.Contains("_lifetime.CanAcceptConfirmation(_activeScan, cts)", operation);
        Assert.Contains("_admission.TryEnterAnalysis()", operation);
        Assert.Contains("_usn.CaptureAsync(choice.Volume, choice.Path, explicitConsent: true, token: cts.Token)", operation);
        Assert.Contains("_usn.CheckAsync(choice.Volume, choice.Path, checkpoint!, explicitConsent: true, token: cts.Token)", operation);
        Assert.Contains("VolumeUsnObservationStatus.CheckpointInvalid", operation);
        Assert.Contains("_usnCheckpoint = null", operation);
        Assert.DoesNotContain("BuildFromVolumeAsync", operation);
        Assert.DoesNotContain("AnalyzeAsync", operation);
        Assert.DoesNotContain("_usn.CaptureAsync", source[..start]);
        Assert.DoesNotContain("_usn.CheckAsync", source[..start]);
        Assert.Contains("ResetUsnObservation()", source);
        Assert.Contains("This does not prove that files are unchanged.", source);
        Assert.Contains("Not a count of distinct files; reasons may overlap.", source);
        Assert.Contains("counts are unknown", source);
    }

    [Fact]
    public void TreeAllocationUiRequiresExplicitConsentAndReportsPartialAsUnknown()
    {
        string source = Source();
        Assert.Contains("_treeAllocation.Click += (_, _) => _ = ObserveTreeAllocationAsync()", source);
        Assert.Contains("_treeAllocation.IsEnabled = _rootAllocation.IsEnabled", source);
        int start = source.IndexOf("private async Task ObserveTreeAllocationAsync()", StringComparison.Ordinal);
        int format = source.IndexOf("public static string FormatTreeAllocation(", StringComparison.Ordinal);
        Assert.True(start > 0 && format > start);
        string operation = source[start..format];
        Assert.Contains("_dialogs.ConfirmAsync", operation);
        Assert.Contains("_lifetime.CanAcceptConfirmation(_activeScan, cts)", operation);
        Assert.Contains("_admission.TryEnterAnalysis()", operation);
        Assert.Contains("_treeAllocationService.ObserveAsync(choice.Volume, choice.Path", operation);
        Assert.Contains("explicitConsent: true, token: cts.Token", operation);
        Assert.Contains("_lifetime.CanPublish(_activeScan, cts)", operation);
        Assert.DoesNotContain("ObserveAsync(choice.Volume, choice.Path", source[..start]);
        Assert.DoesNotContain("BuildFromVolumeAsync", operation);
        var partial = new VolumeNtfsTreeAllocationResult(VolumeNtfsTreeAllocationStatus.Partial)
        {
            KnownReportedAllocationBytes = 1024, CompleteObservedRegularFileAllocationBytes = 1024,
            DirectoriesObserved = 42, LimitReached = true
        };
        string text = VolumeAnalysisView.FormatTreeAllocation(partial);
        Assert.EndsWith("—", text.Split('\n')[0]);
        Assert.Contains("42", text);
        string complete = VolumeAnalysisView.FormatTreeAllocation(partial with { Status = VolumeNtfsTreeAllocationStatus.Observed, LimitReached = false });
        Assert.DoesNotContain("—", complete.Split('\n')[0]);
    }

    [Fact]
    public void ManualComparisonUsesSharedModuleAdmissionAndIsDisposedWithAnalysisView()
    {
        string source = Source();
        Assert.Contains("new ManualContentComparisonView(hostContext.Dialogs, _admission)", source);
        Assert.Contains("_manualComparison.BusyChanged += OnIndexBusyChanged", source);
        Assert.Contains("_manualComparison?.IsBusy != true", source);
        Assert.Contains("_manualComparison?.SetCanOperate(idle && _admission.CanAnalyze)", source);
        Assert.Contains("_manualComparison?.DisposeResources()", source);
    }

    [Fact]
    public void AnalysisRequiresStartAndNeverPublishesLateOrCancelledReports()
    {
        string source = Source();
        Assert.Contains("_start.Click += (_, _) => _ = StartAnalysisAsync();", source);
        Assert.Contains("_mounts.SelectedIndex = _preferredMount is null ? -1", source);
        Assert.Contains("if (!Idle || Selected is not { } choice) return;", source);
        int start = source.IndexOf("private async Task StartAnalysisAsync()", StringComparison.Ordinal);
        int render = source.IndexOf("private void RenderResult", StringComparison.Ordinal);
        Assert.True(start > 0 && render > start);
        string operation = source[start..render];
        Assert.Contains("_results.Children.Clear();", operation);
        Assert.Contains("_analysis.AnalyzeAsync(choice.Path, cancellationToken: cts.Token, progress: progress)", operation);
        Assert.Contains("!_lifetime.CanPublish(_activeScan, cts) || generation != _generation", operation);
        Assert.DoesNotContain("_analysis.AnalyzeAsync", source[..start]);
        Assert.Contains("DetachedFromVisualTree", source);
        Assert.Contains("_activeScan?.Cancel();", source);
        Assert.Contains("IsIndeterminate = true", source);
        Assert.Contains("new Progress<VolumeAnalysisProgress>", operation);
        Assert.Contains("_lifetime.CanPublish(_activeScan, cts)", operation);
        Assert.Contains("if (ReferenceEquals(_activeScan, cts)) _activeScan = null;", operation);
        Assert.Contains("_admission.TryEnterAnalysis()", operation);
        Assert.Contains("admission.Dispose();", operation);
        int detach = source.IndexOf("DetachedFromVisualTree +=", StringComparison.Ordinal);
        int dispose = source.IndexOf("public void DisposeResources()", StringComparison.Ordinal);
        Assert.True(detach > 0 && dispose > detach);
        string hidden = source[detach..dispose];
        Assert.Contains("_lifetime.Detach((_awaitingAllocationConfirmation || _awaitingUsnConfirmation || _awaitingTreeAllocationConfirmation) ? _activeScan : null);", hidden);
        Assert.DoesNotContain(".Cancel()", hidden);
        Assert.DoesNotContain("_results.Children.Clear()", hidden);
        Assert.DoesNotContain("ReloadVolumesAsync()", hidden);
        Assert.Contains("if (first) _ = ReloadVolumesAsync();", source);
        Assert.Contains("if (!_lifetime.Dispose(_activeRead, _activeScan)) return;", source);
        Assert.Contains("result.IsPartial", source);
        Assert.Contains("Physical allocation: —", source);
        Assert.Contains("t.SkippedLinksOrOffline", source);
        Assert.DoesNotContain("File.Delete(", source);
        Assert.DoesNotContain("Process.Start(", source);
        Assert.DoesNotContain("HttpClient", source);
        Assert.DoesNotContain("Clipboard", source);
    }
}
