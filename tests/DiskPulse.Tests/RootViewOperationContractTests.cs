using System.Xml.Linq;
using Xunit;

namespace Cleaner.Tests;

/// <summary>
/// Структурные регрессии поверхности, не создающие Avalonia UI и не запускающие очистку.
/// Реальное расположение и клики дополнительно проверяются в Windows UI после сборки.
/// </summary>
public sealed class RootViewOperationContractTests
{
    private static string Source(string name)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DiskPulse.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory!.FullName, "src", "DiskPulse.PulseModule", "Views", name));
    }

    private static string Section(string source, string start, string end)
    {
        int begin = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(begin >= 0, $"Не найдено начало {start}");
        int finish = source.IndexOf(end, begin + start.Length, StringComparison.Ordinal);
        Assert.True(finish > begin, $"Не найден конец {end}");
        return source[begin..finish];
    }

    [Fact]
    public void CleanupCompletion_ReleasesForegroundBeforeStartingBackgroundRefresh()
    {
        string source = Source("DiskPulseRootView.axaml.cs");
        string clean = Section(source, "private async Task PrepareAndRunCleanAsync", "private async Task<CleanupResult?>");
        Assert.Contains("EndOperation(operation);", clean);
        Assert.Contains("_ = RefreshDiskUsageAsync(forceRefresh: true, preserveStatus: true);", clean);
        Assert.DoesNotContain("await RefreshDiskUsageAsync", clean);
        Assert.Contains("Очистка завершена с пропусками", clean);
        Assert.DoesNotContain("= \"Очищено\"", clean);
        Assert.True(clean.IndexOf("EndOperation(operation);", StringComparison.Ordinal) <
                    clean.IndexOf("_ = RefreshDiskUsageAsync", StringComparison.Ordinal));
        var endOperation = Section(source, "private void EndOperation", "private void ResetScanValues");
        Assert.Contains("_activeOperationCts = null;", endOperation);
        Assert.Contains("SetBusyState(false);", endOperation);
        var busy = Section(source, "private void SetBusyState", "private IBrush FindBrush");
        Assert.Contains("ScanProgressBar.IsVisible = busy;", busy);
        Assert.Contains("UpdateActionButtons();", busy);
        var apply = Section(source, "private void ApplyDiskUsageSnapshot", "private void BuildLegend");
        Assert.Contains("!preserveStatus && _lastScanResult is null && !_isBusy", apply);
    }

    [Fact]
    public void CompletedOrDisposedOperations_CannotPublishLateProgressOrUseOldScan()
    {
        string source = Source("DiskPulseRootView.axaml.cs");
        var scan = Section(source, "private async Task<bool> RunScanAsync", "private void UpdateScanSummaryUI");
        var clean = Section(source, "private async Task PrepareAndRunCleanAsync", "private async Task<CleanupResult?>");
        Assert.Contains("if (IsCurrentOperation(operation))", scan);
        Assert.Contains("if (IsCurrentOperation(operation))", clean);
        Assert.Contains("ReferenceEquals(_activeOperationCts, operation)", source);
        Assert.Contains("!operation.IsCancellationRequested", source);
        Assert.Contains("var confirmedScan = _lastScanResult;", clean);
        Assert.Contains("_lastScanResult = null;", clean);
        Assert.True(clean.IndexOf("_lastScanResult = null;", StringComparison.Ordinal) <
                    clean.IndexOf("_scanService.DeleteAsync(", StringComparison.Ordinal));
        Assert.Contains("!await RunScanAsync(fromCleanupPreparation: true)", clean);
        var actions = Section(source, "private void UpdateActionButtons", "private void SetBusyState");
        Assert.Contains("CleanButton.IsEnabled = !_isBusy && !_preparingCleanup && result is not null", actions);
        Assert.Contains("DetailsButton.IsEnabled = !_isBusy && !_preparingCleanup && result is not null", actions);
    }

    [Fact]
    public void ReadOnlyInventory_HasIndependentNavigationInBothHosts()
    {
        var source = Source("DiskPulseRootView.axaml.cs");
        Assert.Contains("HomeNavButton, VolumeInventoryNavButton, VolumeAnalysisNavButton, ProgramsNavButton", source);
        var navigation = Section(source, "private void VolumeInventoryNavigation_Click", "private void VolumeAnalysisNavigation_Click");
        Assert.Contains("ShowSubView(new VolumeInventoryView(_hostContext.ModuleDataDirectory));", navigation);
        Assert.DoesNotContain("_selectedDrives =", navigation);
        Assert.DoesNotContain("_scanService", navigation);
    }

    [Fact]
    public void HardwareMetadata_IsExplicitAndDoesNotMutateCleanupState()
    {
        var source = Source("VolumeInventoryView.cs");
        Assert.Contains("button.Click += async", source);
        Assert.Contains("_mapping.ReadAsync(volumeId, cts.Token)", source);
        Assert.Contains("_linuxMapping.ReadAsync(volume.LogicalId, volume.MountPaths[0], cts.Token)", source);
        Assert.Contains("VolumeInventoryService.CanProbeLinuxMount", source);
        Assert.Contains("generation != _snapshotGeneration", source);
        Assert.Contains("_activeMappingRead?.Cancel()", source);
        Assert.DoesNotContain("DeleteAsync", source);
        Assert.DoesNotContain("_selectedDrives", source);
    }

    [Fact]
    public void LinuxTemperature_IsSeparateExplicitQueryWithoutHealthGuess()
    {
        string source = Source("VolumeInventoryView.cs");
        Assert.Contains("measure.Click += async (_, _) => await LoadTemperatureAsync", source);
        Assert.Contains("linux.Status == LinuxDiskMappingStatus.Mapped", source);
        string mapping = Section(source, "private async Task LoadMappingAsync", "private async Task LoadTemperatureAsync");
        Assert.DoesNotContain("_linuxTemperature.ReadAsync", mapping);
        string temperature = Section(source, "private async Task LoadTemperatureAsync", "private async Task LoadWindowsTemperatureAsync");
        Assert.Contains("_linuxTemperature.ReadAsync(volume.LogicalId, volume.MountPaths[0], disk, cts.Token)", temperature);
        Assert.Contains("generation != _snapshotGeneration", temperature);
        Assert.Contains("LinuxDiskTemperatureStatus.Observed", temperature);
        Assert.Contains("Health and wear: —", temperature);
        Assert.DoesNotContain("Process.Start(", temperature);
    }

    [Fact]
    public void WindowsTemperature_RequiresSeparateMappedNvmeRequestAndShowsActualSensors()
    {
        string source = Source("VolumeInventoryView.cs");
        Assert.Contains("mapping.Status == WindowsDiskMappingStatus.Mapped && volume.Kind == VolumeInventoryKind.Fixed", source);
        Assert.Contains("measure.Click += async (_, _) => await LoadWindowsTemperatureAsync", source);
        string mapping = Section(source, "private async Task LoadMappingAsync", "private async Task LoadTemperatureAsync");
        Assert.DoesNotContain("_windowsTemperature.ReadAsync", mapping);
        Assert.DoesNotContain("_windowsTemperature.ReadDiagnosticsAsync", mapping);
        string temperature = Section(source, "private async Task LoadWindowsTemperatureAsync", "private static string Capacity");
        Assert.Contains("_windowsTemperature.ReadDiagnosticsAsync(volume.LogicalId, disk, cts.Token)", temperature);
        Assert.Contains("resultText.Text = FormatWindowsDiagnostics(result)", temperature);
        Assert.Contains("generation != _snapshotGeneration", temperature);
        Assert.Contains("WindowsDiskTemperatureStatus.Observed", temperature);
        Assert.Contains("result.Sensors.Select", temperature);
        Assert.Contains("SMART and endurance: —", temperature);
        Assert.Contains("result.Health is { } health", temperature);
        Assert.Contains("not a health guarantee", temperature);
        Assert.DoesNotContain("Process.Start(", temperature);
    }

    [Fact]
    public void SpaceAnalysis_HasDedicatedNavigationAndDisposesRetainedView()
    {
        var source = Source("DiskPulseRootView.axaml.cs");
        Assert.Contains("HomeNavButton, VolumeInventoryNavButton, VolumeAnalysisNavButton", source);
        var navigation = Section(source, "private void VolumeAnalysisNavigation_Click", "private void ProgramsNavigation_Click");
        Assert.Contains("_analysisView ??= new VolumeAnalysisView(_hostContext, _admission);", navigation);
        Assert.Contains("ShowSubView(_analysisView);", navigation);
        Assert.Contains("_analysisView?.DisposeResources();", source);
        Assert.DoesNotContain("_scanService", navigation);
    }

    [Fact]
    public void ModuleAdmission_BlocksConflictingMutationWithoutBlockingNavigation()
    {
        var root = Source("DiskPulseRootView.axaml.cs");
        var clean = Section(root, "private async Task RunCleanAsync()", "private async Task PrepareAndRunCleanAsync(");
        Assert.Contains("using var admission = _admission.TryEnterMutation();", clean);
        Assert.Contains("if (admission is null) return;", clean);
        Assert.True(clean.IndexOf("_admission.TryEnterMutation()", StringComparison.Ordinal) <
                    clean.IndexOf("_cleanupPreparation = preparation;", StringComparison.Ordinal));
        var nav = Section(root, "private void VolumeAnalysisNavigation_Click", "private void HistoryNavigation_Click");
        Assert.Contains("_analysisView ??= new VolumeAnalysisView(_hostContext, _admission);", nav);
        Assert.Contains("_programsView ??= new ProgramsView(_hostContext, _admission);", nav);
        Assert.DoesNotContain("_admission.CanMutate", nav);
        Assert.Contains("_admission.Changed -= RefreshOperationAdmission;", root);
        Assert.Contains("GetIncludedCount(result) > 0 && _admission.CanMutate", root);
        string program = Source("ProgramsView.axaml.cs");
        var uninstall = Section(program, "private async Task UninstallSelectedProgramAsync()", "private async Task OfferResidualCleanupAsync(");
        Assert.True(uninstall.IndexOf("_admission.TryEnterMutation()", StringComparison.Ordinal) <
                    uninstall.IndexOf("_hostContext.Dialogs.ConfirmAsync(", StringComparison.Ordinal));
        Assert.Contains("alreadyAdmitted: true", uninstall);
        var residual = Section(program, "private async Task OfferResidualCleanupAsync(", "private async Task<ResidualCleanupResult?>");
        Assert.Contains("alreadyAdmitted ? null : _admission.TryEnterMutation()", residual);
        Assert.True(residual.IndexOf("_admission.TryEnterMutation()", StringComparison.Ordinal) <
                    residual.IndexOf("_hostContext.Dialogs.ConfirmAsync(", StringComparison.Ordinal));
        Assert.Contains("if (!confirmed || _disposed)", residual);
    }

    [Fact]
    public void CapacityHistory_RecordsOnlyExplicitRefreshAndUsesHostDirectory()
    {
        var root = Source("DiskPulseRootView.axaml.cs");
        Assert.Contains("new VolumeInventoryView(_hostContext.ModuleDataDirectory)", root);
        var view = Source("VolumeInventoryView.cs");
        Assert.Contains("_refresh.Click += (_, _) => _ = ReloadAsync(recordObservation: true)", view);
        Assert.Contains("bool recordObservation = false", view);
        Assert.Contains("recordObservation ? _history.Record(observed, now) : _history.Read(now)", view);
        Assert.Contains("_history = VolumeCapacityHistoryService.FromDataDirectory(dataDirectory)", view);
        Assert.Contains("_ = ReloadAsync();", view);
        Assert.Equal(1, view.Split("_history.Record(", StringSplitOptions.None).Length - 1);
        Assert.Contains("VolumeCapacityTrendService.GetFreshUniqueVolumeKeys(observed, estimateAt)", view);
        Assert.Contains("!unique.Contains(key)", view);
        Assert.Contains("VolumeCapacityTrendService.Estimate(volume, selectedHistory, estimateAt, verifiedUniqueInventory: true)", view);
        Assert.Contains("VolumeCapacityHistoryService.TryGetVolumeKey(volume, out var historyKey)", view);
        Assert.Contains("historySection.Expanding += (_, _) =>", view);
        Assert.Contains("new VolumeCapacityHistoryView(volume, history,", view);
        Assert.Contains("trends.TryGetValue(historyKey, out var trend) ? trend : null, showHeading: false)", view);
        string expand = Section(view, "historySection.Expanding += (_, _) =>", "inspectorContent.Children.Add(historySection);");
        Assert.DoesNotContain("_service.Read(", expand);
        Assert.DoesNotContain("_history.Read(", expand);
        Assert.DoesNotContain("_history.Record(", expand);
        Assert.DoesNotContain("RecoverBackup(", view);
    }

    [Fact]
    public void VolumeDetails_UseSingleInspectorAndNeverPollOnSelection()
    {
        var source = Source("VolumeInventoryView.cs");
        Assert.Contains("open.Click += (_, _) => SelectVolume(card, volume, history, trends, label, roots)", source);
        var select = Section(source, "private void SelectVolume(", "private async Task LoadMappingAsync");
        Assert.Contains("CloseInspector();", select);
        Assert.Contains("_selectedCard = card;", select);
        Assert.Contains("_inspector.Child = inspectorContent;", select);
        Assert.Contains("if (!_attached || _activeRead is not null || !_rows.Children.Contains(card)) return;", select);
        Assert.Contains("button.Click += async", select);
        Assert.DoesNotContain("_service.Read(", select);
        Assert.DoesNotContain("_history.Read(", select);
        Assert.DoesNotContain("_history.Record(", select);
        var close = Section(source, "private void CloseInspector()", "private void SelectVolume(");
        Assert.Contains("_activeMappingRead?.Cancel();", close);
        Assert.Contains("_selectedCard?.Classes.Remove(\"inventory-selected\");", close);
        Assert.Contains("_inspector.Child = null;", close);
        Assert.Contains("_inspector.IsVisible = false;", close);
        Assert.Contains("CloseInspector();\n        _rows.Children.Clear();", source.Replace("\r\n", "\n", StringComparison.Ordinal));
        var render = Section(source, "private Control Render(", "public static bool UseSideInspector(");
        Assert.DoesNotContain("new VolumeCapacityHistoryView", render);
        Assert.DoesNotContain("LoadMappingAsync(", render);
    }

    [Fact]
    public void EmbeddedTabs_ShowActualActiveNavigationItem()
    {
        var source = Source("DiskPulseRootView.axaml.cs");
        Assert.Contains("_embeddedNavButtons.Add(original, button);", source);
        Assert.Contains("button.Classes.Set(\"active\", ReferenceEquals(original, HomeNavButton));", source);
        Assert.Contains("embedded.Classes.Set(\"active\", selected);", source);
    }

    [Fact]
    public void HomeView_FillsAvailableWidthWithoutFixedMaximum()
    {
        var document = XDocument.Parse(Source("DiskPulseRootView.axaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var home = document.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "HomeView");
        Assert.Null(home.Attribute("MaxWidth"));
        Assert.Equal("Stretch", (string?)home.Attribute("HorizontalAlignment"));
        var scroll = document.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "HomeScroller");
        Assert.Equal("Disabled", (string?)scroll.Attribute("HorizontalScrollBarVisibility"));
        Assert.Contains("MakeResponsive(HeroGrid", Source("DiskPulseRootView.axaml.cs"));
        Assert.Contains("button.Classes.Add(\"module-tab\");", Source("DiskPulseRootView.axaml.cs"));
    }
}
