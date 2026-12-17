using System.Runtime.CompilerServices;

namespace Tedd.Defrag.Core;

/// <summary>
/// Compact, zero-GC-reference table of all file streams on a volume.
/// Combines a normalized <see cref="PathTree"/>, a shared UTF-8 <see cref="StringSlab"/>,
/// a mutable <see cref="ExtentSlab"/>, a flat <see cref="FileEntry"/> array, and optional cold timestamp arrays.
/// </summary>
public sealed class FileTable
{
    private FileEntry[] _entries;
    private long[]? _createdTicks;
    private long[]? _modifiedTicks;
    private long[]? _compressedAllocatedSizes;
    private int _compressedAllocatedCount;
    private int _count;

    public FileTable(ReadOnlySpan<char> root, int initialFileCapacity = 1024, int initialDirectoryCapacity = 256,
        StringSlab? strings = null, ExtentSlab? extents = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialFileCapacity);
        Strings = strings ?? new StringSlab();
        Paths = new PathTree(root, initialDirectoryCapacity, Strings);
        Extents = extents ?? new ExtentSlab();
        _entries = new FileEntry[initialFileCapacity];
    }

    private FileTable(PathTree paths, StringSlab strings, ExtentSlab extents, FileEntry[] entries, int count,
        long[]? createdTicks, long[]? modifiedTicks, long[]? compressedAllocatedSizes, int compressedAllocatedCount)
    {
        Paths = paths;
        Strings = strings;
        Extents = extents;
        _entries = entries;
        _count = count;
        _createdTicks = createdTicks;
        _modifiedTicks = modifiedTicks;
        _compressedAllocatedSizes = compressedAllocatedSizes;
        _compressedAllocatedCount = compressedAllocatedCount;
    }

    public PathTree Paths { get; }
    public StringSlab Strings { get; }
    public ExtentSlab Extents { get; }
    public int Count => _count;
    public bool HasTimestamps => _createdTicks != null;

    public ref readonly FileEntry this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return ref _entries[index];
        }
    }

    /// <summary>Appends a file entry and returns its dense index.</summary>
    public int Add(ulong fileId, PathHandle path, StringHandle streamName, StreamFlags flags, long size,
        ReadOnlySpan<Extent> extents, long createdUtcTicks = 0, long modifiedUtcTicks = 0)
    {
        ExtentHandle extentHandle = Extents.Add(extents);
        return AddWithHandle(fileId, path, streamName, flags, size, extentHandle, createdUtcTicks, modifiedUtcTicks);
    }

    /// <summary>Appends a file entry with a pre-allocated <see cref="ExtentHandle"/> and returns its dense index.</summary>
    public int AddWithHandle(ulong fileId, PathHandle path, StringHandle streamName, StreamFlags flags, long size,
        ExtentHandle extents, long createdUtcTicks = 0, long modifiedUtcTicks = 0)
    {
        if (_count == _entries.Length)
            GrowEntries();

        int index = _count++;
        _entries[index] = new FileEntry(fileId, path, streamName, flags, size, extents);

        if (createdUtcTicks != 0 || modifiedUtcTicks != 0)
        {
            EnsureTimestampArrays();
            _createdTicks![index] = createdUtcTicks;
            _modifiedTicks![index] = modifiedUtcTicks;
        }
        else if (_createdTicks != null)
        {
            _createdTicks[index] = 0;
            _modifiedTicks![index] = 0;
        }

        return index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetCreatedUtcTicks(int index)
    {
        if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
        return _createdTicks != null ? _createdTicks[index] : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetModifiedUtcTicks(int index)
    {
        if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
        return _modifiedTicks != null ? _modifiedTicks[index] : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<Extent> GetExtents(int index) => Extents.GetSpan(this[index].Extents);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> GetLeafNameUtf8(int index) => Paths.GetLeafNameUtf8(this[index].Path);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> GetExtensionUtf8(int index) => Paths.GetExtensionUtf8(this[index].Path);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> GetStreamNameUtf8(int index) => Strings.GetUtf8Span(this[index].StreamName);

    public bool TryFormatPath(int index, Span<char> destination, out int charsWritten)
        => Paths.TryFormatPath(this[index].Path, destination, out charsWritten);

    public bool TryFormatPathUtf8(int index, Span<byte> destination, out int bytesWritten)
        => Paths.TryFormatPathUtf8(this[index].Path, destination, out bytesWritten);

    public string FormatPath(int index) => Paths.FormatPath(this[index].Path);

    public string FormatStreamName(int index) => Strings.GetString(this[index].StreamName);

    /// <summary>Updates a file's extents in-place when within capacity, or appends on growth.</summary>
    public void UpdateExtents(int index, ReadOnlySpan<Extent> updated)
    {
        if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
        ref FileEntry entry = ref _entries[index];
        entry.Extents = Extents.Update(entry.Extents, updated);
    }

    /// <summary>Applies a cluster move (split, remap, merge) directly on the file's slab-backed extents.</summary>
    public void ApplyMove(int index, long vcn, long destinationLcn, long clusters)
    {
        if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
        ref FileEntry entry = ref _entries[index];
        entry.Extents = Extents.ApplyMove(entry.Extents, vcn, destinationLcn, clusters);
    }

    /// <summary>Updates flags for a file entry.</summary>
    public void SetFlags(int index, StreamFlags flags)
    {
        if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
        _entries[index].Flags = flags;
    }

    /// <summary>Updates the logical size for a file entry.</summary>
    public void SetSize(int index, long size)
    {
        if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
        _entries[index].Size = size;
    }

    /// <summary>Records MFT-observed compression metadata and optional allocated byte size for a file entry.</summary>
    public void SetCompressionMetadata(int index, FileCompressionKind kind, long allocatedBytes = -1)
    {
        if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
        ref FileEntry entry = ref _entries[index];
        entry.CompressionKind = kind;
        if (allocatedBytes >= 0)
        {
            if (entry.CompressedSizeIndex >= 0)
            {
                _compressedAllocatedSizes![entry.CompressedSizeIndex] = allocatedBytes;
            }
            else
            {
                if (_compressedAllocatedSizes == null)
                    _compressedAllocatedSizes = new long[256];
                else if (_compressedAllocatedCount == _compressedAllocatedSizes.Length)
                    Array.Resize(ref _compressedAllocatedSizes, checked(_compressedAllocatedSizes.Length * 2));

                int slot = _compressedAllocatedCount++;
                _compressedAllocatedSizes[slot] = allocatedBytes;
                entry.CompressedSizeIndex = slot;
            }
        }
    }

    /// <summary>Returns the MFT-observed compressed/allocated byte size for a file entry, if recorded.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetCompressedAllocatedSize(int index, out long allocatedBytes)
    {
        int slot = this[index].CompressedSizeIndex;
        if (slot >= 0)
        {
            allocatedBytes = _compressedAllocatedSizes![slot];
            return true;
        }
        allocatedBytes = 0;
        return false;
    }

    /// <summary>
    /// Creates an isolated mutable snapshot for UI/explorer queries.
    /// Shares the immutable <see cref="Paths"/> and <see cref="Strings"/> arenas with zero copying,
    /// while cloning only the mutable <see cref="FileEntry"/> array and <see cref="ExtentSlab"/>.
    /// </summary>
    public FileTable CloneForSnapshot()
    {
        var entriesCopy = new FileEntry[_count];
        Array.Copy(_entries, entriesCopy, _count);
        long[]? createdCopy = _createdTicks != null ? _createdTicks.AsSpan(0, _count).ToArray() : null;
        long[]? modifiedCopy = _modifiedTicks != null ? _modifiedTicks.AsSpan(0, _count).ToArray() : null;
        long[]? compCopy = _compressedAllocatedSizes != null ? _compressedAllocatedSizes.AsSpan(0, _compressedAllocatedCount).ToArray() : null;
        return new FileTable(Paths, Strings, Extents.Clone(), entriesCopy, _count, createdCopy, modifiedCopy, compCopy, _compressedAllocatedCount);
    }

    /// <summary>Materializes a legacy <see cref="FileLayout"/> record for a single entry.</summary>
    public FileLayout MaterializeFileLayout(int index)
    {
        ref readonly FileEntry entry = ref this[index];
        return new FileLayout(
            entry.FileId,
            Paths.FormatPath(entry.Path),
            Strings.GetString(entry.StreamName),
            entry.Flags,
            entry.Size,
            GetCreatedUtcTicks(index),
            GetModifiedUtcTicks(index),
            Extents.GetSpan(entry.Extents).ToArray());
    }

    /// <summary>
    /// Builds a normalized <see cref="FileTable"/> from legacy <see cref="FileLayout"/> records
    /// (deduplicating directory segments into <see cref="Paths"/> and stream names into <see cref="Strings"/>).
    /// </summary>
    public static FileTable FromFileLayouts(ReadOnlySpan<char> root, ReadOnlySpan<FileLayout> files)
    {
        int initialCap = Math.Max(16, files.Length);
        var table = new FileTable(root, initialFileCapacity: initialCap, initialDirectoryCapacity: Math.Max(16, files.Length / 8));
        string rootTrimmed = root.TrimEnd('\\').ToString();
        var dirCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [rootTrimmed] = table.Paths.RootDir };
        var streamCache = new Dictionary<string, StringHandle>(StringComparer.Ordinal) { [""] = StringHandle.Empty };

        foreach (FileLayout file in files)
        {
            string normalized = file.Path.Replace('/', '\\');
            int lastSep = normalized.LastIndexOf('\\');
            int parentDir;
            ReadOnlySpan<char> leaf;
            if (lastSep < 0)
            {
                parentDir = -1;
                leaf = normalized.AsSpan();
            }
            else
            {
                parentDir = GetOrCreateDirectory(table.Paths, dirCache, normalized.AsSpan(0, lastSep));
                leaf = normalized.AsSpan(lastSep + 1);
            }

            if (!streamCache.TryGetValue(file.StreamName, out StringHandle streamHandle))
            {
                streamHandle = table.Strings.Add(file.StreamName);
                streamCache[file.StreamName] = streamHandle;
            }

            PathHandle pathHandle = table.Paths.AddFile(parentDir, leaf);
            table.Add(file.FileId, pathHandle, streamHandle, file.Flags, file.Size, file.Extents,
                file.CreatedUtcTicks, file.ModifiedUtcTicks);
        }

        return table;
    }

    private static int GetOrCreateDirectory(PathTree tree, Dictionary<string, int> cache, ReadOnlySpan<char> dirPath)
    {
        ReadOnlySpan<char> trimmed = dirPath.TrimEnd('\\');
        string key = trimmed.ToString();
        if (cache.TryGetValue(key, out int existing)) return existing;

        int lastSep = trimmed.LastIndexOf('\\');
        int dirId;
        if (lastSep < 0)
        {
            dirId = tree.AddUnlinkedDirectory(trimmed);
        }
        else
        {
            int parent = GetOrCreateDirectory(tree, cache, trimmed.Slice(0, lastSep));
            dirId = tree.AddDirectory(parent, trimmed.Slice(lastSep + 1));
        }

        cache[key] = dirId;
        return dirId;
    }

    private void GrowEntries()
    {
        int newCapacity = checked(_entries.Length * 2);
        Array.Resize(ref _entries, newCapacity);
        if (_createdTicks != null)
        {
            Array.Resize(ref _createdTicks, newCapacity);
            Array.Resize(ref _modifiedTicks, newCapacity);
        }
    }

    private void EnsureTimestampArrays()
    {
        if (_createdTicks != null) return;
        _createdTicks = new long[_entries.Length];
        _modifiedTicks = new long[_entries.Length];
    }
}
