using System.Runtime.InteropServices;

namespace Tedd.Defrag.Core;

/// <summary>
/// Compact 1-byte MFT-observed compression state stored inside <see cref="FileEntry"/> without increasing struct size.
/// Values 3..7 represent WOF external backing and may be combined with <see cref="NtfsFlag"/> when NTFS compression is also set.
/// </summary>
public enum FileCompressionKind : byte
{
    Unknown = 0,
    NotCompressed = 1,
    Ntfs = 2,
    WofXpress4K = 3,
    WofLzx = 4,
    WofXpress8K = 5,
    WofXpress16K = 6,
    WofWim = 7,
    BaseMask = 0x7F,
    NtfsFlag = 0x80
}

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
    public FileCompressionKind CompressionKind;
    private byte _reserved;
    public int CompressedSizeIndex;

    public FileEntry(ulong fileId, PathHandle path, StringHandle streamName, StreamFlags flags, long size, ExtentHandle extents,
        FileCompressionKind compressionKind = FileCompressionKind.Unknown, int compressedSizeIndex = -1)
    {
        FileId = fileId;
        Size = size;
        Path = path;
        Extents = extents;
        StreamName = streamName;
        RawFlags = (ushort)flags;
        CompressionKind = compressionKind;
        _reserved = 0;
        CompressedSizeIndex = compressedSizeIndex;
    }

    public StreamFlags Flags
    {
        readonly get => (StreamFlags)RawFlags;
        set => RawFlags = (ushort)value;
    }

    public readonly bool Fragmented => Extents.Count > 1;
    public readonly bool Movable => Extents.Count > 0 && (Flags & ImmovableMask) == 0;
}
