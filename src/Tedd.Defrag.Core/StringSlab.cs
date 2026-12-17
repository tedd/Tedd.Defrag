using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Tedd.Defrag.Core;

/// <summary>
/// A 4-byte handle referencing a <see cref="ushort"/>-length-prefixed UTF-8 string stored inside a <see cref="StringSlab"/>.
/// Offset 0 is reserved for <see cref="Empty"/>; <see cref="uint.MaxValue"/> is reserved for <see cref="None"/>.
/// </summary>
public readonly record struct StringHandle(uint Offset)
{
    public static StringHandle Empty => new(0);
    public static StringHandle None => new(uint.MaxValue);

    public bool IsEmpty => Offset == 0;
    public bool IsNone => Offset == uint.MaxValue;
}

/// <summary>
/// Append-only paged arena that stores UTF-8 strings in fixed power-of-two <see cref="byte"/> slabs
/// with a fixed 2-byte (<see cref="ushort"/>) length prefix for branchless decoding during fast traversal.
/// Eliminates per-string heap allocations and GC references when indexing millions of filesystem entries.
/// </summary>
public sealed class StringSlab
{
    public const int DefaultSlabShift = 23; // 8 MiB slabs
    public const int DefaultSlabSize = 1 << DefaultSlabShift;
    public const int MaxStringUtf8Bytes = ushort.MaxValue;
    private const int LengthPrefixBytes = sizeof(ushort);
    private const int MinSlabShift = 10; // 1 KiB minimum (for tests)
    private const int MaxSlabShift = 30; // 1 GiB maximum

    private readonly List<byte[]> _slabs = [];
    private readonly int _slabShift;
    private readonly int _slabSize;
    private readonly int _slabMask;
    private int _slabPos;

    public StringSlab(int slabShift = DefaultSlabShift)
    {
        if (slabShift is < MinSlabShift or > MaxSlabShift)
            throw new ArgumentOutOfRangeException(nameof(slabShift), $"Slab shift must be between {MinSlabShift} and {MaxSlabShift}.");

        _slabShift = slabShift;
        _slabSize = 1 << slabShift;
        _slabMask = _slabSize - 1;
    }

    public int SlabSize => _slabSize;
    public int SlabCount => _slabs.Count;
    public int StringCount { get; private set; }
    public long BytesAllocated => (long)_slabs.Count * _slabSize;
    public long BytesUsed => _slabs.Count == 0 ? 0 : ((long)(_slabs.Count - 1) << _slabShift) + _slabPos;

