using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Cleaner;

/// <summary>Синхронный владелец подтверждённой цепочки каталогов. Ни один
/// handle не передаётся наружу или в UI; только verified FileID дочерних
/// каталогов из завершённого наблюдения текущего родителя.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsNativeAllocationTree
{
    internal static VolumeNtfsTreeAllocationResult Observe(VolumeInventoryEntry selected, string root, CancellationToken token) =>
        WindowsRootDirectoryAllocation.WithVerifiedRoot(selected, root, token,
            (directory, guid, state) =>
            {
                using var scope = new WindowsNativeAllocationTreeDirectory(directory, guid, state, ownsHandle: false);
                return WindowsAllocationTreeObservation.Read(scope, token);
            },
            new VolumeNtfsTreeAllocationResult(VolumeNtfsTreeAllocationStatus.Unsupported),
            new VolumeNtfsTreeAllocationResult(VolumeNtfsTreeAllocationStatus.Unavailable),
            new VolumeNtfsTreeAllocationResult(VolumeNtfsTreeAllocationStatus.Cancelled));
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsNativeAllocationTreeDirectory : IWindowsAllocationTreeDirectory
{
    private readonly SafeFileHandle _directory;
    private readonly string _guid;
    private readonly bool _owns;
    private HashSet<WindowsDirectoryMetadataObservation>? _latest;
    private bool _disposed;

    internal WindowsNativeAllocationTreeDirectory(SafeFileHandle directory, string guid,
        WindowsNtfsDirectoryState state, bool ownsHandle)
    {
        _directory = directory;
        _guid = guid;
        _owns = ownsHandle;
        State = state;
    }

    public WindowsNtfsDirectoryState State { get; }

    public bool StillVerified() =>
        !_disposed && WindowsNtfsDirectoryMetadataReader.TryReadVerifiedTreeState(_directory, _guid, out var actual) && actual == State;

    public WindowsAllocationDirectoryRead Read(int remainingRecords, TimeSpan remainingDuration, CancellationToken token)
    {
        _latest?.Clear();
        _latest = null;
        if (_disposed) return new(WindowsDirectoryLookupStatus.ParentUnavailable);
        var read = WindowsNtfsDirectoryMetadataReader.ReadTreeChildren(_directory, _guid, State, remainingRecords, remainingDuration, token);
        if (read.Status == WindowsDirectoryLookupStatus.Observed && read.Entries is not null)
        {
            // Сохраняются только объекты точного текущего наблюдения.
            // Проверка по ссылочной identity не даёт подать произвольный ID.
            _latest = new HashSet<WindowsDirectoryMetadataObservation>(
                read.Entries.Where(x => x.IsDirectory), ReferenceEqualityComparer.Instance);
        }
        return read;
    }

    public IWindowsAllocationTreeDirectory? OpenObservedChild(WindowsDirectoryMetadataObservation entry, CancellationToken token)
    {
        if (_disposed || _latest is null || !_latest.Remove(entry) || token.IsCancellationRequested)
            return null;
        var child = WindowsNtfsDirectoryMetadataReader.OpenObservedDirectory(_directory, _guid, State,
            entry, token, out var state);
        if (child is null) return null;
        return new WindowsNativeAllocationTreeDirectory(child, _guid, state, ownsHandle: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _latest?.Clear();
        _latest = null;
        if (_owns) _directory.Dispose();
    }
}
