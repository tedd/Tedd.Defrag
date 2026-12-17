using System.Runtime.InteropServices;

namespace Tedd.Defrag.Core;

/// <summary>
/// Compact 48-byte value-type representation of a file stream in a scanned volume.
/// Contains zero GC references: paths live in <see cref="PathTree"/>, stream names in <see cref="StringSlab"/>,
/// and cluster runs in <see cref="ExtentSlab"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FileEntry
{
    private const StreamFlags ImmovableMask =
        StreamFlags.Sparse | StreamFlags.Compressed | StreamFlags.Encrypted |
        StreamFlags.ReparsePoint | StreamFlags.Incomplete | StreamFlags.HardLinked |
        StreamFlags.Excluded | StreamFlags.Resident | StreamFlags.AnalysisOnly;

    public ulong FileId;
    public long Size;
    public PathHandle Path;
    public ExtentHandle Extents;
    public StringHandle StreamName;
    public ushort RawFlags;
    private ushort _reserved;
    private int _padding;

    public FileEntry(ulong fileId, PathHandle path, StringHandle streamName, StreamFlags flags, long size, ExtentHandle extents)
    {
        FileId = fileId;
        Size = size;
        Path = path;
        Extents = extents;
        StreamName = streamName;
        RawFlags = (ushort)flags;
        _reserved = 0;
        _padding = 0;
    }

    public StreamFlags Flags
    {
        readonly get => (StreamFlags)RawFlags;
        set => RawFlags = (ushort)value;
    }

    public readonly bool Fragmented => Extents.Count > 1;
    public readonly bool Movable => Extents.Count > 0 && (Flags & ImmovableMask) == 0;
}
