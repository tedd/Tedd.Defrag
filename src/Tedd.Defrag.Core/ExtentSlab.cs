using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tedd.Defrag.Core;

/// <summary>
/// A 12-byte handle referencing a contiguous slice of <see cref="Extent"/> entries inside an <see cref="ExtentSlab"/>.
/// Tracks both live <see cref="Count"/> and allocated <see cref="Capacity"/> so shrinking or re-growing
/// within capacity updates in-place with zero allocations.
/// <para>
/// Offset encoding: <c>-1</c> = empty/unallocated; <c>&gt;= 0</c> = slab offset;
/// <c>&lt;= -2</c> = index <c>-(Offset + 2)</c> into the dedicated overflow list for files exceeding a single slab.
/// </para>
/// </summary>
public readonly record struct ExtentHandle(int Offset, int Count, int Capacity)
{
    public static ExtentHandle Empty => new(-1, 0, 0);

    public bool IsEmpty => Count == 0;
    public bool HasAllocation => Offset != -1 && Capacity > 0;
    internal bool IsOversized => Offset <= -2;
    internal int OversizedIndex => -(Offset + 2);
}

/// <summary>
/// Paged arena storing <see cref="Extent"/> structs in fixed power-of-two element slabs
/// (default 262,144 extents = 6 MiB per slab) with O(1) bit-shift lookup and zero per-file array allocations.
/// Supports in-place updates when extent count stays within capacity, append-on-grow when a move splits extents,
/// and transparent overflow storage for unusually fragmented files exceeding a single slab's length.
/// </summary>
public sealed class ExtentSlab
{
    public const int DefaultSlabShift = 18; // 262,144 extents * 24 bytes = 6 MiB per slab
    public const int DefaultSlabLength = 1 << DefaultSlabShift;
    private const int MinSlabShift = 6;  // 64 extents minimum (for tests)
    private const int MaxSlabShift = 24; // 16M extents (~384 MiB) maximum

    private readonly List<Extent[]> _slabs = [];
    private List<Extent[]>? _oversized;
    private readonly int _slabShift;
    private readonly int _slabLength;
    private readonly int _slabMask;
    private int _slabPos;

    public ExtentSlab(int slabShift = DefaultSlabShift)
    {
        if (slabShift is < MinSlabShift or > MaxSlabShift)
            throw new ArgumentOutOfRangeException(nameof(slabShift), $"Slab shift must be between {MinSlabShift} and {MaxSlabShift}.");

        _slabShift = slabShift;
        _slabLength = 1 << slabShift;
        _slabMask = _slabLength - 1;
    }

    public int SlabLength => _slabLength;
    public int SlabCount => _slabs.Count;
    public int OversizedCount => _oversized?.Count ?? 0;
    public long ExtentsAllocated => (long)_slabs.Count * _slabLength + OversizedAllocated();
    public long ExtentsUsed => (_slabs.Count == 0 ? 0 : ((long)(_slabs.Count - 1) << _slabShift) + _slabPos) + OversizedAllocated();
    public long BytesAllocated => ExtentsAllocated * Unsafe.SizeOf<Extent>();

    /// <summary>Appends a contiguous slice of extents and returns a 12-byte <see cref="ExtentHandle"/>.</summary>
    public ExtentHandle Add(ReadOnlySpan<Extent> extents)
    {
        if (extents.IsEmpty) return ExtentHandle.Empty;

        if (extents.Length > _slabLength)
        {
            _oversized ??= [];
            int oversizedIndex = _oversized.Count;
            _oversized.Add(extents.ToArray());
            return new ExtentHandle(-(oversizedIndex + 2), extents.Length, extents.Length);
        }

        Span<Extent> destination = Reserve(extents.Length, out int globalOffset);
        extents.CopyTo(destination);
        return new ExtentHandle(globalOffset, extents.Length, extents.Length);
    }

    /// <summary>
    /// Updates a file's extents. Overwrites in-place whenever <paramref name="updated"/> fits within
    /// <see cref="ExtentHandle.Capacity"/>; otherwise appends to the slab tail (or overflow list).
    /// </summary>
    public ExtentHandle Update(ExtentHandle current, ReadOnlySpan<Extent> updated)
    {
        if (updated.IsEmpty)
            return current.HasAllocation ? new ExtentHandle(current.Offset, 0, current.Capacity) : ExtentHandle.Empty;

        if (current.HasAllocation && updated.Length <= current.Capacity)
        {
            Span<Extent> slot = GetSlotSpan(current);
            updated.CopyTo(slot);
            return new ExtentHandle(current.Offset, updated.Length, current.Capacity);
        }

        if (current.IsOversized && updated.Length > _slabLength)
        {
            // Replace the oversized backing array in-place at the same overflow slot.
            _oversized![current.OversizedIndex] = updated.ToArray();
            return new ExtentHandle(current.Offset, updated.Length, updated.Length);
        }

        return Add(updated);
    }

