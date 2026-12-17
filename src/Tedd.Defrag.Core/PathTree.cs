using System.Runtime.CompilerServices;
using System.Text;

namespace Tedd.Defrag.Core;

/// <summary>
/// A normalized directory node stored in a flat array inside <see cref="PathTree"/>.
/// Uses Left-Child Right-Sibling (LCRS) links so one-to-many child traversal requires zero heap allocations.
/// </summary>
public struct DirNode
{
    public int ParentDir;
    public int FirstChildDir;
    public int NextSiblingDir;
    public StringHandle Name;

    public DirNode(int parentDir, StringHandle name)
    {
        ParentDir = parentDir;
        FirstChildDir = -1;
        NextSiblingDir = -1;
        Name = name;
    }
}

/// <summary>
/// An 8-byte normalized file path reference: a 4-byte directory index plus a 4-byte leaf-name handle.
/// </summary>
public readonly record struct PathHandle(int ParentDir, StringHandle Name);

/// <summary>
/// Normalized directory tree backed by a UTF-8 <see cref="StringSlab"/>.
/// Stores each directory name and each file's leaf name once with zero per-file <see cref="string"/> allocations.
/// </summary>
public sealed class PathTree
{
    public const int MaxDepth = 256;

    private readonly StringSlab _slab;
    private DirNode[] _dirs;
    private int _dirCount;

