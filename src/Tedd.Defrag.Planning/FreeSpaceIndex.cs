using Tedd.Defrag.Core;
using System.Buffers;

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
        try { foreach (var range in ranges) Add(range.Start, range.Length); }
        catch { ArrayPool<Node>.Shared.Return(_nodes); _nodes = []; throw; }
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
    public long FindFirstFit(long length, long before = long.MaxValue, long after = 0) => Find(_root, length, before, after);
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
    public void Dispose()
    {
        if (_nodes.Length == 0) return;
        ArrayPool<Node>.Shared.Return(_nodes); _nodes = []; _root = 0; _count = 0; _free = 0;
    }
}
