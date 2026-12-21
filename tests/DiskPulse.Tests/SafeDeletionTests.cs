using Xunit;

namespace Cleaner.Tests;

public class SafeDeletionTests
{
    [Fact]
    public void Delete_RejectsChangedFile()
    {
        var root = Directory.CreateTempSubdirectory("diskpulse-snapshot-test");
        try
        {
            var path = Path.Combine(root.FullName, "file.tmp");
            File.WriteAllBytes(path, [1, 2, 3]);
            var result = PlatformServices.CreateSafeDeleteService().TryDelete(path, root.FullName,
                snapshot: new FileSnapshot(2, null));
            Assert.False(result.Succeeded);
            Assert.Equal(CleanupSkipReason.Changed, result.Reason);
            Assert.True(File.Exists(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Delete_RejectsLinkedAncestor()
    {
        var root = Directory.CreateTempSubdirectory("diskpulse-link-test");
        var outside = Directory.CreateTempSubdirectory("diskpulse-outside-test");
        var link = Path.Combine(root.FullName, "link");
        try
        {
            var target = Path.Combine(outside.FullName, "file.tmp");
            File.WriteAllText(target, "keep");
            try { Directory.CreateSymbolicLink(link, outside.FullName); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return; }
            var result = PlatformServices.CreateSafeDeleteService().TryDelete(
                Path.Combine(link, "file.tmp"), root.FullName);
            Assert.False(result.Succeeded);
            Assert.True(File.Exists(target));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            root.Delete(true);
            outside.Delete(true);
        }
    }

    [Fact]
    public void Response_DoesNotOverwriteExistingFile()
    {
        var root = Directory.CreateTempSubdirectory("diskpulse-response-test");
        try
        {
            var path = Path.Combine(root.FullName, "response.json");
            File.WriteAllText(path, "keep");
            Assert.Throws<IOException>(() => HelperProtocol.WriteNewResponse(path, new { Success = true }));
            Assert.Equal("keep", File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }
}