    public PathTree(ReadOnlySpan<char> root, int initialDirectoryCapacity = 1024, StringSlab? slab = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialDirectoryCapacity);
        _slab = slab ?? new StringSlab();
        _dirs = new DirNode[initialDirectoryCapacity];
        ReadOnlySpan<char> trimmedRoot = root.TrimEnd('\\');
        StringHandle rootHandle = _slab.Add(trimmedRoot);
        _dirs[0] = new DirNode(-1, rootHandle);
        _dirCount = 1;
    }

    public StringSlab Slab => _slab;
    public int RootDir => 0;
    public int DirectoryCount => _dirCount;

    /// <summary>Adds a directory linked under <paramref name="parentDir"/> in O(1).</summary>
    public int AddDirectory(int parentDir, ReadOnlySpan<char> name)
    {
        int index = AddUnlinkedDirectory(name);
        LinkDirectory(index, parentDir);
        return index;
    }

    /// <summary>Adds a directory from raw UTF-16LE bytes linked under <paramref name="parentDir"/> in O(1).</summary>
    public int AddDirectoryUtf16(int parentDir, ReadOnlySpan<byte> utf16Name)
    {
        int index = AddUnlinkedDirectoryUtf16(utf16Name);
        LinkDirectory(index, parentDir);
        return index;
    }

    /// <summary>
    /// Adds a directory without linking it to a parent yet (for out-of-order scanners such as raw MFT parsing).
    /// Call <see cref="LinkDirectory"/> once parent directory indices are known.
    /// </summary>
    public int AddUnlinkedDirectory(ReadOnlySpan<char> name) => AppendDirNode(_slab.Add(name));

    /// <summary>Adds an unlinked directory directly from raw UTF-16LE bytes.</summary>
    public int AddUnlinkedDirectoryUtf16(ReadOnlySpan<byte> utf16Name) => AppendDirNode(_slab.AddUtf16Bytes(utf16Name));

    /// <summary>Links an unlinked directory node under <paramref name="parentDir"/> in O(1).</summary>
    public void LinkDirectory(int dirIndex, int parentDir)
    {
        if ((uint)dirIndex >= (uint)_dirCount || dirIndex == RootDir)
            throw new ArgumentOutOfRangeException(nameof(dirIndex));
        if ((uint)parentDir >= (uint)_dirCount)
            throw new ArgumentOutOfRangeException(nameof(parentDir));
        if (dirIndex == parentDir)
            throw new InvalidOperationException("A directory cannot be its own parent.");

        ref DirNode node = ref _dirs[dirIndex];
        if (node.ParentDir != -1)
            throw new InvalidOperationException($"Directory {dirIndex} is already linked.");

        ref DirNode parent = ref _dirs[parentDir];
        node.ParentDir = parentDir;
        node.NextSiblingDir = parent.FirstChildDir;
        parent.FirstChildDir = dirIndex;
    }

    /// <summary>Stores a file's leaf name as UTF-8 in the slab and returns an 8-byte <see cref="PathHandle"/>.</summary>
    public PathHandle AddFile(int parentDir, ReadOnlySpan<char> leafName)
    {
        if (parentDir != -1 && (uint)parentDir >= (uint)_dirCount)
            throw new ArgumentOutOfRangeException(nameof(parentDir));

        return new PathHandle(parentDir, _slab.Add(leafName));
    }

    /// <summary>Stores a file's leaf name from raw UTF-16LE bytes as UTF-8 in the slab.</summary>
    public PathHandle AddFileUtf16(int parentDir, ReadOnlySpan<byte> utf16LeafName)
    {
        if (parentDir != -1 && (uint)parentDir >= (uint)_dirCount)
            throw new ArgumentOutOfRangeException(nameof(parentDir));

        return new PathHandle(parentDir, _slab.AddUtf16Bytes(utf16LeafName));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref readonly DirNode GetDirectory(int dirIndex)
    {
        if ((uint)dirIndex >= (uint)_dirCount)
            throw new ArgumentOutOfRangeException(nameof(dirIndex));
        return ref _dirs[dirIndex];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> GetDirectoryNameUtf8(int dirIndex) => _slab.GetUtf8Span(GetDirectory(dirIndex).Name);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> GetLeafNameUtf8(PathHandle path) => _slab.GetUtf8Span(path.Name);

    /// <summary>Returns the UTF-8 file extension slice (including the leading '.') directly from the slab.</summary>
    public ReadOnlySpan<byte> GetExtensionUtf8(PathHandle path)
    {
        ReadOnlySpan<byte> leaf = _slab.GetUtf8Span(path.Name);
        int dot = leaf.LastIndexOf((byte)'.');
        return dot >= 0 && dot < leaf.Length - 1 ? leaf.Slice(dot) : ReadOnlySpan<byte>.Empty;
    }

    /// <summary>Compares UTF-8 extensions (case-insensitive for ASCII) directly on the slab without UTF-16 decoding.</summary>
    public int CompareExtensionUtf8IgnoreCase(PathHandle a, PathHandle b)
        => CompareUtf8AsciiIgnoreCase(GetExtensionUtf8(a), GetExtensionUtf8(b));

    /// <summary>Zero-allocation enumerator over the direct child directories of <paramref name="dirIndex"/>.</summary>
    public ChildDirectoryEnumerable EnumerateChildDirectories(int dirIndex)
    {
        if ((uint)dirIndex >= (uint)_dirCount)
            throw new ArgumentOutOfRangeException(nameof(dirIndex));
        return new ChildDirectoryEnumerable(_dirs, _dirs[dirIndex].FirstChildDir);
    }

    /// <summary>Calculates the exact UTF-8 byte length of the full path for <paramref name="path"/>.</summary>
    public int GetPathUtf8ByteCount(PathHandle path) => MeasureUtf8Core(path.ParentDir, _slab.GetUtf8ByteCount(path.Name));

    /// <summary>Calculates the exact UTF-8 byte length of the full path for <paramref name="dirIndex"/>.</summary>
    public int GetDirectoryPathUtf8ByteCount(int dirIndex)
    {
        ref readonly DirNode dir = ref GetDirectory(dirIndex);
        return MeasureUtf8Core(dir.ParentDir, _slab.GetUtf8ByteCount(dir.Name));
    }

    /// <summary>Formats the full UTF-8 path into <paramref name="destination"/> with zero heap allocations.</summary>
    public bool TryFormatPathUtf8(PathHandle path, Span<byte> destination, out int bytesWritten)
        => TryFormatUtf8Core(path.ParentDir, _slab.GetUtf8Span(path.Name), destination, out bytesWritten);

    /// <summary>Formats the full UTF-8 directory path into <paramref name="destination"/> with zero heap allocations.</summary>
    public bool TryFormatDirectoryPathUtf8(int dirIndex, Span<byte> destination, out int bytesWritten)
    {
        ref readonly DirNode dir = ref GetDirectory(dirIndex);
        return TryFormatUtf8Core(dir.ParentDir, _slab.GetUtf8Span(dir.Name), destination, out bytesWritten);
    }

    /// <summary>Calculates the exact UTF-16 character length of the full path for <paramref name="path"/>.</summary>
    public int GetPathCharCount(PathHandle path) => MeasureCharsCore(path.ParentDir, _slab.GetCharCount(path.Name));

    /// <summary>Calculates the exact UTF-16 character length of the full path for <paramref name="dirIndex"/>.</summary>
    public int GetDirectoryPathCharCount(int dirIndex)
    {
        ref readonly DirNode dir = ref GetDirectory(dirIndex);
        return MeasureCharsCore(dir.ParentDir, _slab.GetCharCount(dir.Name));
    }

    /// <summary>Decodes and formats the full UTF-16 path into <paramref name="destination"/> with zero heap allocations.</summary>
    public bool TryFormatPath(PathHandle path, Span<char> destination, out int charsWritten)
        => TryFormatCharsCore(path.ParentDir, _slab.GetUtf8Span(path.Name), destination, out charsWritten);

    /// <summary>Decodes and formats the full UTF-16 directory path into <paramref name="destination"/> with zero heap allocations.</summary>
    public bool TryFormatDirectoryPath(int dirIndex, Span<char> destination, out int charsWritten)
    {
        ref readonly DirNode dir = ref GetDirectory(dirIndex);
        return TryFormatCharsCore(dir.ParentDir, _slab.GetUtf8Span(dir.Name), destination, out charsWritten);
    }

    /// <summary>Materializes a full path <see cref="string"/> with a single exact-sized allocation.</summary>
    public string FormatPath(PathHandle path)
    {
        int length = GetPathCharCount(path);
        if (length == 0) return string.Empty;
        return string.Create(length, (Tree: this, Path: path), static (span, state) =>
        {
            if (!state.Tree.TryFormatPath(state.Path, span, out int written) || written != span.Length)
                throw new InvalidOperationException("Failed to format path into exact-sized buffer.");
        });
    }

    /// <summary>Materializes a full directory path <see cref="string"/> with a single exact-sized allocation.</summary>
    public string FormatDirectoryPath(int dirIndex)
    {
        int length = GetDirectoryPathCharCount(dirIndex);
        if (length == 0) return string.Empty;
        return string.Create(length, (Tree: this, DirIndex: dirIndex), static (span, state) =>
        {
            if (!state.Tree.TryFormatDirectoryPath(state.DirIndex, span, out int written) || written != span.Length)
                throw new InvalidOperationException("Failed to format directory path into exact-sized buffer.");
        });
    }

    private int AppendDirNode(StringHandle handle)
    {
        if (_dirCount == _dirs.Length)
        {
            int newCapacity = checked(_dirs.Length * 2);
            Array.Resize(ref _dirs, newCapacity);
        }

        int index = _dirCount++;
        _dirs[index] = new DirNode(-1, handle);
        return index;
    }

    private int MeasureUtf8Core(int parentDir, int leafBytes)
    {
        int total = leafBytes;
        int cur = parentDir;
        int depth = 0;
        while (cur != -1)
        {
            if ((uint)cur >= (uint)_dirCount)
                throw new ArgumentOutOfRangeException(nameof(parentDir));
            if (++depth > MaxDepth)
                throw new InvalidOperationException("Directory ancestry depth exceeded maximum limit (possible cycle).");

            ref readonly DirNode node = ref _dirs[cur];
            int segLen = _slab.GetUtf8ByteCount(node.Name);
            if (segLen > 0)
            {
                total += segLen;
                if (total > segLen) total++; // '\\' separator
            }
            cur = node.ParentDir;
        }
        return total;
    }

    private bool TryFormatUtf8Core(int parentDir, ReadOnlySpan<byte> leafUtf8, Span<byte> destination, out int bytesWritten)
    {
        int total = MeasureUtf8Core(parentDir, leafUtf8.Length);
        if (total > destination.Length)
        {
            bytesWritten = 0;
            return false;
        }

        int pos = total;
        if (!leafUtf8.IsEmpty)
        {
            pos -= leafUtf8.Length;
            leafUtf8.CopyTo(destination.Slice(pos, leafUtf8.Length));
        }

        int cur = parentDir;
        int depth = 0;
        while (cur != -1)
        {
            if (++depth > MaxDepth)
                throw new InvalidOperationException("Directory ancestry depth exceeded maximum limit (possible cycle).");

            ref readonly DirNode node = ref _dirs[cur];
            ReadOnlySpan<byte> seg = _slab.GetUtf8Span(node.Name);
            if (!seg.IsEmpty)
            {
                if (pos < total) destination[--pos] = (byte)'\\';
                pos -= seg.Length;
                seg.CopyTo(destination.Slice(pos, seg.Length));
            }
            cur = node.ParentDir;
        }

        bytesWritten = total;
        return true;
    }

    private int MeasureCharsCore(int parentDir, int leafChars)
    {
        int total = leafChars;
        int cur = parentDir;
        int depth = 0;
        while (cur != -1)
        {
            if ((uint)cur >= (uint)_dirCount)
                throw new ArgumentOutOfRangeException(nameof(parentDir));
            if (++depth > MaxDepth)
                throw new InvalidOperationException("Directory ancestry depth exceeded maximum limit (possible cycle).");

            ref readonly DirNode node = ref _dirs[cur];
            int segLen = _slab.GetCharCount(node.Name);
            if (segLen > 0)
            {
                total += segLen;
                if (total > segLen) total++; // '\\' separator
            }
            cur = node.ParentDir;
        }
        return total;
    }

    private bool TryFormatCharsCore(int parentDir, ReadOnlySpan<byte> leafUtf8, Span<char> destination, out int charsWritten)
    {
        int leafChars = leafUtf8.IsEmpty ? 0 : Encoding.UTF8.GetCharCount(leafUtf8);
        int total = MeasureCharsCore(parentDir, leafChars);
        if (total > destination.Length)
        {
            charsWritten = 0;
            return false;
        }

        int pos = total;
        if (!leafUtf8.IsEmpty)
        {
            pos -= leafChars;
            Encoding.UTF8.GetChars(leafUtf8, destination.Slice(pos, leafChars));
        }

        int cur = parentDir;
        int depth = 0;
        while (cur != -1)
        {
            if (++depth > MaxDepth)
                throw new InvalidOperationException("Directory ancestry depth exceeded maximum limit (possible cycle).");

            ref readonly DirNode node = ref _dirs[cur];
            ReadOnlySpan<byte> segUtf8 = _slab.GetUtf8Span(node.Name);
            if (!segUtf8.IsEmpty)
            {
                if (pos < total) destination[--pos] = '\\';
                int segChars = Encoding.UTF8.GetCharCount(segUtf8);
                pos -= segChars;
                Encoding.UTF8.GetChars(segUtf8, destination.Slice(pos, segChars));
            }
            cur = node.ParentDir;
        }

        charsWritten = total;
        return true;
    }

    private static int CompareUtf8AsciiIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int min = Math.Min(a.Length, b.Length);
        for (int i = 0; i < min; i++)
        {
            byte ca = a[i];
            byte cb = b[i];
            if (ca != cb)
            {
                if ((uint)(ca - 'A') <= 'Z' - 'A') ca = (byte)(ca | 0x20);
                if ((uint)(cb - 'A') <= 'Z' - 'A') cb = (byte)(cb | 0x20);
                if (ca != cb) return ca - cb;
            }
        }
        return a.Length - b.Length;
    }

    public readonly struct ChildDirectoryEnumerable
    {
        private readonly DirNode[] _dirs;
        private readonly int _firstChild;

        internal ChildDirectoryEnumerable(DirNode[] dirs, int firstChild)
        {
            _dirs = dirs;
            _firstChild = firstChild;
        }

        public Enumerator GetEnumerator() => new(_dirs, _firstChild);

        public struct Enumerator
        {
            private readonly DirNode[] _dirs;
            private int _next;

            internal Enumerator(DirNode[] dirs, int firstChild)
            {
                _dirs = dirs;
                _next = firstChild;
                Current = -1;
            }

            public int Current { get; private set; }

            public bool MoveNext()
            {
                if (_next == -1) return false;
                Current = _next;
                _next = _dirs[_next].NextSiblingDir;
                return true;
            }
        }
    }
}
