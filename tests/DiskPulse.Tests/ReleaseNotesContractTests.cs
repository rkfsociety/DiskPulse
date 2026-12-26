using System.Xml.Linq;
using Xunit;

namespace Cleaner.Tests;

public sealed class ReleaseNotesContractTests
{
    private static string Source(string relative)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DiskPulse.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory!.FullName, relative));
    }

    [Fact]
    public void ReleaseWorkflowUsesCurrentCommittedBodyAndVerifiesReadback()
    {
        var workflow = Source(".github/workflows/release.yml");
        Assert.Contains("validate-release-notes.ps1 -Product DiskPulse", workflow);
        Assert.Contains("fs.readFile(`release-notes/${version}.md`", workflow);
        Assert.Contains("body: releaseBody", workflow);
        Assert.Contains("normalizeBody(release.body) !== normalizeBody(releaseBody)", workflow);
        Assert.Contains("normalizeBody(published.data.body) !== normalizeBody(releaseBody)", workflow);
        Assert.Contains("published.data.tag_name !== tagName", workflow);
        Assert.Contains("published.data.draft !== false || published.data.prerelease !== false", workflow);
        Assert.Contains("value.replace(/\\r\\n/g, \"\\n\").trimEnd()", workflow);
        Assert.DoesNotContain("generate_release_notes: true", workflow);
        var version = XDocument.Parse(Source("Directory.Build.props")).Descendants("Version").Single().Value;
        Assert.StartsWith($"# DiskPulse {version}", Source($"release-notes/{version}.md"));
    }

    [Fact]
    public void UpdateDialogShowsNotesBeforeExplicitConsentAndKeepsActionsOutsideScroll()
    {
        var settings = Source("src/DiskPulse.PulseModule/Views/SettingsView.axaml.cs");
        Assert.Contains("release.ReleaseNotesText", settings);
        Assert.Contains("confirmPrompt,", settings);
        Assert.Contains("if (!install)", settings);
        Assert.True(settings.IndexOf("if (!install)", StringComparison.Ordinal) <
                    settings.IndexOf("InstalledUpdate.StartAsync(", StringComparison.Ordinal));
        var dialog = XDocument.Parse(Source("src/DiskPulse.App/Views/AppDialogHost.axaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var scroll = dialog.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "MessageScroller");
        Assert.Equal("320", (string?)scroll.Attribute("MaxHeight"));
        Assert.Contains(scroll.Descendants(), element => (string?)element.Attribute(x + "Name") == "MessageText");
        Assert.DoesNotContain(scroll.Descendants(), element => (string?)element.Attribute(x + "Name") == "ConfirmButton");
        Assert.DoesNotContain(scroll.Descendants(), element => (string?)element.Attribute(x + "Name") == "CancelButton");
    }
}
