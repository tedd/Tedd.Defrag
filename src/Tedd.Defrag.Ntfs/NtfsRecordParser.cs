using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Tedd.Defrag.Core;

namespace Tedd.Defrag.Ntfs;

public sealed record NtfsName(ulong ParentId, string Name, byte Namespace);
public sealed record NtfsStream(uint Type, string Name, long Size, Extent[] Extents, bool Incomplete);
public sealed record AttributeReference(uint Type, ulong FileId, long FirstVcn, string Name);
public sealed record NtfsRecord(ulong FileId, ulong BaseFileId, ushort LinkCount, StreamFlags Flags,
    NtfsName[] Names, NtfsStream[] Streams, long Created, long Modified, bool AttributeList, AttributeReference[] References,
    FileCompressionKind CompressionKind = FileCompressionKind.Unknown, long WofCompressedBytes = -1);

/// <summary>Read-only FILE record parser. Bounds, USA fixups, signed run deltas and extension records are validated.
/// Raw metadata is an observation only; execution must obtain fresh retrieval pointers from NTFS.</summary>
public static class NtfsRecordParser
{
    // NTFS uses a fixed 512-byte protection stride, independent of the device sector size.
    private const int FixupStride = 512;

    private static bool ValidateFixupArray(ReadOnlySpan<byte> record, out int offset, out int count)
    {
        offset = count = 0;
        if (record.Length < FixupStride || (record.Length & (FixupStride - 1)) != 0 || U32(record, 0) != 0x454C4946u) return false;
        offset = U16(record, 4); count = U16(record, 6);
        return count == record.Length / FixupStride + 1 && offset >= 42 && (offset & 1) == 0
            && offset <= FixupStride - 2 - count * 2 && offset + count * 2 <= U16(record, 20);
    }

