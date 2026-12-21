using System.IO.Compression;
using Xunit;

namespace Cleaner.Tests;

public class PortableUpdateTests
{
    [Theory]
    [InlineData("../DiskPulse.exe")]
    [InlineData("DiskPulse.exe")]
    [InlineData("extra.txt")]
    public void Extract_RejectsInvalidEntries(string entry)
    {
        var root = Directory.CreateTempSubdirectory("diskpulse-zip-test");
        try
        {
            var archive = Path.Combine(root.FullName, "bundle.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                zip.CreateEntry("DiskPulse.exe");
                zip.CreateEntry("DiskPulse.Helper.exe");
                zip.CreateEntry(entry);
            }
            Assert.Throws<InvalidDataException>(() => PortableUpdatePackage.Extract(archive));
            Assert.False(File.Exists(Path.Combine(root.FullName, "DiskPulse.exe")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Extract_RequiresBothFiles()
    {
        var root = Directory.CreateTempSubdirectory("diskpulse-zip-test");
        try
        {
            var archive = Path.Combine(root.FullName, "bundle.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                foreach (var name in new[] { "DiskPulse.exe", "DiskPulse.Helper.exe" })
                {
                    using var stream = zip.CreateEntry(name).Open();
                    stream.WriteByte(42);
                }
            }
            var app = PortableUpdatePackage.Extract(archive);
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(app));
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(root.FullName, "DiskPulse.Helper.exe")));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("/home/test/.local/share/diskpulse/DiskPulse", false, false, "UserInstallation")]
    [InlineData("/usr/bin/DiskPulse", false, false, "SystemInstallation")]
    [InlineData("/tmp/DiskPulse", false, false, "Portable")]
    [InlineData("/app/DiskPulse", true, false, "Flatpak")]
    [InlineData("/tmp/DiskPulse", false, true, "AppImage")]
    public void Detect_UsesInstallationSource(string path, bool flatpak, bool appImage, string expected)
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(expected, LinuxUpdateSources.Detect(path, "/home/test", flatpak, appImage).ToString());
    }
}
