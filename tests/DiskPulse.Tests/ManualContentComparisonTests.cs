using System.Runtime.InteropServices;
using Xunit;

namespace Cleaner.Tests;

public sealed class ManualContentComparisonTests
{
    [Theory]
    [InlineData(@"C:\fixture\a.bin", true)]
    [InlineData(@"D:\fixture\a b.txt", true)]
    [InlineData(@"C:relative\a.bin", false)]
    [InlineData(@"C:\folder\..\a.bin", false)]
    [InlineData(@"C:\folder\.\a.bin", false)]
    [InlineData(@"C:\\folder\a.bin", false)]
    [InlineData(@"C:\folder\a.bin:stream", false)]
    [InlineData(@"C:\folder\a.bin.", false)]
    [InlineData(@"C:\folder\NUL.txt", false)]
    [InlineData(@"C:\folder\COM¹.txt", false)]
    [InlineData(@"C:\folder \a.bin", false)]
    [InlineData(@"\\server\share\a.bin", false)]
    [InlineData(@"\\?\C:\a.bin", false)]
    [InlineData(@"\\.\PhysicalDrive0", false)]
    [InlineData(@"file:///C:/a.bin", false)]
    public void PickerPathMustBeAnOrdinaryAbsoluteDrivePath(string input, bool valid)
    {
        Assert.Equal(valid, ManualWindowsPath.TryParse(input, out _));
    }