    /// <summary>Validate every raw-record trailer before restoring any bytes. Never use on an FSCTL-returned record.</summary>
    public static bool ApplyFixups(Span<byte> record)
    {
        if (!ValidateFixupArray(record, out int offset, out int count)) return false;
        ref byte r0 = ref MemoryMarshal.GetReference(record);
        ushort signature = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref r0, offset));
        for (int i = 1; i < count; i++)
            if (Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref r0, i * FixupStride - 2)) != signature) return false;
        for (int i = 1; i < count; i++)
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref r0, i * FixupStride - 2),
                Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref r0, offset + i * 2)));
        return true;
    }

    /// <summary>Parse bytes read directly from the volume, validating and restoring their update sequence array.</summary>
    public static bool TryParse(Span<byte> record, long recordNumber, long totalClusters, out NtfsRecord? result)
    {
        result = null;
        return ApplyFixups(record) && TryParseRestored(record, recordNumber, totalClusters, out result);
    }

    /// <summary>Parse FSCTL_GET_NTFS_FILE_RECORD output. NTFS has already validated and restored its trailers.
    /// This is deliberately separate from raw parsing; a failed raw fixup must never fall back to this path.</summary>
    public static bool TryParseFileSystemRecord(ReadOnlySpan<byte> record, long recordNumber, long totalClusters, out NtfsRecord? result)
    {
        result = null;
        return ValidateFixupArray(record, out _, out _) && TryParseRestored(record, recordNumber, totalClusters, out result);
    }

    private static bool TryParseRestored(ReadOnlySpan<byte> record, long recordNumber, long totalClusters, out NtfsRecord? result)
    {
        result = null;
        if (recordNumber is < 0 or > 0xFFFFFFFFFFFF || totalClusters <= 0) return false;
        ushort headerFlags = U16(record, 22);
        if ((headerFlags & 1) == 0) return false;
        uint usedRaw = U32(record, 24); if (usedRaw > record.Length) return false;
        int used = (int)usedRaw, offset = U16(record, 20);
        if (used > record.Length || used < 48 || offset < 48 || offset >= used) return false;
        ulong id = ((ulong)U16(record, 16) << 48) | ((ulong)recordNumber & 0xFFFFFFFFFFFF);
        StreamFlags flags = (headerFlags & 2) != 0 ? StreamFlags.Directory : 0;
        if (recordNumber < 16) flags |= StreamFlags.Metadata;
        ushort links = U16(record, 18);
        NtfsName? name0 = null, name1 = null;
        List<NtfsName>? extraNames = null;
        NtfsStream? stream0 = null;
        List<NtfsStream>? extraStreams = null;
        List<AttributeReference>? references = null;
        long created = 0, modified = 0; bool attrList = false, terminated = false;
        bool sawReparsePoint = false, defaultDataNtfsCompressed = false;
        FileCompressionKind reparseCompression = FileCompressionKind.Unknown;
        long wofCompressedBytes = -1;
        try
        {
            while (offset <= used - 4)
            {
                uint type = U32(record, offset);
                if (type == uint.MaxValue) { terminated = true; break; }
                if (offset > used - 16) return false;
                int len = checked((int)U32(record, offset + 4));
                if (len < 24 || len > used - offset || (len & 7) != 0) return false;
                var attr = record.Slice(offset, len);
                bool nonresident = attr[8] != 0;
                int nameLength = attr[9] * 2, nameOffset = U16(attr, 10);
                if (nameLength > 0 && (nameOffset < 16 || nameOffset > len - nameLength)) return false;
                ushort attrFlags = U16(attr, 12);
                if (type == 0x20) attrList = true;
                if (!nonresident)
                {
                    int valueLen = checked((int)U32(attr, 16)), valueOffset = U16(attr, 20);
                    if (valueOffset < 24 || valueLen > len - valueOffset) return false;
                    var value = attr.Slice(valueOffset, valueLen);
                    if (type == 0x20)
                    {
                        var parsedRefs = ParseAttributeList(value);
                        if (parsedRefs.Length > 0) (references ??= []).AddRange(parsedRefs);
                    }
                    else if (type == 0x30 && value.Length >= 66)
                    {
                        int chars = value[64];
                        if (chars * 2 > value.Length - 66) return false;
                        var fn = new NtfsName(U64(value, 0), Encoding.Unicode.GetString(value.Slice(66, chars * 2)), value[65]);
                        if (extraNames != null) extraNames.Add(fn);
                        else if (name0 == null) name0 = fn;
                        else if (name1 == null) name1 = fn;
                        else { extraNames = new List<NtfsName>(4) { name0, name1, fn }; }
                    }
                    else if (type == 0x10 && value.Length >= 36)
                    {
                        created = I64(value, 0); modified = I64(value, 8);
                        uint fa = U32(value, 32);
                        if ((fa & 0x400) != 0) flags |= StreamFlags.ReparsePoint;
                        if ((fa & 0x4000) != 0) flags |= StreamFlags.Encrypted;
                    }
                    else if (type == 0xC0 && value.Length >= 8)
                    {
                        sawReparsePoint = true;
                        reparseCompression = ParseWofReparsePoint(value);
                    }
                    else if (type == 0x80 && nameLength == 34 && IsWofCompressedDataName(attr.Slice(nameOffset, nameLength)))
                    {
                        wofCompressedBytes = valueLen;
                    }
                }
                else
                {
                    if (len < 64) return false;
                    long first = I64(attr, 16), last = I64(attr, 24), size = I64(attr, 48);
                    int runOffset = U16(attr, 32);
                    if (first < 0 || last < first || runOffset < 64 || runOffset >= len || size < 0) return false;
                    if (!TryDecodeRuns(attr[runOffset..], first, totalClusters, out var extents)) return false;
                    if (extents.Length == 0 || extents[^1].Vcn + extents[^1].Length != checked(last + 1)) return false;
                    if ((attrFlags & 1) != 0) flags |= StreamFlags.Compressed;
                    if ((attrFlags & 0x8000) != 0) flags |= StreamFlags.Sparse;
                    if ((attrFlags & 0x4000) != 0) flags |= StreamFlags.Encrypted;
                    if (type is 0x80 or 0xA0 or 0xB0 or 0x20)
                    {
                        if (type == 0x80 && first == 0)
                        {
                            if (nameLength == 0 && (attrFlags & 1) != 0)
                                defaultDataNtfsCompressed = true;
                            else if (nameLength == 34 && IsWofCompressedDataName(attr.Slice(nameOffset, nameLength)))
                                wofCompressedBytes = size;
                        }
                        string name = nameLength == 0 ? "" : Encoding.Unicode.GetString(attr.Slice(nameOffset, nameLength));
                        var st = new NtfsStream(type, name, size, extents, first != 0);
                        if (extraStreams != null) extraStreams.Add(st);
                        else if (stream0 == null) stream0 = st;
                        else { extraStreams = new List<NtfsStream>(4) { stream0, st }; }
                    }
                }
                offset += len;
            }
        }
        catch (Exception e) when (e is OverflowException or ArgumentOutOfRangeException or IOException) { return false; }
        if (!terminated) return false;
        if (attrList) flags |= StreamFlags.Incomplete;
        if (IsHardLinked(links, name0, name1, extraNames, attrList)) flags |= StreamFlags.HardLinked;
        NtfsName[] namesArray = extraNames != null ? extraNames.ToArray()
            : name1 != null ? [name0!, name1]
            : name0 != null ? [name0] : [];
        NtfsStream[] streamsArray = extraStreams != null ? extraStreams.ToArray()
            : stream0 != null ? [stream0] : [];
        FileCompressionKind compressionKind = ResolveCompressionKind(
            flags, attrList, sawReparsePoint, reparseCompression, defaultDataNtfsCompressed, wofCompressedBytes);
        result = new(id, U64(record, 32), links, flags, namesArray, streamsArray, created, modified, attrList,
            references == null ? [] : references.ToArray(), compressionKind, wofCompressedBytes);
        return true;
    }

    private static FileCompressionKind ParseWofReparsePoint(ReadOnlySpan<byte> value)
    {
        uint reparseTag = U32(value, 0);
        if (reparseTag != 0x80000017u) // IO_REPARSE_TAG_WOF
            return FileCompressionKind.NotCompressed;
        if (value.Length < 16 || U32(value, 8) != 1)
            return FileCompressionKind.Unknown;
        uint provider = U32(value, 12);
        if (provider == 2) // WOF_PROVIDER_FILE
        {
            if (value.Length < 24 || U32(value, 16) != 1)
                return FileCompressionKind.Unknown;
            return U32(value, 20) switch
            {
                0 => FileCompressionKind.WofXpress4K,
                1 => FileCompressionKind.WofLzx,
                2 => FileCompressionKind.WofXpress8K,
                3 => FileCompressionKind.WofXpress16K,
                _ => FileCompressionKind.Unknown
            };
        }
        return provider == 1 ? FileCompressionKind.WofWim : FileCompressionKind.Unknown;
    }

    private static bool IsWofCompressedDataName(ReadOnlySpan<byte> utf16Name) =>
        MemoryMarshal.Cast<byte, char>(utf16Name).SequenceEqual("WofCompressedData");

    private static FileCompressionKind ResolveCompressionKind(
        StreamFlags flags, bool attrList, bool sawReparsePoint, FileCompressionKind reparseCompression,
        bool defaultDataNtfsCompressed, long wofCompressedBytes)
    {
        if (attrList || (flags & StreamFlags.Directory) != 0)
            return FileCompressionKind.Unknown;

        bool ntfs = defaultDataNtfsCompressed || (flags & StreamFlags.Compressed) != 0;
        if (reparseCompression is >= FileCompressionKind.WofXpress4K and <= FileCompressionKind.WofXpress16K)
        {
            if (wofCompressedBytes < 0) return FileCompressionKind.Unknown;
            return ntfs ? reparseCompression | FileCompressionKind.NtfsFlag : reparseCompression;
        }
        if (reparseCompression == FileCompressionKind.NotCompressed)
            return ntfs ? FileCompressionKind.Ntfs : FileCompressionKind.NotCompressed;
        if (!sawReparsePoint && (flags & StreamFlags.ReparsePoint) == 0 && ntfs)
            return FileCompressionKind.Ntfs;
        return FileCompressionKind.Unknown;
    }
    /// <summary>The header link count includes a separate 8.3 DOS name (namespace 2), which is
    /// not a hard link. Count names other than DOS-only ones when this record holds all of them.
    /// With an attribute list, names can live in extension records; keep the header count.</summary>
    private static bool IsHardLinked(ushort links, NtfsName? name0, NtfsName? name1, List<NtfsName>? extraNames, bool attributeList)
    {
        if (attributeList || name0 == null) return links > 1;
        if (extraNames == null)
        {
            int linked = name0.Namespace != 2 ? 1 : 0;
            if (name1 != null && name1.Namespace != 2) linked++;
            return linked > 1;
        }
        int count = 0;
        foreach (var name in extraNames)
            if (name.Namespace != 2 && ++count > 1) return true;
        return false;
    }
    public static AttributeReference[] ParseAttributeList(ReadOnlySpan<byte> data)
    {
        var entries = new List<AttributeReference>(); int p = 0;
        while (p <= data.Length - 26)
        {
            uint type = U32(data, p); if (type is 0 or uint.MaxValue) break;
            int n = U16(data, p + 4), chars = data[p + 6], offset = data[p + 7];
            if (n < 26 || n > data.Length - p || (chars != 0 && (offset < 26 || offset + chars * 2 > n))) throw new IOException("Malformed NTFS attribute list.");
            entries.Add(new(type, U64(data, p + 16), I64(data, p + 8), chars == 0 ? "" : Encoding.Unicode.GetString(data.Slice(p + offset, chars * 2)))); p += n;
        }
        return entries.ToArray();
    }
    public static bool TryDecodeRuns(ReadOnlySpan<byte> runlist, long firstVcn, long totalClusters, out Extent[] extents)
    {
        extents = [];
        Span<Extent> stackRuns = stackalloc Extent[8];
        int stackCount = 0;
        List<Extent>? overflow = null;
        long vcn = firstVcn, lcn = 0;
        int pos = 0, len = runlist.Length;
        ref byte r0 = ref MemoryMarshal.GetReference(runlist);
        try
        {
            while (pos < len)
            {
                byte header = Unsafe.Add(ref r0, pos++);
                if (header == 0)
                {
                    extents = overflow != null ? overflow.ToArray()
                        : stackCount == 0 ? [] : stackRuns[..stackCount].ToArray();
                    return true;
                }
                int n = header & 15, d = header >> 4;
                if (n is < 1 or > 8 || d > 8 || pos > len - n - d) return false;
                ulong size;
                if (BitConverter.IsLittleEndian && pos <= len - 8)
                {
                    ulong raw = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r0, pos));
                    size = n == 8 ? raw : raw & ((1UL << (n * 8)) - 1UL);
                    pos += n;
                }
                else
                {
                    size = 0;
                    for (int i = 0; i < n; i++) size |= (ulong)Unsafe.Add(ref r0, pos++) << (8 * i);
                }
                if (size == 0 || size > long.MaxValue) return false;
                long delta = 0;
                if (d > 0)
                {
                    if (BitConverter.IsLittleEndian && pos <= len - 8)
                    {
                        long raw = Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref r0, pos));
                        int shift = (8 - d) * 8;
                        delta = (raw << shift) >> shift;
                        pos += d;
                    }
                    else
                    {
                        for (int i = 0; i < d; i++) delta |= (long)Unsafe.Add(ref r0, pos++) << (8 * i);
                        if (d < 8 && (Unsafe.Add(ref r0, pos - 1) & 128) != 0) delta |= -1L << (d * 8);
                    }
                    lcn = checked(lcn + delta);
                    if (lcn < 0 || lcn > totalClusters - (long)size) return false;
                }
                var extent = new Extent(vcn, d == 0 ? -1 : lcn, (long)size);
                vcn = checked(vcn + (long)size);
                if (overflow != null)
                {
                    overflow.Add(extent);
                    if (overflow.Count > 65536) return false;
                }
                else if (stackCount < 8)
                {
                    stackRuns[stackCount++] = extent;
                }
                else
                {
                    overflow = new List<Extent>(32);
                    overflow.AddRange(stackRuns);
                    overflow.Add(extent);
                }
            }
        }
        catch (OverflowException) { return false; }
        return false;
    }
    private static ushort U16(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadUInt16LittleEndian(s[i..]);
    private static uint U32(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadUInt32LittleEndian(s[i..]);
    private static ulong U64(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadUInt64LittleEndian(s[i..]);
    private static long I64(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadInt64LittleEndian(s[i..]);
}
