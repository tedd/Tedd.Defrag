using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using Tedd.Defrag.Core;
using Tedd.Defrag.Windows;

namespace Tedd.Defrag.Engine.FileSystems;

internal sealed class RefsJobVolume(VolumeInfo info, bool write = false) : IJobVolume
{
    private readonly Lock _openLock = new();
    private readonly ConcurrentBag<SafeFileHandle> _moveHandles = [];
    private RefsVolume? _volume;

    public VolumeInfo Info => _volume?.Info ?? info;

    private RefsVolume EnsureOpen()
    {
        if (_volume != null) return _volume;
        lock (_openLock)
        {
            _volume ??= new RefsVolume(info.Root, write);
            return _volume;
        }
    }

    public bool IsDirty() => EnsureOpen().IsDirty();

    public VolumeLayout Scan(JobRequest request, Action<double, long, string> progress, Action checkpoint,
        CancellationToken token, Action<WorkProgress>? diagnostics = null, Action<ScanMapUpdate>? mapProgress = null)
        => new RefsScanner().Scan(VolumeDiscovery.Get(Info.Root), request, progress, checkpoint, token, diagnostics, mapProgress);

    public byte[] ReadBitmap(JobRequest request, Action checkpoint, CancellationToken token)
        => EnsureOpen().ReadBitmap(request.Resources.MemoryMiB, _ => checkpoint(), token);

    public void ExecuteMove(FileLayout file, PlannedMove move, PathRules rules, bool verifyResult)
    {
        if (file.StreamName.Length > 0)
            throw new MovePreconditionException("ReFS custom relocation does not move named alternate data streams.");

        var volume = EnsureOpen();
        SafeFileHandle? pendingHandle = null;
        try
        {
            pendingHandle = NativeIo.Open(file.Path);
            string path = FileSystemQueries.FinalPath(pendingHandle);
            uint attributes = FileSystemQueries.Attributes(pendingHandle);
            if (!path.Equals(file.Path, StringComparison.OrdinalIgnoreCase) ||
                !path.StartsWith(volume.Info.Root, StringComparison.OrdinalIgnoreCase) ||
                !rules.IsSelected(path) || rules.IsExcluded(path) ||
                (attributes & (0x10u | 0x400u | 0x800u | 0x200u | 0x4000u)) != 0)
                throw new IOException("Current path, attributes, selection or exclusions prohibit this move.");

            ExtentRefCount[] refExtents = FileSystemQueries.RetrievalPointersWithRefCount(pendingHandle);
            if (refExtents.Any(e => e.IsShared))
                throw new IOException("File contains shared or block-cloned extents (RefCount > 1).");

            Extent[] extents = refExtents.Select(e => e.ToExtent()).ToArray();
            if (!LayoutMutation.Matches(extents, move.Vcn, move.SourceLcn, move.Clusters))
                throw new IOException("Source extent changed since planning.");
        }
        catch (Exception exception) when (exception is IOException or Win32Exception or InvalidOperationException)
        {
            pendingHandle?.Dispose();
            throw new MovePreconditionException(exception.Message, exception);
        }

        using var handle = pendingHandle!;
        if (!_moveHandles.TryTake(out var volumeHandle))
            volumeHandle = NativeIo.Open(VolumeDiscovery.Device(volume.Info.Root), write: true);
        try { volume.Move(handle, move, volumeHandle); }
        finally { _moveHandles.Add(volumeHandle); }

        // Always verify ReFS cluster moves via retrieval pointers.
        if (!LayoutMutation.Matches(FileSystemQueries.RetrievalPointers(handle), move.Vcn, move.DestinationLcn, move.Clusters))
            throw new IOException("Move result could not be verified; fresh analysis required.");
    }

    public void Dispose()
    {
        while (_moveHandles.TryTake(out var handle)) handle.Dispose();
        _volume?.Dispose();
    }
}
