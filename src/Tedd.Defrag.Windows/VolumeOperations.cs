using System.Buffers.Binary;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using Tedd.Defrag.Core;
using Windows.Win32;
using Windows.Win32.System.Ioctl;

namespace Tedd.Defrag.Windows;

public static unsafe class VolumeOperations
{
    public static bool IsDirty(SafeFileHandle volumeHandle)
    {
        Span<byte> output = stackalloc byte[4];
        int n = NativeIo.Control(volumeHandle, PInvoke.FSCTL_IS_VOLUME_DIRTY, [], output);
        if (n < 4) throw new IOException("Cannot determine volume dirty state.");
        return (BinaryPrimitives.ReadUInt32LittleEndian(output) & 1) != 0;
    }

    public static void Move(SafeFileHandle volumeHandle, SafeFileHandle fileHandle, PlannedMove move, long totalClusters)
    {
        if (move.Clusters is <= 0 or > uint.MaxValue || move.DestinationLcn < 0 || move.DestinationLcn > totalClusters - move.Clusters)
            throw new ArgumentOutOfRangeException(nameof(move));
        MOVE_FILE_DATA data = new()
        {
            FileHandle = new(fileHandle.DangerousGetHandle()),
            StartingVcn = move.Vcn,
            StartingLcn = move.DestinationLcn,
            ClusterCount = (uint)move.Clusters
        };
        var input = new ReadOnlySpan<byte>(&data, sizeof(MOVE_FILE_DATA));
        NativeIo.Control(volumeHandle, PInvoke.FSCTL_MOVE_FILE, input, [], out int error);
        GC.KeepAlive(fileHandle);
        if (error != 0) throw new Win32Exception(error);
    }
}
