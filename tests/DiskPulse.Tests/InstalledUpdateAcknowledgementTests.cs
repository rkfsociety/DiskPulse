using System.Text;
using System.Text.Json;
using PulseInstallation;
using Xunit;

namespace Cleaner.Tests;

public sealed class InstalledUpdateAcknowledgementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "diskpulse-ack-" + Guid.NewGuid().ToString("N"));
    private readonly string _nonce = Guid.NewGuid().ToString("N");
    private const string AppId = "B8E4C7D2-9A3F-4F5B-8C12-6E4A1D9F0B37";
    private string Stage => Path.Combine(_root, ".stage-" + _nonce);

    public InstalledUpdateAcknowledgementTests() => Directory.CreateDirectory(Stage);

    private void WriteRequest(string phase = "validating", string product = "DiskPulse", string appId = AppId,
        string version = "0.1.36", string? nonce = null, string setup = "DiskPulse-Setup.exe")
    {
        File.WriteAllBytes(Path.Combine(Stage, "transaction.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = 1, product, appId, setupName = setup, version, previousVersion = "0.1.35",
            nonce = nonce ?? _nonce, phase
        }));
    }

    [Fact]
    public void WritesOneUseAcknowledgementForExactValidatingTransaction()
    {
        WriteRequest();
        Assert.True(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.1.36", 123));
        string path = Path.Combine(Stage, "healthy.json");
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.Equal("DiskPulse", json.RootElement.GetProperty("product").GetString());
        Assert.Equal(AppId, json.RootElement.GetProperty("appId").GetString());
        Assert.Equal(_nonce, json.RootElement.GetProperty("nonce").GetString());
        Assert.Equal("0.1.36", json.RootElement.GetProperty("version").GetString());
        Assert.Equal(123, json.RootElement.GetProperty("pid").GetInt32());
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.1.36", 456));
        using var unchanged = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.Equal(123, unchanged.RootElement.GetProperty("pid").GetInt32());
    }

    [Theory]
    [InlineData("prepared", "DiskPulse", AppId, "0.1.36", "DiskPulse-Setup.exe")]
    [InlineData("installing", "DiskPulse", AppId, "0.1.36", "DiskPulse-Setup.exe")]
    [InlineData("validating", "PCPulse", AppId, "0.1.36", "DiskPulse-Setup.exe")]
    [InlineData("validating", "DiskPulse", "wrong", "0.1.36", "DiskPulse-Setup.exe")]
    [InlineData("validating", "DiskPulse", AppId, "0.1.37", "DiskPulse-Setup.exe")]
    [InlineData("validating", "DiskPulse", AppId, "0.1.36", "../setup.exe")]
    public void WrongTransactionNeverCreatesAcknowledgement(string phase, string product, string appId, string version, string setup)
    {
        WriteRequest(phase, product, appId, version, setup: setup);
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.1.36", 123));
        Assert.False(File.Exists(Path.Combine(Stage, "healthy.json")));
    }

    [Fact]
    public void RejectsWrongNonceInvalidVersionAndInvalidProcessId()
    {
        WriteRequest(nonce: Guid.NewGuid().ToString("N"));
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.1.36", 123));
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, "../other", "0.1.36", 123));
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "00.1.36", 123));
        Assert.False(InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.1.36", 0));
        Assert.False(File.Exists(Path.Combine(Stage, "healthy.json")));
    }

    [Fact]
    public void OversizedOrCorruptTransactionCannotBeAcknowledged()
    {
        string request = Path.Combine(Stage, "transaction.json");
        File.WriteAllBytes(request, new byte[8193]);
        Assert.Throws<InvalidDataException>(() => InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.1.36", 123));
        File.WriteAllText(request, "{?");
        Assert.ThrowsAny<JsonException>(() => InstalledUpdate.WriteInstalledStartupAcknowledgement(_root, _nonce, "0.1.36", 123));
        Assert.False(File.Exists(Path.Combine(Stage, "healthy.json")));
    }

    [Fact]
    public void DedicatedInstallerSidecarAcceptsOfficialBareHexOnly()
    {
        string hash = new string('a', 64);
        Assert.Equal(hash, InstalledUpdate.ParseDedicatedSetupSha256(Encoding.UTF8.GetBytes(hash)));
        Assert.Equal(hash, InstalledUpdate.ParseDedicatedSetupSha256(Encoding.UTF8.GetBytes(hash + "\r\n")));
        Assert.Throws<InvalidDataException>(() => InstalledUpdate.ParseDedicatedSetupSha256(Encoding.UTF8.GetBytes(hash + "  DiskPulse-Setup.exe")));
        Assert.Throws<InvalidDataException>(() => InstalledUpdate.ParseDedicatedSetupSha256(Encoding.UTF8.GetBytes(new string('z', 64))));
        Assert.Throws<InvalidDataException>(() => InstalledUpdate.ParseDedicatedSetupSha256(new byte[8193]));
    }

    [Fact]
    public void InstalledUpdaterRefusesToTouchPortableTransaction()
    {
        InstalledUpdate.AssertNoPortableTransaction(_root);
        string marker = Path.Combine(_root, ".diskpulse-update");
        Directory.CreateDirectory(marker);
        string sentinel = Path.Combine(marker, "sentinel");
        File.WriteAllText(sentinel, "preserve");
        Assert.Throws<IOException>(() => InstalledUpdate.AssertNoPortableTransaction(_root));
        Assert.Equal("preserve", File.ReadAllText(sentinel));
        File.Delete(sentinel);
        Directory.Delete(marker);
        File.WriteAllText(marker, "keep");
        Assert.Throws<IOException>(() => InstalledUpdate.AssertNoPortableTransaction(_root));
        Assert.Equal("keep", File.ReadAllText(marker));
    }

    public void Dispose()
    {
        // Только уникальный синтетический fixture теста, без данных установки.
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
