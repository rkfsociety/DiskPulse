using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Cleaner.Tests;

/// <summary>Отдельная диагностическая фикстура. Выясняет, учитывает ли
/// фактический NTFS отказ FILE_SHARE_DELETE для READ_ATTRIBUTES-only handle.
/// Никакого изменения/удаления через DELETE handle не выполняется.
/// Не является production capability и не открывает реальные папки.</summary>
public sealed class WindowsDirectoryMetadataPinTests
{
    [Fact]
    public void SyntheticNtfs_ReadAttributesOnlyHandleDeniesDeleteAccessUntilClosed()
    {
        if (!OperatingSystem.IsWindows()) return;
        string created = Path.Combine(Path.GetTempPath(), "DiskPulse-directory-pin-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(created);
        string childPath = Path.Combine(created, "synthetic-child");
        try
        {
            Directory.CreateDirectory(childPath);
            string drive = Path.GetPathRoot(created)!;
            var volume = new StringBuilder(64);
            Assert.True(GetVolumeNameForVolumeMountPointW(drive, volume, (uint)volume.Capacity));
            bool proven = WindowsMetadataAclScope.Run(() => WindowsPlaceholderExposure.Run(() =>
            {
                Assert.True(WindowsMetadataAclScope.CurrentTokenExcludesBackupRestore());
                using var parent = CreateFileW(created, 0x81u, FileShare.Read | FileShare.Write | FileShare.Delete,
                    IntPtr.Zero, 3u, Flags, IntPtr.Zero);
                Assert.False(parent.IsInvalid);
                Assert.True(WindowsNtfsDirectoryMetadataReader.TryReadVerifiedState(parent, volume.ToString(), out var state));
                var observed = WindowsNtfsDirectoryMetadataReader.FindExactChild(parent, volume.ToString(), state,
                    "synthetic-child", directory: true, expectedLength: null, explicitConsent: true);
                Assert.Equal(WindowsDirectoryLookupStatus.Observed, observed.Status);
                var entry = Assert.IsType<WindowsDirectoryMetadataObservation>(observed.Observation);
                var descriptor = new FileIdDescriptor { Size = 24, Type = 0, Id = entry.FileId };

                bool denied;
                int denyError;
                // На первом handle нет READ_DATA/FILE_LIST_DIRECTORY,
                // DELETE или прав на запись. Намеренно нет SHARE_DELETE.
                using (var held = OpenFileById(parent, ref descriptor, 0x80u,
                    FileShare.Read | FileShare.Write, IntPtr.Zero, Flags))
                {
                    Assert.False(held.IsInvalid);
                    // Это только диагностический запрос права DELETE на
                    // пустой каталог самой фикстуры. Никаких SetFileInformation,
                    // RemoveDirectory или rename через этот handle.
                    using var probe = OpenFileById(parent, ref descriptor, 0x10000u,
                        FileShare.Read | FileShare.Write | FileShare.Delete, IntPtr.Zero, Flags);
                    denyError = Marshal.GetLastWin32Error();
                    denied = probe.IsInvalid;
                }

                // После освобождения первого handle проверяем, что обычный ACL
                // действительно разрешал DELETE: иначе отказ мог быть не share pin.
                using (var control = OpenFileById(parent, ref descriptor, 0x10000u,
                    FileShare.Read | FileShare.Write | FileShare.Delete, IntPtr.Zero, Flags))
                {
                    int error = Marshal.GetLastWin32Error();
                    Assert.True(!control.IsInvalid, $"Synthetic DELETE access control failed without pin: Win32={error}");
                }
                Assert.True(denied && denyError == 32,
                    $"READ_ATTRIBUTES-only handle did not establish deletion sharing exclusion: denied={denied}, Win32={denyError}");
                Assert.True(Directory.Exists(childPath)); // только проверка, не удаление
                return true;
            }, false), false);
            Assert.True(proven, "Restricted metadata pin diagnostic unavailable");
        }
        finally
        {
            // Обычная уборка двух заведомо пустых собственных каталогов
            // после закрытия всех handles; никаких рекурсивных операций.
            if (Directory.Exists(childPath)) Directory.Delete(childPath, recursive: false);
            Directory.Delete(created, recursive: false);
        }
    }

    private const uint Flags = 0x02000000u | 0x00200000u | 0x00100000u;

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct FileIdDescriptor
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(4)] public int Type;
        [FieldOffset(8)] public ulong Id;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(SafeFileHandle volumeHint, ref FileIdDescriptor descriptor,
        uint access, FileShare share, IntPtr security, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder guid, uint size);
}