    /// <summary>Encodes a UTF-16 character span as UTF-8 directly into the slab and returns a 4-byte handle.</summary>
    public StringHandle Add(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return StringHandle.Empty;

        int utf8ByteCount = Encoding.UTF8.GetByteCount(value);
        if (utf8ByteCount > MaxStringUtf8Bytes)
            throw new ArgumentException($"UTF-8 string ({utf8ByteCount:N0} bytes) exceeds maximum supported length ({MaxStringUtf8Bytes:N0} bytes).", nameof(value));

        Span<byte> destination = Reserve(LengthPrefixBytes + utf8ByteCount, out uint globalOffset);
        Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), (ushort)utf8ByteCount);
        Encoding.UTF8.GetBytes(value, destination.Slice(LengthPrefixBytes, utf8ByteCount));
        StringCount++;

        return new StringHandle(globalOffset);
    }

    /// <summary>
    /// Encodes raw UTF-16LE bytes (for example, directly from an NTFS $FILE_NAME attribute)
    /// into UTF-8 in the slab without allocating an intermediate <see cref="string"/>.
    /// </summary>
    public StringHandle AddUtf16Bytes(ReadOnlySpan<byte> utf16Bytes)
    {
        if (utf16Bytes.IsEmpty) return StringHandle.Empty;
        if ((utf16Bytes.Length & 1) != 0)
            throw new ArgumentException("UTF-16 byte payload must have an even length.", nameof(utf16Bytes));

        return Add(MemoryMarshal.Cast<byte, char>(utf16Bytes));
    }

    /// <summary>Appends raw UTF-8 bytes directly into the slab and returns a 4-byte handle.</summary>
    public StringHandle AddUtf8(ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.IsEmpty) return StringHandle.Empty;
        if (utf8Bytes.Length > MaxStringUtf8Bytes)
            throw new ArgumentException($"UTF-8 string ({utf8Bytes.Length:N0} bytes) exceeds maximum supported length ({MaxStringUtf8Bytes:N0} bytes).", nameof(utf8Bytes));

        Span<byte> destination = Reserve(LengthPrefixBytes + utf8Bytes.Length, out uint globalOffset);
        Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), (ushort)utf8Bytes.Length);
        utf8Bytes.CopyTo(destination.Slice(LengthPrefixBytes, utf8Bytes.Length));
        StringCount++;

        return new StringHandle(globalOffset);
    }

    /// <summary>Returns a zero-copy UTF-8 <see cref="ReadOnlySpan{T}"/> view directly into the slab with branchless length decoding.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> GetUtf8Span(StringHandle handle)
    {
        if (handle.Offset == 0) return ReadOnlySpan<byte>.Empty;
        if (handle.IsNone) throw new ArgumentException("Cannot dereference StringHandle.None.", nameof(handle));

        byte[] slab = _slabs[(int)(handle.Offset >> _slabShift)];
        int pos = (int)(handle.Offset & (uint)_slabMask);
        ref byte entry = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(slab), pos);
        int length = Unsafe.ReadUnaligned<ushort>(ref entry);
        return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref entry, LengthPrefixBytes), length);
    }

    /// <summary>Returns the UTF-8 byte length of the stored string with a single unaligned <see cref="ushort"/> read.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetUtf8ByteCount(StringHandle handle)
    {
        if (handle.Offset == 0) return 0;
        if (handle.IsNone) throw new ArgumentException("Cannot dereference StringHandle.None.", nameof(handle));

        byte[] slab = _slabs[(int)(handle.Offset >> _slabShift)];
        int pos = (int)(handle.Offset & (uint)_slabMask);
        return Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(slab), pos));
    }

    /// <summary>Returns the UTF-16 character count required to decode the stored UTF-8 string.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetCharCount(StringHandle handle)
    {
        ReadOnlySpan<byte> utf8 = GetUtf8Span(handle);
        return utf8.IsEmpty ? 0 : Encoding.UTF8.GetCharCount(utf8);
    }

    /// <summary>Decodes the stored UTF-8 string into <paramref name="destination"/> with zero heap allocations.</summary>
    public bool TryGetChars(StringHandle handle, Span<char> destination, out int charsWritten)
    {
        ReadOnlySpan<byte> utf8 = GetUtf8Span(handle);
        if (utf8.IsEmpty)
        {
            charsWritten = 0;
            return true;
        }

        int charCount = Encoding.UTF8.GetCharCount(utf8);
        if (charCount > destination.Length)
        {
            charsWritten = 0;
            return false;
        }

        charsWritten = Encoding.UTF8.GetChars(utf8, destination);
        return true;
    }

    /// <summary>Materializes a managed <see cref="string"/> (use only at UI, logging, or API boundaries).</summary>
    public string GetString(StringHandle handle)
    {
        ReadOnlySpan<byte> utf8 = GetUtf8Span(handle);
        return utf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(utf8);
    }

    private Span<byte> Reserve(int totalBytes, out uint globalOffset)
    {
        if (totalBytes > _slabSize)
            throw new ArgumentException($"Encoded string ({totalBytes:N0} bytes) exceeds slab size ({_slabSize:N0} bytes).", nameof(totalBytes));

        if (_slabs.Count == 0)
        {
            _slabs.Add(new byte[_slabSize]);
            // Reserve offsets 0..1 for StringHandle.Empty (ushort length = 0).
            _slabPos = LengthPrefixBytes;
        }
        else if (_slabPos + totalBytes > _slabSize)
        {
            long nextSlabBase = (long)_slabs.Count << _slabShift;
            if (nextSlabBase >= uint.MaxValue)
                throw new InvalidOperationException("StringSlab capacity (4 GiB) exceeded.");

            _slabs.Add(new byte[_slabSize]);
            _slabPos = 0;
        }

        int slabIndex = _slabs.Count - 1;
        long offset = ((long)slabIndex << _slabShift) + _slabPos;
        if (offset >= uint.MaxValue)
            throw new InvalidOperationException("StringSlab capacity (4 GiB) exceeded.");

        Span<byte> span = _slabs[slabIndex].AsSpan(_slabPos, totalBytes);
        _slabPos += totalBytes;
        globalOffset = (uint)offset;
        return span;
    }
}
