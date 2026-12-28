using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.AccessControl;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Cleaner.Tests;

public sealed class WindowsRootDirectoryAllocationTests
{
    private const string GuidRoot = @"\\?\Volume{d163aa12-7adf-44bc-95f8-857fc3e88b1b}\";
    private static VolumeInventoryEntry Selected => new(GuidRoot, [@"X:\"], null, "NTFS",
        VolumeInventoryKind.Fixed, VolumeInventoryAvailability.Available, 10_000, 5_000, 5_000, null);

    [Fact]
    public void AdmissionRejectsNonFixedNonNtfsDriveAliasesAndNonRoot()
    {
        Assert.True(WindowsRootAllocationSelection.TryPlan(Selected, @"x:/", out var drive, out var guid));
        Assert.Equal(@"X:\", drive);
        Assert.Equal(GuidRoot, guid);
        foreach (var selection in new[]
        {
            Selected with { Kind = VolumeInventoryKind.Removable },
            Selected with { Kind = VolumeInventoryKind.Network },
            Selected with { FileSystem = "ReFS" },
            Selected with { Availability = VolumeInventoryAvailability.Partial },
            Selected with { LogicalId = @"X:\" },
            Selected with { LogicalId = GuidRoot.TrimEnd('\\') },
            Selected with { MountPaths = [@"Y:\"] }
        })
            Assert.False(WindowsRootAllocationSelection.TryPlan(selection, @"X:\", out _, out _));
        foreach (string path in new[]{@"X:\child", @"\\server\share", @"\\.\X:", @"Y:\", GuidRoot})
            Assert.False(WindowsRootAllocationSelection.TryPlan(Selected, path, out _, out _));
    }

    [Fact]
    public async Task ServiceDeniesBeforeNativeQueryWithoutConsentAndForUnsupportedSelection()
    {
        var service = new VolumeAnalysisService(new VolumeTraversalService(), observeRoot: (_, _, _) =>
            throw new InvalidOperationException("Native query must not start."));
        Assert.Equal(VolumeRootAllocationStatus.ConsentRequired, (await service.ObserveRootFileAllocationAsync(
            Selected, @"X:\", false)).Status);
        Assert.Equal(VolumeRootAllocationStatus.Unsupported, (await service.ObserveRootFileAllocationAsync(
            Selected with { Kind = VolumeInventoryKind.Network }, @"X:\", true)).Status);
        if (!OperatingSystem.IsWindows()) Assert.Equal(VolumeRootAllocationStatus.Unsupported,
            (await service.ObserveRootFileAllocationAsync(Selected, @"X:\", true)).Status);
    }

    [Fact]
    public async Task WindowsServiceBusyOrCancelledDoNotRunNativeQuery()
    {
        if (!OperatingSystem.IsWindows()) return;
        var service = new VolumeAnalysisService(new VolumeTraversalService(), () => null,
            (_, _, _) => throw new InvalidOperationException("Native query must not start."));
        Assert.Equal(VolumeRootAllocationStatus.Busy, (await service.ObserveRootFileAllocationAsync(
            Selected, @"X:\", true)).Status);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(VolumeRootAllocationStatus.Cancelled, (await service.ObserveRootFileAllocationAsync(
            Selected, @"X:\", true, cts.Token)).Status);
    }

    [Fact]
    public void ProjectionNeverExposesUnknownAsCompleteOrAnObservedSizeOnFailure()
    {
        var unknown = VolumeRootAllocationResult.FromObservation(new(WindowsDirectoryLookupStatus.Observed,
            new(1, 1, 0, 1, 1, 0, 0)));
        Assert.Equal(1, unknown.UnknownAllocationFiles);
        Assert.Null(unknown.KnownReportedAllocationBytes);
        Assert.Null(unknown.CompleteObservedRootFileAllocationBytes);
        var partial = VolumeRootAllocationResult.FromObservation(new(WindowsDirectoryLookupStatus.Observed,
            new(3, 2, 1, 1, 3, 1, 4096)));
        Assert.Equal<long?>(4096, partial.KnownReportedAllocationBytes);
        Assert.Null(partial.CompleteObservedRootFileAllocationBytes);
        Assert.Equal(3, partial.DirectoryEntriesNotIncluded);
        var failed = VolumeRootAllocationResult.FromObservation(new(WindowsDirectoryLookupStatus.ParentChanged));
        Assert.Equal(VolumeRootAllocationStatus.Unavailable, failed.Status);
        Assert.Null(failed.KnownReportedAllocationBytes);
        Assert.Null(failed.ObservedAtUtc);
    }

    [Fact]
    public void PrivilegeBufferRejectsBackupRestoreEvenIfDisabledAndMalformedBuffers()
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] buffer = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), 123);
        Assert.True(WindowsMetadataAclScope.TryConfirmExcluded(buffer, 111, 0, 222, 0));
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), 111);
        Assert.False(WindowsMetadataAclScope.TryConfirmExcluded(buffer, 111, 0, 222, 0));
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), 222);
        Assert.False(WindowsMetadataAclScope.TryConfirmExcluded(buffer, 111, 0, 222, 0));
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, uint.MaxValue);
        Assert.False(WindowsMetadataAclScope.TryConfirmExcluded(buffer, 111, 0, 222, 0));
        Assert.False(WindowsMetadataAclScope.TryConfirmExcluded(new byte[3], 111, 0, 222, 0));
    }

    [Fact]
    public void WindowsRestrictedScope_RespectsExplicitSyntheticAclDeny()
    {
        if (!OperatingSystem.IsWindows()) return;
        string created = Path.Combine(Path.GetTempPath(), "DiskPulse-acl-denied-fixture-" + Guid.NewGuid().ToString("N"));
        var directory = Directory.CreateDirectory(created);
        // Правила меняются только у отдельного каталога, созданного этим тестом.
        // В finally исходный ACL восстанавливается, не меняется ACL родителя.
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            Assert.NotNull(identity.User);
            string originalAccessSddl = directory.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            var deniedAcl = directory.GetAccessControl();
            deniedAcl.AddAccessRule(new FileSystemAccessRule(identity.User!,
                FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes, AccessControlType.Deny));
            try
            {
                directory.SetAccessControl(deniedAcl);
                bool? refused = WindowsMetadataAclScope.Run<bool?>(() =>
                {
                    Assert.True(WindowsMetadataAclScope.CurrentTokenExcludesBackupRestore());
                    using var handle = CreateFileW(created, 0x81u,
                        FileShare.Read | FileShare.Write | FileShare.Delete, IntPtr.Zero,
                        3u, 0x02000000u | 0x00200000u | 0x00100000u, IntPtr.Zero);
                    int error = Marshal.GetLastWin32Error();
                    return handle.IsInvalid && error == 5; // ERROR_ACCESS_DENIED
                }, null);
                Assert.Equal(true, refused);
            }
            finally
            {
                // SetAccessControl сохраняет только изменённые разделы. Простая
                // передача исходного объекта GetAccessControl может не записать DACL.
                // Заново загружаем исходное описание в свежий объект, явно помечая
                // Access секцию изменённой, даже если проверка выше упала.
                var restoreAcl = new DirectorySecurity();
                restoreAcl.SetSecurityDescriptorSddlForm(originalAccessSddl, AccessControlSections.Access);
                directory.SetAccessControl(restoreAcl);
            }
            var originalDescriptor = new RawSecurityDescriptor(originalAccessSddl);
            var restoredDescriptor = new RawSecurityDescriptor(
                directory.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
            Assert.NotNull(originalDescriptor.DiscretionaryAcl);
            Assert.NotNull(restoredDescriptor.DiscretionaryAcl);
            var originalDacl = new byte[originalDescriptor.DiscretionaryAcl!.BinaryLength];
            var restoredDacl = new byte[restoredDescriptor.DiscretionaryAcl!.BinaryLength];
            originalDescriptor.DiscretionaryAcl.GetBinaryForm(originalDacl, 0);
            restoredDescriptor.DiscretionaryAcl.GetBinaryForm(restoredDacl, 0);
            // Windows может нормализовать служебный флаг AutoInherited (AI).
            // Состав и порядок ACE, их наследование, защита DACL и остальные
            // флаги обязаны совпасть; игнорируем только этот служебный бит.
            Assert.Equal(originalDacl, restoredDacl);
            const ControlFlags ignored = ControlFlags.DiscretionaryAclAutoInherited;
            Assert.Equal(originalDescriptor.ControlFlags & ~ignored,
                restoredDescriptor.ControlFlags & ~ignored);
        }
        // Каталог заведомо пуст, не обходим его содержимое при удалении.
        finally { Directory.Delete(created, recursive: false); }
    }

    [Fact]
    public async Task WindowsServiceEntryPoint_RestrictedNativeSyntheticDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        string created = Path.Combine(Path.GetTempPath(), "DiskPulse-acl-allocation-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(created);
        try
        {
            File.WriteAllBytes(Path.Combine(created, "synthetic"), new byte[8193]);
            string drive = Path.GetPathRoot(created)!;
            var volume = new StringBuilder(64);
            Assert.True(GetVolumeNameForVolumeMountPointW(drive, volume, (uint)volume.Capacity));
            var selected = Selected with { LogicalId = volume.ToString(), MountPaths = [drive] };
            int calls = 0;
            var service = new VolumeAnalysisService(new VolumeTraversalService(), observeRoot: (_, _, token) =>
            {
                calls++;
                // Тест подменяет только приобретение корня: не обращается к
                // реальной корневой директории/тому хоста. Native reader, флаги,
                // ACL scope, bounded parser и DTO — те же, что в production.
                using var original = WindowsIdentity.GetCurrent();
                var originalUser = original.User;
                bool originalWithoutBackupRestore = WindowsMetadataAclScope.CurrentTokenExcludesBackupRestore();
                var denied = new VolumeRootAllocationResult(VolumeRootAllocationStatus.Unavailable);
                var result = WindowsMetadataAclScope.Run(() =>
                {
                    Assert.True(WindowsMetadataAclScope.CurrentTokenExcludesBackupRestore());
                    sbyte previousMode = WindowsPlaceholderExposure.ReadModeForDiagnostics();
                    var scopedResult = WindowsPlaceholderExposure.Run(() =>
                    {
                        Assert.Equal((sbyte)2, WindowsPlaceholderExposure.ReadModeForDiagnostics());
                        using var directory = CreateFileW(created, 0x81u,
                            FileShare.Read | FileShare.Write | FileShare.Delete, IntPtr.Zero,
                            3u, 0x02000000u | 0x00200000u | 0x00100000u, IntPtr.Zero);
                        Assert.False(directory.IsInvalid);
                        Assert.True(WindowsNtfsDirectoryMetadataReader.TryReadVerifiedState(directory, volume.ToString(), out var state));
                        return VolumeRootAllocationResult.FromObservation(
                            WindowsNtfsDirectoryMetadataReader.ObserveFileAllocation(directory, volume.ToString(), state, true, token));
                    }, denied);
                    Assert.Equal(previousMode, WindowsPlaceholderExposure.ReadModeForDiagnostics());
                    return scopedResult;
                }, denied);
                using var restored = WindowsIdentity.GetCurrent();
                Assert.Equal(originalUser, restored.User);
                Assert.Equal(originalWithoutBackupRestore, WindowsMetadataAclScope.CurrentTokenExcludesBackupRestore());
                return result;
            });
            var result = await service.ObserveRootFileAllocationAsync(selected, drive, explicitConsent: true);
            Assert.Equal(1, calls);
            Assert.Equal(VolumeRootAllocationStatus.Observed, result.Status);
            Assert.Equal(1, result.KnownAllocationFiles);
            Assert.True(result.KnownReportedAllocationBytes >= 8193L);
            Assert.Equal(result.KnownReportedAllocationBytes, result.CompleteObservedRootFileAllocationBytes);
        }
        finally { Directory.Delete(created, recursive: true); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder guid, uint size);
}