    /// <summary>Returns a zero-copy read-only view of the file's extents.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<Extent> GetSpan(ExtentHandle handle)
    {
        if (handle.Count == 0) return ReadOnlySpan<Extent>.Empty;
        if (handle.IsOversized)
            return _oversized![handle.OversizedIndex].AsSpan(0, handle.Count);

        Extent[] slab = _slabs[handle.Offset >> _slabShift];
        int pos = handle.Offset & _slabMask;
        return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(slab), pos), handle.Count);
    }

    /// <summary>Returns a zero-copy mutable view of the file's extents.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<Extent> GetMutableSpan(ExtentHandle handle)
    {
        if (handle.Count == 0) return Span<Extent>.Empty;
        if (handle.IsOversized)
            return _oversized![handle.OversizedIndex].AsSpan(0, handle.Count);

        Extent[] slab = _slabs[handle.Offset >> _slabShift];
        int pos = handle.Offset & _slabMask;
        return MemoryMarshal.CreateSpan(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(slab), pos), handle.Count);
    }

    /// <summary>
    /// Applies a cluster relocation (split, remap to <paramref name="destinationLcn"/>, and merge adjacent runs)
    /// without allocating per-move arrays on the hot path.
    /// </summary>
    public ExtentHandle ApplyMove(ExtentHandle current, long vcn, long destinationLcn, long clusters)
    {
        if (clusters <= 0 || current.Count == 0) return current;

        ReadOnlySpan<Extent> existing = GetSpan(current);
        int maxResultCount = existing.Length + 2;
        Extent[]? rented = null;
        Span<Extent> scratch = maxResultCount <= 32
            ? stackalloc Extent[32]
            : (rented = ArrayPool<Extent>.Shared.Rent(maxResultCount));

        try
        {
            int written = 0;
            for (int i = 0; i < existing.Length; i++)
            {
                Extent e = existing[i];
                long a = Math.Max(e.Vcn, vcn);
                long b = Math.Min(e.Vcn + e.Length, vcn + clusters);
                if (a >= b)
                {
                    AppendMerged(scratch, ref written, e);
                    continue;
                }

                if (a > e.Vcn)
                    AppendMerged(scratch, ref written, new Extent(e.Vcn, e.Lcn, a - e.Vcn));

                AppendMerged(scratch, ref written, new Extent(a, destinationLcn + a - vcn, b - a));

                if (b < e.Vcn + e.Length)
                    AppendMerged(scratch, ref written, new Extent(b, e.Lcn + b - e.Vcn, e.Vcn + e.Length - b));
            }

            return Update(current, scratch.Slice(0, written));
        }
        finally
        {
            if (rented != null) ArrayPool<Extent>.Shared.Return(rented);
        }
    }

    /// <summary>Creates an independent deep copy of all allocated slabs and overflow arrays (for snapshot isolation).</summary>
    public ExtentSlab Clone()
    {
        var copy = new ExtentSlab(_slabShift) { _slabPos = _slabPos };
        copy._slabs.Capacity = _slabs.Count;
        foreach (Extent[] slab in _slabs)
            copy._slabs.Add((Extent[])slab.Clone());
        if (_oversized != null)
        {
            copy._oversized = new List<Extent[]>(_oversized.Count);
            foreach (Extent[] arr in _oversized)
                copy._oversized.Add((Extent[])arr.Clone());
        }
        return copy;
    }

    private long OversizedAllocated()
    {
        if (_oversized == null) return 0;
        long total = 0;
        foreach (Extent[] arr in _oversized) total += arr.Length;
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<Extent> GetSlotSpan(ExtentHandle handle)
    {
        if (handle.IsOversized)
            return _oversized![handle.OversizedIndex].AsSpan(0, handle.Capacity);

        Extent[] slab = _slabs[handle.Offset >> _slabShift];
        int pos = handle.Offset & _slabMask;
        return MemoryMarshal.CreateSpan(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(slab), pos), handle.Capacity);
    }

    private Span<Extent> Reserve(int count, out int globalOffset)
    {
        if (_slabs.Count == 0 || _slabPos + count > _slabLength)
        {
            long nextSlabBase = (long)_slabs.Count << _slabShift;
            if (nextSlabBase > int.MaxValue - count)
                throw new InvalidOperationException("ExtentSlab capacity (2B extents) exceeded.");

            _slabs.Add(new Extent[_slabLength]);
            _slabPos = 0;
        }

        int slabIndex = _slabs.Count - 1;
        long offset = ((long)slabIndex << _slabShift) + _slabPos;
        if (offset > int.MaxValue - count)
            throw new InvalidOperationException("ExtentSlab capacity (2B extents) exceeded.");

        Span<Extent> span = _slabs[slabIndex].AsSpan(_slabPos, count);
        _slabPos += count;
        globalOffset = (int)offset;
        return span;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendMerged(Span<Extent> buffer, ref int count, Extent next)
    {
        if (count > 0 && !next.IsSparse)
        {
            ref Extent prev = ref buffer[count - 1];
            if (!prev.IsSparse && prev.End == next.Lcn && prev.Vcn + prev.Length == next.Vcn)
            {
                prev = new Extent(prev.Vcn, prev.Lcn, prev.Length + next.Length);
                return;
            }
        }
        buffer[count++] = next;
    }
}
