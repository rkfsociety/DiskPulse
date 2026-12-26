using System.Xml.Linq;
using Xunit;

namespace Cleaner.Tests;

/// <summary>Структурные проверки разметки: команды и привязки сохранены. Реальный layout проверяется отдельно в приложении.</summary>
public sealed class ModuleVisualLayoutContractTests
{
    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XElement Load(string page)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DiskPulse.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return XElement.Load(Path.Combine(directory!.FullName, "src", "DiskPulse.PulseModule", "Views", page + ".axaml"));
    }

    private static XElement Named(XElement page, string name) =>
        Assert.Single(page.Descendants().Where(element => (string?)element.Attribute(Xaml + "Name") == name));

    [Theory]
    [InlineData("ProgramsView", "ProgramsList", "960", "2*,1.2*,68,96,112,160,88,1.1*")]
    [InlineData("ScanDetailsView", "FilesList", "640", "48,200,112,*")]
    [InlineData("HistoryView", "HistoryList", "610", "174,*,112,155")]
    public void Tables_KeepReadableColumnWidthsWithHorizontalOverflowOnly(
        string pageName, string listName, string minWidth, string columns)
    {
        var page = Load(pageName);
        var list = Named(page, listName);
        var viewport = Assert.Single(list.Ancestors(Avalonia + "ScrollViewer"));
        Assert.Equal("Auto", (string?)viewport.Attribute("HorizontalScrollBarVisibility"));
        Assert.Equal("Disabled", (string?)viewport.Attribute("VerticalScrollBarVisibility"));
        var content = Assert.Single(viewport.Elements(Avalonia + "Grid"));
        Assert.Equal("Auto,*", (string?)content.Attribute("RowDefinitions"));
        Assert.Equal(minWidth, (string?)content.Attribute("MinWidth"));
        Assert.Equal("{Binding $parent[ScrollViewer].Viewport.Width}", (string?)content.Attribute("Width"));
        var header = Assert.Single(content.Elements(Avalonia + "Grid"));
        Assert.Equal(columns, (string?)header.Attribute("ColumnDefinitions"));
        var row = Assert.Single(list.Descendants(Avalonia + "Grid"));
        Assert.Equal(columns, (string?)row.Attribute("ColumnDefinitions"));
        Assert.Equal("Disabled", (string?)list.Attribute("ScrollViewer.HorizontalScrollBarVisibility"));
    }

    [Theory]
    [InlineData("ProgramsView", "RefreshButton", "RefreshButton_Click")]
    [InlineData("ProgramsView", "UninstallButton", "UninstallButton_Click")]
    [InlineData("HistoryView", "ClearHistoryButton", "ClearHistoryButton_Click")]
    [InlineData("ScanDetailsView", "OpenLocationButton", "OpenLocationButton_Click")]
    [InlineData("SettingsView", "CheckUpdatesButton", "CheckUpdatesButton_Click")]
    [InlineData("SettingsView", "RemoveExclusionButton", "RemoveExclusionButton_Click")]
    public void ActionRows_WrapAndPreserveEventHandlers(string pageName, string buttonName, string handler)
    {
        var button = Named(Load(pageName), buttonName);
        Assert.Equal(handler, (string?)button.Attribute("Click"));
        Assert.Equal(Avalonia + "WrapPanel", button.Parent!.Name);
    }

    [Fact]
    public void CleanupSelection_RemainsExplicitAndApplyOutsideScrollArea()
    {
        var rows = Named(Load("ScanDetailsView"), "FilesList");
        var checkBox = Assert.Single(rows.Descendants(Avalonia + "CheckBox"));
        Assert.Equal("{Binding IsIncluded, Mode=TwoWay}", (string?)checkBox.Attribute("IsChecked"));
        Assert.Equal("ItemCheckBox_IsCheckedChanged", (string?)checkBox.Attribute("IsCheckedChanged"));

        var drives = Load("DriveSelectionView");
        var apply = Assert.Single(drives.Descendants(Avalonia + "Button").Where(e => (string?)e.Attribute("Click") == "ApplyButton_Click"));
        Assert.Equal(Avalonia + "WrapPanel", apply.Parent!.Name);
        Assert.Empty(apply.Ancestors(Avalonia + "ScrollViewer"));
        Assert.Single(Named(drives, "DrivePanel").Ancestors(Avalonia + "ScrollViewer"));
    }

    [Theory]
    [InlineData("SettingsView")]
    [InlineData("HelpView")]
    public void LongPages_UseBoundedVerticalScrolling(string pageName)
    {
        var page = Load(pageName);
        var viewport = Assert.Single(page.Descendants(Avalonia + "ScrollViewer"));
        Assert.Equal("Auto", (string?)viewport.Attribute("VerticalScrollBarVisibility"));
        Assert.Equal("Disabled", (string?)viewport.Attribute("HorizontalScrollBarVisibility"));
        Assert.Null(viewport.Parent!.Attribute("VerticalAlignment"));
        Assert.Equal("1000", (string?)Assert.Single(viewport.Elements(Avalonia + "StackPanel")).Attribute("MaxWidth"));
    }
}
