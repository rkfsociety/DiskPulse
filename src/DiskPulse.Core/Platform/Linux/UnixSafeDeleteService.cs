using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cleaner;

internal sealed class UnixSafeDeleteService : ISafeDeleteService
{
    // Linux openat/statx use directory handles so ancestor renames cannot redirect traversal.
    private const int DirectoryFlags = 0x10000 | 0x20000 | 0x80000;
    private const int PathFlags = 0x200000 | 0x20000 | 0x80000;
    private const int EmptyPath = 0x1000;
    private const int SymlinkNoFollow = 0x100;

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)]
    private static extern int openat(SafeFileHandle directory, string path, int flags);
    [DllImport("libc", SetLastError = true)]
    private static extern int statx(SafeFileHandle directory, string path, int flags, uint mask, out Statx info);
    [DllImport("libc", SetLastError = true)]
    private static extern int unlinkat(SafeFileHandle directory, string path, int flags);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(112)] public long ModifiedSeconds;
        [FieldOffset(120)] public uint ModifiedNanoseconds;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    public DeleteAttemptResult TryDelete(string fullPath, string root, DateTime? maxLastWriteTimeUtc = null, FileSnapshot? snapshot = null) =>
        TryDeleteUnix(fullPath, root, maxLastWriteTimeUtc, snapshot);

    internal static DeleteAttemptResult TryDeleteUnix(string fullPath, string root, DateTime? maxLastWriteTimeUtc = null, FileSnapshot? snapshot = null)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(fullPath) || !Path.IsPathFullyQualified(root))
            return new(false, CleanupSkipReason.AccessDenied);

        try
        {
            var path = Path.GetFullPath(fullPath);
            if (!path.StartsWith(CleanerPaths.EnsureTrailingSeparator(root), StringComparison.Ordinal))
                return new(false, CleanupSkipReason.AccessDenied);

            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return new(false, CleanupSkipReason.AccessDenied);
            var directories = new List<SafeFileHandle>();
            try
            {
                var fd = open("/", DirectoryFlags);
                if (fd < 0) return Error();
                var current = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
                directories.Add(current);
                foreach (var part in parts[..^1])
                {
                    fd = openat(current, part, DirectoryFlags);
                    if (fd < 0) return Error();
                    current = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
                    directories.Add(current);
                }

                fd = openat(current, parts[^1], PathFlags);
                if (fd < 0) return Error();
                using var file = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
                if (statx(file, "", EmptyPath | SymlinkNoFollow, 0x341, out var info) != 0) return Error();
                if ((info.Mask & 0x341) != 0x341 || (info.Mode & 0xF000) != 0x8000)
                    return new(false, CleanupSkipReason.ReparsePoint);
                var modified = DateTime.UnixEpoch.AddSeconds(info.ModifiedSeconds).AddTicks(info.ModifiedNanoseconds / 100);
                if (snapshot is not null && ((ulong)snapshot.Bytes != info.Size ||
                    (snapshot.LastWriteTimeUtc is { } expected && modified != expected)))
                    return new(false, CleanupSkipReason.Changed);
                if (maxLastWriteTimeUtc is { } threshold &&
                    modified > threshold)
                    return new(false, CleanupSkipReason.Changed);

                // Recheck the directory entry against the opened file immediately before unlink.
                if (statx(current, parts[^1], SymlinkNoFollow, 0x100, out var entry) != 0) return Error();
                if ((entry.Mask & 0x100) == 0 || entry.Inode != info.Inode ||
                    entry.DeviceMajor != info.DeviceMajor || entry.DeviceMinor != info.DeviceMinor)
                    return new(false, CleanupSkipReason.Changed);
                return unlinkat(current, parts[^1], 0) == 0 ? new(true, CleanupSkipReason.None) : Error();
            }
            finally
            {
                foreach (var directory in directories) directory.Dispose();
            }
        }
        catch (EntryPointNotFoundException) { return new(false, CleanupSkipReason.Unknown); }
        catch (DllNotFoundException) { return new(false, CleanupSkipReason.Unknown); }
        catch (ArgumentOutOfRangeException) { return new(false, CleanupSkipReason.Changed); }
        catch (ArgumentException) { return new(false, CleanupSkipReason.AccessDenied); }
    }

    private static DeleteAttemptResult Error() => new(false, Marshal.GetLastWin32Error() switch
    {
        2 => CleanupSkipReason.NotFound,
        13 or 1 => CleanupSkipReason.AccessDenied,
        20 or 40 => CleanupSkipReason.ReparsePoint,
        _ => CleanupSkipReason.Unknown
    });
}
