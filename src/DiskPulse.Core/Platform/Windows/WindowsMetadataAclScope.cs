using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Cleaner;

/// <summary>
/// Синхронный локальный запрос под уменьшенными правами исходной identity.
/// BACKUP_SEMANTICS необходим для открытия каталога, но не должен давать
/// обход ACL: удаляем обе backup/restore privileges из нового токена.
/// Не меняем исходный токен, не активируем привилегии, не запрашиваем UAC.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsMetadataAclScope
{
    internal static TResult Run<TResult>(Func<TResult> operation, TResult denied)
    {
        try
        {
            if (!TryLookup(out var backup, out var restore)) return denied;
            using var original = WindowsIdentity.GetCurrent(
                TokenAccessLevels.Query | TokenAccessLevels.Duplicate | TokenAccessLevels.Impersonate);
            if (!CreateRestrictedToken(original.AccessToken, 0, 0, IntPtr.Zero,
                2, [new() { Id = backup, Attributes = 0 }, new() { Id = restore, Attributes = 0 }], 0, IntPtr.Zero, out var restricted))
            {
                restricted?.Dispose();
                return denied;
            }
            using (restricted)
            {
                if (restricted.IsInvalid || !Excludes(restricted, backup, restore)) return denied;
                // Выполняем только синхронный ограниченный запрос, без await/передачи
                // нового токена внешнему коду. RunImpersonated восстанавливает identity.
                return WindowsIdentity.RunImpersonated(restricted, () =>
                {
                    if (!CurrentTokenExcludesBackupRestore()) return denied;
                    return operation();
                });
            }
        }
        catch (Exception ex) when (ex is Win32Exception or SecurityException or
            UnauthorizedAccessException or InvalidOperationException)
        {
            return denied;
        }
    }

    internal static bool CurrentTokenExcludesBackupRestore()
    {
        if (!TryLookup(out var backup, out var restore)) return false;
        using var effective = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        return Excludes(effective.AccessToken, backup, restore);
    }

    private static bool TryLookup(out Luid backup, out Luid restore)
    {
        backup = restore = default;
        return LookupPrivilegeValueW(null, "SeBackupPrivilege", out backup) &&
            LookupPrivilegeValueW(null, "SeRestorePrivilege", out restore) && backup != restore;
    }

    private const int TokenPrivileges = 3;
    private const int ErrorInsufficientBuffer = 122;
    private const uint MaximumTokenBytes = 64 * 1024;

    private static bool Excludes(SafeAccessTokenHandle token, Luid backup, Luid restore)
    {
        if (GetTokenInformation(token, TokenPrivileges, null, 0, out uint needed) ||
            Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || needed < 4 || needed > MaximumTokenBytes)
            return false;
        var data = new byte[(int)needed];
        if (!GetTokenInformation(token, TokenPrivileges, data, needed, out uint actual) ||
            actual < 4 || actual > needed) return false;
        return TryConfirmExcluded(data.AsSpan(0, (int)actual), backup.LowPart, backup.HighPart,
            restore.LowPart, restore.HighPart);
    }

    // TOKEN_PRIVILEGES: DWORD count, затем LUID_AND_ATTRIBUTES (DWORD, LONG, DWORD).
    // Нет предположений о включённости: даже отключённая privilege отвергается.
    internal static bool TryConfirmExcluded(ReadOnlySpan<byte> data, uint backupLow, int backupHigh,
        uint restoreLow, int restoreHigh)
    {
        if (data.Length < 4 || data.Length > MaximumTokenBytes) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (count > (data.Length - 4) / 12 || data.Length != 4 + 12 * (int)count) return false;
        for (int i = 0; i < (int)count; i++)
        {
            var item = data[(4 + i * 12)..];
            uint low = BinaryPrimitives.ReadUInt32LittleEndian(item);
            int high = BinaryPrimitives.ReadInt32LittleEndian(item[4..]);
            if ((low == backupLow && high == backupHigh) ||
                (low == restoreLow && high == restoreHigh)) return false;
        }
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid : IEquatable<Luid>
    {
        public uint LowPart;
        public int HighPart;
        public readonly bool Equals(Luid other) => LowPart == other.LowPart && HighPart == other.HighPart;
        public override readonly bool Equals(object? other) => other is Luid luid && Equals(luid);
        public override readonly int GetHashCode() => HashCode.Combine(LowPart, HighPart);
        public static bool operator ==(Luid left, Luid right) => left.Equals(right);
        public static bool operator !=(Luid left, Luid right) => !left.Equals(right);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LuidAndAttributes
    {
        public Luid Id;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out Luid luid);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle existing, uint flags,
        uint disableSidCount, IntPtr sidsToDisable, uint deletePrivilegeCount,
        [In] LuidAndAttributes[] privilegesToDelete, uint restrictedSidCount,
        IntPtr sidsToRestrict, out SafeAccessTokenHandle restricted);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        [Out] byte[]? data, uint length, out uint returnLength);
}
