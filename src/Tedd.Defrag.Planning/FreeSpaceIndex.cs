using Tedd.Defrag.Core;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Tedd.Defrag.Planning;

/// <summary>Array-backed augmented treap. Address lookup and first-fit are expected O(log n).
/// Reservations reuse storage and allocate nothing once capacity is established.</summary>
public sealed class FreeSpaceIndex : IDisposable
{
    private struct Node { public long Start, Length, Max; public int Left, Right; public uint Priority; }
    private Node[] _nodes;
    private int _count, _root, _free;
    private uint _random = 0xA341316C;
    public FreeSpaceIndex(IEnumerable<ClusterRange> ranges, int capacity = 4096)
    {
        _nodes = ArrayPool<Node>.Shared.Rent(Math.Max(16, capacity));
        try
        {
            BuildFromRanges(ranges);
        }
        catch { ArrayPool<Node>.Shared.Return(_nodes); _nodes = []; throw; }
    }
    private FreeSpaceIndex(int capacity)
    {
        _nodes = ArrayPool<Node>.Shared.Rent(Math.Max(16, capacity));
    }
    public static FreeSpaceIndex CreateFromBitmap(byte[] bitmap, long clusters, ClusterRange exclude = default,
        CancellationToken token = default, Action<long>? progress = null, int capacity = 4096)
    {
        if (clusters < 0 || clusters > bitmap.LongLength * 8) throw new ArgumentOutOfRangeException(nameof(clusters));
        var index = new FreeSpaceIndex(capacity);
        try
        {
            index.BuildFromBitmap(bitmap, clusters, exclude, token, progress);
            return index;
        }
        catch { index.Dispose(); throw; }
    }
    private void BuildFromBitmap(byte[] bitmap, long clusters, ClusterRange exclude, CancellationToken token, Action<long>? progress)
    {
        Span<int> stackBuf = stackalloc int[128];
        int[]? rentedSpine = null;
        Span<int> spine = stackBuf;
        int top = 0;
        ref byte b0 = ref MemoryMarshal.GetArrayDataReference(bitmap);
        long start = -1, i = 0, nextCheckpoint = 0;
        long exStart = exclude.Length > 0 ? exclude.Start : long.MaxValue;
        long exEnd = exclude.Length > 0 ? exclude.End : -1;

        try
        {
            while (i < clusters)
            {
                if (i >= nextCheckpoint) { token.ThrowIfCancellationRequested(); progress?.Invoke(i); nextCheckpoint = i + 1024 * 1024; }
                if ((i & 63) == 0 && i + 64 <= clusters)
                {
                    if (Vector256.IsHardwareAccelerated && (i & 255) == 0)
                    {
                        long vecLimit = Math.Min(clusters, nextCheckpoint);
                        while (i + 256 <= vecLimit)
                        {
                            var v = Vector256.LoadUnsafe(ref Unsafe.Add(ref b0, (nint)(i >> 3)));
                            if (Vector256.EqualsAll(v, Vector256<byte>.Zero))
                            {
                                if (start < 0) start = i;
                                i += 256;
                                continue;
                            }
                            if (Vector256.EqualsAll(v, Vector256<byte>.AllBitsSet))
                            {
                                if (start >= 0) { PushExcluding(start, i - start, exStart, exEnd, ref spine, ref rentedSpine, ref top); start = -1; }
                                i += 256;
                                continue;
                            }
                            break;
                        }
                        if (i >= clusters || i >= nextCheckpoint || i + 64 > clusters) continue;
                    }
                    ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref b0, (nint)(i >> 3)));
                    if (word == 0) { if (start < 0) start = i; i += 64; continue; }
                    if (word == ulong.MaxValue) { if (start >= 0) { PushExcluding(start, i - start, exStart, exEnd, ref spine, ref rentedSpine, ref top); start = -1; } i += 64; continue; }
                    int remaining = 64;
                    while (remaining > 0)
                    {
                        bool allocated = (word & 1) != 0;
                        int run = Math.Min(remaining, BitOperations.TrailingZeroCount(allocated ? ~word : word));
                        if (!allocated) { if (start < 0) start = i; }
                        else if (start >= 0) { PushExcluding(start, i - start, exStart, exEnd, ref spine, ref rentedSpine, ref top); start = -1; }
                        remaining -= run; i += run; word >>= run;
                    }
                    continue;
                }
                if (!BitmapOperations.IsSet(bitmap, i)) { if (start < 0) start = i; }
                else if (start >= 0) { PushExcluding(start, i - start, exStart, exEnd, ref spine, ref rentedSpine, ref top); start = -1; }
                i++;
            }
            if (start >= 0) PushExcluding(start, clusters - start, exStart, exEnd, ref spine, ref rentedSpine, ref top);
            if (top > 0) UnwindSpine(spine, top);
            token.ThrowIfCancellationRequested(); progress?.Invoke(clusters);
        }
        finally
        {
            if (rentedSpine != null) ArrayPool<int>.Shared.Return(rentedSpine);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushExcluding(long s, long len, long exStart, long exEnd, ref Span<int> spine, ref int[]? rentedSpine, ref int top)
    {
        long e = s + len;
        if (e <= exStart || s >= exEnd) { PushSorted(s, len, ref spine, ref rentedSpine, ref top); return; }
        if (s < exStart) PushSorted(s, exStart - s, ref spine, ref rentedSpine, ref top);
        if (e > exEnd) PushSorted(exEnd, e - exEnd, ref spine, ref rentedSpine, ref top);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushSorted(long start, long length, ref Span<int> spine, ref int[]? rentedSpine, ref int top)
    {
        int n = AllocateNode(start, length);
        var nodes = _nodes;
        uint prio = nodes[n].Priority;
        int lastPopped = 0;
        while (top > 0 && nodes[spine[top - 1]].Priority > prio)
        {
            int p = spine[--top];
            long leftMax = nodes[p].Left == 0 ? 0 : nodes[nodes[p].Left].Max;
            long rightMax = nodes[p].Right == 0 ? 0 : nodes[nodes[p].Right].Max;
            long childMax = leftMax > rightMax ? leftMax : rightMax;
            nodes[p].Max = nodes[p].Length > childMax ? nodes[p].Length : childMax;
            lastPopped = p;
        }
        nodes[n].Left = lastPopped;
        if (top > 0) nodes[spine[top - 1]].Right = n;
        else _root = n;
        if (top == spine.Length)
        {
            var next = ArrayPool<int>.Shared.Rent(spine.Length * 2);
            spine.CopyTo(next);
            if (rentedSpine != null) ArrayPool<int>.Shared.Return(rentedSpine);
            rentedSpine = next;
            spine = next;
        }
        spine[top++] = n;
    }
    private void BuildFromRanges(IEnumerable<ClusterRange> ranges)
    {
        // O(n) right-spine Cartesian tree construction when incoming ranges are sorted by Start
        // (the common case from BitmapOperations.FreeRanges), falling back to O(n log n) Insert if unsorted.
        Span<int> stackBuf = stackalloc int[128];
        int[]? rentedSpine = null;
        Span<int> spine = stackBuf;
        int top = 0;
        long lastStart = -1;
        bool sorted = true;
        try
        {
            foreach (var range in ranges)
            {
                long start = range.Start, length = range.Length;
                if (sorted)
                {
                    if (start < lastStart)
                    {
                        UnwindSpine(spine, top);
                        top = 0;
                        sorted = false;
                        Add(start, length);
                        continue;
                    }
                    if (start < 0 || length <= 0 || start > long.MaxValue - length)
                        throw new ArgumentOutOfRangeException(nameof(length));
                    lastStart = start;
                    int n = AllocateNode(start, length);
                    var nodes = _nodes;
                    uint prio = nodes[n].Priority;
                    int lastPopped = 0;
                    while (top > 0 && nodes[spine[top - 1]].Priority > prio)
                    {
                        int p = spine[--top];
                        long leftMax = nodes[p].Left == 0 ? 0 : nodes[nodes[p].Left].Max;
                        long rightMax = nodes[p].Right == 0 ? 0 : nodes[nodes[p].Right].Max;
                        long childMax = leftMax > rightMax ? leftMax : rightMax;
                        nodes[p].Max = nodes[p].Length > childMax ? nodes[p].Length : childMax;
                        lastPopped = p;
                    }
                    nodes[n].Left = lastPopped;
                    if (top > 0) nodes[spine[top - 1]].Right = n;
                    else _root = n;
                    if (top == spine.Length)
                    {
                        var next = ArrayPool<int>.Shared.Rent(spine.Length * 2);
                        spine.CopyTo(next);
                        if (rentedSpine != null) ArrayPool<int>.Shared.Return(rentedSpine);
                        rentedSpine = next;
                        spine = next;
                    }
                    spine[top++] = n;
                }
                else
                {
                    Add(start, length);
                }
            }
            if (sorted && top > 0) UnwindSpine(spine, top);
        }
        finally
        {
            if (rentedSpine != null) ArrayPool<int>.Shared.Return(rentedSpine);
        }
    }
    private void UnwindSpine(ReadOnlySpan<int> spine, int top)
    {
        var nodes = _nodes;
        for (int i = top - 1; i >= 0; i--)
        {
            int p = spine[i];
            long leftMax = nodes[p].Left == 0 ? 0 : nodes[nodes[p].Left].Max;
            long rightMax = nodes[p].Right == 0 ? 0 : nodes[nodes[p].Right].Max;
            long childMax = leftMax > rightMax ? leftMax : rightMax;
            nodes[p].Max = nodes[p].Length > childMax ? nodes[p].Length : childMax;
        }
    }
    private int AllocateNode(long start, long length)
    {
        int n;
        if (_free != 0)
        {
            n = _free;
            _free = _nodes[n].Right;
        }
        else
        {
            if (_count + 1 == _nodes.Length)
            {
                var larger = ArrayPool<Node>.Shared.Rent(checked(_nodes.Length * 2));
                _nodes.AsSpan(0, _count + 1).CopyTo(larger); ArrayPool<Node>.Shared.Return(_nodes); _nodes = larger;
            }
            n = ++_count;
        }
        _nodes[n] = new() { Start = start, Length = length, Max = length, Priority = Next() };
        return n;
    }
    public long Largest => Max(_root);
    private long Max(int n) => n == 0 ? 0 : _nodes[n].Max;
    private void Update(int n) { if (n != 0) _nodes[n].Max = Math.Max(_nodes[n].Length, Math.Max(Max(_nodes[n].Left), Max(_nodes[n].Right))); }
    private uint Next() { _random ^= _random << 13; _random ^= _random >> 17; _random ^= _random << 5; return _random; }
    private void Add(long start, long length)
    {
        if (start < 0 || length <= 0 || start > long.MaxValue - length) throw new ArgumentOutOfRangeException(nameof(length));
        int n;
        if (_free != 0)
        {
            n = _free;
            _free = _nodes[n].Right;
        }
        else
        {
            if (_count + 1 == _nodes.Length)
            {
                var larger = ArrayPool<Node>.Shared.Rent(checked(_nodes.Length * 2));
                _nodes.AsSpan(0, _count + 1).CopyTo(larger); ArrayPool<Node>.Shared.Return(_nodes); _nodes = larger;
            }
            n = ++_count;
        }
        _nodes[n] = new() { Start = start, Length = length, Max = length, Priority = Next() };
        _root = Insert(_root, n);
    }
    private int RotateRight(int n) { int l = _nodes[n].Left; _nodes[n].Left = _nodes[l].Right; _nodes[l].Right = n; Update(n); Update(l); return l; }
    private int RotateLeft(int n) { int r = _nodes[n].Right; _nodes[n].Right = _nodes[r].Left; _nodes[r].Left = n; Update(n); Update(r); return r; }
    private int Insert(int root, int n)
    {
        if (root == 0) return n;
        if (_nodes[n].Start < _nodes[root].Start) { _nodes[root].Left = Insert(_nodes[root].Left, n); if (_nodes[_nodes[root].Left].Priority < _nodes[root].Priority) root = RotateRight(root); }
        else { _nodes[root].Right = Insert(_nodes[root].Right, n); if (_nodes[_nodes[root].Right].Priority < _nodes[root].Priority) root = RotateLeft(root); }
        Update(root); return root;
    }
    private int Remove(int n, long start)
    {
        if (n == 0) return 0;
        if (start < _nodes[n].Start) _nodes[n].Left = Remove(_nodes[n].Left, start);
        else if (start > _nodes[n].Start) _nodes[n].Right = Remove(_nodes[n].Right, start);
        else
        {
            if (_nodes[n].Left == 0) { int replacement = _nodes[n].Right; Recycle(n); return replacement; }
            if (_nodes[n].Right == 0) { int replacement = _nodes[n].Left; Recycle(n); return replacement; }
            if (_nodes[_nodes[n].Left].Priority < _nodes[_nodes[n].Right].Priority) { n = RotateRight(n); _nodes[n].Right = Remove(_nodes[n].Right, start); }
            else { n = RotateLeft(n); _nodes[n].Left = Remove(_nodes[n].Left, start); }
        }
        Update(n); return n;
    }
    private void Recycle(int n)
    {
        _nodes[n] = default;
        _nodes[n].Right = _free;
        _free = n;
    }
    public bool Contains(long start, long length)
    {
        int n = _root, candidate = 0;
        while (n != 0) { if (_nodes[n].Start <= start) { candidate = n; n = _nodes[n].Right; } else n = _nodes[n].Left; }
        return candidate != 0 && length > 0 && start - _nodes[candidate].Start <= _nodes[candidate].Length - length;
    }
    public long AvailableFrom(long start)
    {
        int n = _root, candidate = 0;
        while (n != 0) { if (_nodes[n].Start <= start) { candidate = n; n = _nodes[n].Right; } else n = _nodes[n].Left; }
        return candidate == 0 ? 0 : Math.Max(0, _nodes[candidate].Start + _nodes[candidate].Length - start);
    }
    /// <summary>Length of the contiguous free run ending at <paramref name="end"/>, or 0 if <paramref name="end"/> - 1 is not free.</summary>
    public long AvailableBefore(long end)
    {
        if (end <= 0) return 0;
        int n = _root, candidate = 0;
        while (n != 0) { if (_nodes[n].Start < end) { candidate = n; n = _nodes[n].Right; } else n = _nodes[n].Left; }
        return candidate != 0 && _nodes[candidate].Start + _nodes[candidate].Length >= end
            ? end - _nodes[candidate].Start : 0;
    }
    public bool Reserve(long start, long length)
    {
        int n = _root, candidate = 0;
        while (n != 0) { if (_nodes[n].Start <= start) { candidate = n; n = _nodes[n].Right; } else n = _nodes[n].Left; }
        if (candidate == 0 || length <= 0) return false;
        var old = _nodes[candidate];
        if (start - old.Start > old.Length - length) return false;
        _root = Remove(_root, old.Start);
        if (old.Start < start) Add(old.Start, start - old.Start);
        long end = checked(start + length), oldEnd = old.Start + old.Length;
        if (end < oldEnd) Add(end, oldEnd - end);
        return true;
    }
    public void Release(long start, long length)
    {
        if (start < 0 || length <= 0 || start > long.MaxValue - length) throw new ArgumentOutOfRangeException(nameof(length));
        long end = start + length;
        int predecessor = 0, successor = 0, n = _root;
        while (n != 0)
        {
            if (_nodes[n].Start <= start) { predecessor = n; n = _nodes[n].Right; }
            else { successor = n; n = _nodes[n].Left; }
        }
        if (predecessor != 0)
        {
            long predecessorEnd = _nodes[predecessor].Start + _nodes[predecessor].Length;
            if (predecessorEnd > start) throw new InvalidOperationException("Released range overlaps free space.");
            if (predecessorEnd == start)
            {
                start = _nodes[predecessor].Start;
                length = checked(length + _nodes[predecessor].Length);
                _root = Remove(_root, _nodes[predecessor].Start);
            }
        }
        if (successor != 0)
        {
            if (_nodes[successor].Start < end) throw new InvalidOperationException("Released range overlaps free space.");
            if (_nodes[successor].Start == end)
            {
                length = checked(length + _nodes[successor].Length);
                _root = Remove(_root, _nodes[successor].Start);
            }
        }
        Add(start, length);
    }
    public long FindFirstFit(long length, long before = long.MaxValue, long after = 0, int alignment = 1) =>
        alignment <= 1 ? Find(_root, length, before, after) : FindAligned(_root, length, before, after, alignment);
    /// <summary>Start of the largest free run inside [after, before), clipped to those bounds, or -1.</summary>
    public long FindLargest(long before, long after, out long length)
    {
        long start = -1; length = 0;
        LargestWithin(_root, before, after, ref start, ref length);
        return start;
    }
    private void LargestWithin(int n, long before, long after, ref long bestStart, ref long bestLength)
    {
        // Only a subtree whose longest run beats the best so far can improve it.
        if (n == 0 || _nodes[n].Max <= bestLength) return;
        var node = _nodes[n];
        long start = Math.Max(after, node.Start), end = Math.Min(before, node.Start + node.Length);
        if (end - start > bestLength) { bestStart = start; bestLength = end - start; }
        if (node.Start > after) LargestWithin(node.Left, before, after, ref bestStart, ref bestLength);
        if (node.Start < before) LargestWithin(node.Right, before, after, ref bestStart, ref bestLength);
    }
    /// <summary>Start of the smallest free run of at least <paramref name="length"/> inside [after, before), or -1.</summary>
    public long FindBestFit(long length, long before = long.MaxValue, long after = 0, Func<long, long, bool>? accept = null)
    {
        long start = -1, best = long.MaxValue;
        BestFit(_root, length, before, after, accept, ref start, ref best);
        return start;
    }
    private void BestFit(int n, long length, long before, long after, Func<long, long, bool>? accept, ref long bestStart, ref long bestLength)
    {
        if (n == 0 || _nodes[n].Max < length || bestLength == length) return;
        var node = _nodes[n];
        long start = Math.Max(after, node.Start), available = Math.Min(before, node.Start + node.Length) - start;
        if (available >= length && available < bestLength && (accept == null || accept(start, available))) { bestStart = start; bestLength = available; }
        if (node.Start > after) BestFit(node.Left, length, before, after, accept, ref bestStart, ref bestLength);
        if (node.Start < before) BestFit(node.Right, length, before, after, accept, ref bestStart, ref bestLength);
    }
    public long FindLastFit(long length, long before = long.MaxValue, long after = 0) => FindLast(_root, length, before, after);
    private long FindLast(int n, long length, long before, long after)
    {
        if (n == 0 || length <= 0 || _nodes[n].Max < length) return -1;
        var node = _nodes[n];
        if (node.Start >= before) return FindLast(node.Left, length, before, after);
        if (node.Start + node.Length <= after) return FindLast(node.Right, length, before, after);
        long candidate = FindLast(node.Right, length, before, after);
        if (candidate >= 0) return candidate;
        // The start of the highest run that fits, so that the whole run remains available.
        long start = Math.Max(after, node.Start);
        if (start <= Math.Min(before, node.Start + node.Length) - length) return start;
        return FindLast(node.Left, length, before, after);
    }
    private long Find(int n, long length, long before, long after)
    {
        if (n == 0 || length <= 0 || _nodes[n].Max < length) return -1;
        var node = _nodes[n];
        if (node.Start >= before) return Find(node.Left, length, before, after);
        if (node.Start + node.Length <= after) return Find(node.Right, length, before, after);
        long candidate = Find(node.Left, length, before, after);
        if (candidate >= 0) return candidate;
        long start = Math.Max(after, node.Start);
        if (start <= before - length && start <= node.Start + node.Length - length) return start;
        return Find(node.Right, length, before, after);
    }
    private long FindAligned(int n, long length, long before, long after, int alignment)
    {
        if (n == 0 || length <= 0 || _nodes[n].Max < length) return -1;
        var node = _nodes[n];
        if (node.Start >= before) return FindAligned(node.Left, length, before, after, alignment);
        if (node.Start + node.Length <= after) return FindAligned(node.Right, length, before, after, alignment);
        long candidate = FindAligned(node.Left, length, before, after, alignment);
        if (candidate >= 0) return candidate;
        long start = Math.Max(after, node.Start);
        long rem = start % alignment;
        long aligned = rem == 0 ? start : start <= long.MaxValue - alignment ? start + (alignment - rem) : long.MaxValue;
        long end = Math.Min(before, node.Start + node.Length);
        if (end >= length && aligned <= end - length) return aligned;
        return FindAligned(node.Right, length, before, after, alignment);
    }
    public void Dispose()
    {
        if (_nodes.Length == 0) return;
        ArrayPool<Node>.Shared.Return(_nodes); _nodes = []; _root = 0; _count = 0; _free = 0;
    }
}