    [Fact]
    public async Task ConsentRequiredBeforeAnyPlatformAccess()
    {
        Assert.Equal(ManualContentComparisonStatus.ConsentRequired,
            (await ManualContentComparison.CompareAsync("bad", "bad", false)).Status);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(ManualContentComparisonStatus.UnsupportedPlatform,
                (await ManualContentComparison.CompareAsync(@"C:\a", @"C:\b", true)).Status);
            return;
        }
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(ManualContentComparisonStatus.Cancelled,
            (await ManualContentComparison.CompareAsync(@"C:\a", @"C:\b", true, cts.Token)).Status);
        Assert.Equal(ManualContentComparisonStatus.InvalidSelection,
            (await ManualContentComparison.CompareAsync(@"\\server\share\x", @"C:\b", true)).Status);
        Assert.Equal(ManualContentComparisonStatus.InvalidSelection,
            (await ManualContentComparison.CompareAsync(@"C:\a", @"C:\a", true)).Status);
    }

    [Theory]
    [InlineData(0x20, false, true)] // archive
    [InlineData(0x80, false, true)] // normal
    [InlineData(0xA0, false, false)] // invalid normal + archive
    [InlineData(0x410, true, false)] // reparse directory
    [InlineData(0x400, false, false)] // reparse file
    [InlineData(0x1000, false, false)] // offline
    [InlineData(0x40000, false, false)] // recall on open
    [InlineData(0x400000, false, false)] // recall on data access
    [InlineData(0x100000, false, false)] // unpinned
    [InlineData(0x200, false, false)] // sparse
    [InlineData(0x40, false, false)] // device
    [InlineData(0x10, false, false)] // directory presented as file
    [InlineData(0x10, true, true)] // ordinary directory
    [InlineData(0, false, false)]
    [InlineData(0xffffffffu, false, false)]
    public void KnownPlaceholderAndUnknownMetadataAreRejected(uint attributes, bool directory, bool expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(expected, WindowsManualContentComparison.Ordinary(attributes, directory));
    }

    [Fact]
    public async Task WindowsActualEntryComparesOnlySyntheticFilesAndDistinguishesAliases()
    {
        if (!OperatingSystem.IsWindows()) return;
        // На hosted Windows это отдельная синтетическая директория. Ни профиль
        // пользователя, ни его тома не используются как тестовые входы.
        string parent = Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath();
        string fixture = Path.Combine(parent, "DiskPulse-manual-pair-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        string a = Path.Combine(fixture, "a.bin"), b = Path.Combine(fixture, "b.bin"),
            alias = Path.Combine(fixture, "alias.bin");
        try
        {
            await File.WriteAllBytesAsync(a, new byte[] { 1, 2, 3 });
            await File.WriteAllBytesAsync(b, new byte[] { 1, 2, 3 });
            var equal = await ManualContentComparison.CompareAsync(a, b, true);
            Assert.Equal(ManualContentComparisonStatus.EqualDefaultStream, equal.Status);
            Assert.True(equal.DistinctFileIdentitiesObserved);
            Assert.Equal(3L, equal.FirstLength);
            Assert.Null(equal.ReclaimablePhysicalBytes);
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(a));

            await File.WriteAllBytesAsync(b, new byte[] { 1, 2, 4 });
            var different = await ManualContentComparison.CompareAsync(a, b, true);
            Assert.Equal(ManualContentComparisonStatus.DifferentDefaultStream, different.Status);
            Assert.True(different.DistinctFileIdentitiesObserved);
            Assert.Null(different.ReclaimablePhysicalBytes);

            await File.WriteAllBytesAsync(b, new byte[] { 1, 2 });
            Assert.Equal(ManualContentComparisonStatus.DifferentLength,
                (await ManualContentComparison.CompareAsync(a, b, true)).Status);

            Assert.True(CreateHardLinkW(alias, a, IntPtr.Zero));
            var same = await ManualContentComparison.CompareAsync(a, alias, true);
            Assert.Equal(ManualContentComparisonStatus.SameFileIdentity, same.Status);
            Assert.False(same.DistinctFileIdentitiesObserved);
            Assert.True(same.MultipleLinksObserved);
            Assert.Null(same.ReclaimablePhysicalBytes);

            await File.WriteAllBytesAsync(a, Array.Empty<byte>());
            await File.WriteAllBytesAsync(b, Array.Empty<byte>());
            var empty = await ManualContentComparison.CompareAsync(a, b, true);
            Assert.Equal(ManualContentComparisonStatus.EqualDefaultStream, empty.Status);
            Assert.Equal(0L, empty.FirstLength);
            Assert.True(empty.MultipleLinksObserved);

            // Limit check before comparing bytes, using synthetic regular files.
            using (var stream = new FileStream(a, FileMode.Open, FileAccess.Write))
                stream.SetLength(BoundedContentStreamComparer.MaxLogicalBytes + 1);
            using (var stream = new FileStream(b, FileMode.Open, FileAccess.Write))
                stream.SetLength(BoundedContentStreamComparer.MaxLogicalBytes + 1);
            Assert.Equal(ManualContentComparisonStatus.LimitReached,
                (await ManualContentComparison.CompareAsync(a, b, true)).Status);
        }
        finally { Directory.Delete(fixture, recursive: true); }
    }

    [Fact]
    public async Task WindowsActualEntryRejectsKnownReparseAndUnavailableFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        string parent = Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath();
        string fixture = Path.Combine(parent, "DiskPulse-manual-reparse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        string a = Path.Combine(fixture, "a.bin"), b = Path.Combine(fixture, "b.bin");
        try
        {
            await File.WriteAllBytesAsync(a, new byte[] { 1, 2, 3 });
            Assert.Equal(ManualContentComparisonStatus.UnsafePathOrMetadata,
                (await ManualContentComparison.CompareAsync(a, b, true)).Status);
            try { File.CreateSymbolicLink(b, a); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // На хосте без права создания symlink проверка флага выполнена
                // отдельно, не ослабляем привилегии и не меняем политики ОС.
                return;
            }
            Assert.True(File.GetAttributes(b).HasFlag(FileAttributes.ReparsePoint));
            Assert.Equal(ManualContentComparisonStatus.UnsafePathOrMetadata,
                (await ManualContentComparison.CompareAsync(a, b, true)).Status);
        }
        finally { Directory.Delete(fixture, recursive: true); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr security);
}
