using Microsoft.Win32.SafeHandles;
using Tedd.Defrag.Core;

namespace Tedd.Defrag.Windows;

public sealed class FatVolume : IDisposable
{
    public SafeFileHandle Handle { get; }
    public VolumeInfo Info { get; }
    public long TotalClusters { get; }

    public FatVolume(string root, bool write = false)
    {
        Info = VolumeDiscovery.Get(root);
        if (!FileSystemCapabilities.IsFat(Info.FileSystem))
            throw new NotSupportedException("FAT relocation requires a FAT12, FAT16 or FAT32 volume.");
        Handle = NativeIo.Open(VolumeDiscovery.Device(root), write);
        try
        {
            TotalClusters = VolumeBitmap.QueryTotalClusters(Handle);
        }
        catch
        {
            Handle.Dispose();
            throw;
        }
    }

    public bool IsDirty() => VolumeOperations.IsDirty(Handle);

    public byte[] ReadBitmap(int memoryMiB, Action<double>? progress, CancellationToken token, Action<ScanMapUpdate>? mapProgress = null)
        => VolumeBitmap.Read(Handle, TotalClusters, memoryMiB, progress, token, mapProgress);

    public void Move(SafeFileHandle file, PlannedMove move, SafeFileHandle? volumeHandle = null)
        => VolumeOperations.Move(volumeHandle ?? Handle, file, move, TotalClusters);

    public void Dispose() => Handle.Dispose();
}
