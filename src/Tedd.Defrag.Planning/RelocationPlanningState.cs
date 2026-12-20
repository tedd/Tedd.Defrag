using System.Buffers;
using Tedd.Defrag.Core;

namespace Tedd.Defrag.Planning;

/// <summary>Fixed final placements and a dependency frontier over the remaining physical extents.</summary>
internal sealed class RelocationPlanningState
{
    private sealed record Piece(int File, long Vcn, long Source, long Target, long Length);
    private enum Displacement { Moved, Pinned, NoScratch, ShiftInstead }
    private sealed class TargetComparer : IComparer<Piece>
    {
        public static readonly TargetComparer Instance = new();
        public int Compare(Piece? a, Piece? b) => a!.Target.CompareTo(b!.Target);
    }
    private sealed class SourceComparer : IComparer<Piece>
    {
        public static readonly SourceComparer Instance = new();
        public int Compare(Piece? a, Piece? b) => a!.Source.CompareTo(b!.Source);
    }
    private static readonly IComparer<Piece> ByTarget = TargetComparer.Instance;
    private static readonly IComparer<Piece> BySource = SourceComparer.Instance;
    private readonly SortedSet<Piece> pending = new(ByTarget), sources = new(BySource), vacating = new(BySource), ready = new(ByTarget);
    private readonly Dictionary<long, Piece> arrivedBySource = [];
    private readonly long[] targets, lengths;
    private int[] order;
    private readonly int[] supporting;
    private readonly ClusterRange[] goalsByAddress;
    private readonly HashSet<int> constrained = [];
    private readonly Dictionary<int, Extent[]> scattered = [];
    private readonly FileTable files;
    private readonly Action checkpoint;
    // Live set of the session: a file blocked after planning is a barrier from then on.
    private readonly IReadOnlySet<ulong>? blocked;
    private FreeSpaceIndex free;
    private int workSinceCheckpoint;
    public bool AllocationInvalid { get; set; }

    public RelocationPlanningState(VolumeLayout layout, int[] candidateOrder, int count, FreeSpaceIndex free,
        PathRules rules, IReadOnlySet<ulong>? blockedFiles, Action check, JobRequest? defragRequest = null,
        RelocationPlanningState? previous = null, bool packing = false, long snapshotMaxFragmentClusters = 0, int vssAlignment = 1)
    {
        files = layout.Table;
        // Goals from an invalidated plan stay where still feasible, so a new barrier
        // re-plans only the goals it overlaps instead of shifting completed placements.
        if (previous != null && !ReferenceEquals(previous.files, files)) previous = null;
        order = candidateOrder.AsSpan(0, count).ToArray();
        targets = new long[files.Count]; Array.Fill(targets, -1);
        lengths = new long[files.Count];
        this.free = free;
        checkpoint = check;
        blocked = blockedFiles;
        // Free clusters and eligible source clusters form the placement domain. All other
        // allocation, including unknown owners, remains an immovable barrier.
        byte[] domain = layout.Bitmap.ToArray();
        int fileCount = files.Count;
        byte[] eligible = ArrayPool<byte>.Shared.Rent(Math.Max(1, fileCount));
        byte[] pinned = ArrayPool<byte>.Shared.Rent(Math.Max(1, fileCount));
        eligible.AsSpan(0, fileCount).Clear();
        pinned.AsSpan(0, fileCount).Clear();
        try
        {
            if (defragRequest == null)
            {
                for (int i = 0; i < order.Length; i++)
                {
                    CheckWork();
                    int index = order[i];
                    ref readonly FileEntry file = ref files[index];
                    ReadOnlySpan<Extent> extents = files.GetExtents(index);
                    if (!file.Movable || !rules.IsSelected(files, index) || rules.IsExcluded(files, index) || blockedFiles?.Contains(file.FileId) == true || !HasDenseVcns(extents)) continue;
                    if (!TryClaimExtents(extents, domain, layout.TotalClusters, out long totalLen)) continue;
                    eligible[index] = 1;
                    lengths[index] = totalLen;
                }
            }
            else
            {
                HashSet<int>? targetSet = snapshotMaxFragmentClusters > 0 ? new HashSet<int>(order) : null;
                for (int index = 0; index < fileCount; index++)
                {
                    CheckWork();
                    ref readonly FileEntry file = ref files[index];
                    ReadOnlySpan<Extent> extents = files.GetExtents(index);
                    if (!file.Movable || !rules.IsSelected(files, index) || rules.IsExcluded(files, index) || blockedFiles?.Contains(file.FileId) == true || !HasDenseVcns(extents)) continue;
                    if (!CanSupport(in file, defragRequest)) continue;
                    if (snapshotMaxFragmentClusters > 0)
                    {
                        bool isTarget = targetSet!.Contains(index);
                        if (isTarget)
                        {
                            if (!LayoutPlanner.CanDefragmentUnderSnapshotCap(extents, snapshotMaxFragmentClusters)) continue;
                        }
                        else if (LayoutPlanner.HasExtentAtOrAbove(extents, snapshotMaxFragmentClusters))
                        {
                            continue;
                        }
                    }
                    if (!TryClaimExtents(extents, domain, layout.TotalClusters, out long totalLen)) continue;
                    eligible[index] = 1;
                    lengths[index] = totalLen;
                }
            }
            if (layout.MftZone.Length > 0) BitmapOperations.SetRange(domain, layout.MftZone.Start, layout.MftZone.Length, true);
            int[] candidates = order;
            // A file without a placement stays where it is, so its clusters cannot be
            // another file's goal. Pin such files and re-plan until no goal overlaps them.
            while (true)
            {
                var unplaced = PlanPlacements();
                if (unplaced.Count == 0) break;
                foreach (int index in unplaced)
                {
                    pinned[index] = 1;
                    foreach (var extent in files.GetExtents(index)) BitmapOperations.SetRange(domain, extent.Lcn, extent.Length, true);
                }
            }
            var goalRanges = new List<ClusterRange>(order.Length);
            foreach (int index in order)
            {
                if (targets[index] < 0) continue;
                if (scattered.TryGetValue(index, out var parts))
                {
                    foreach (var part in parts) goalRanges.Add(new(part.Lcn, part.Length));
                }
                else
                {
                    goalRanges.Add(new(targets[index], lengths[index]));
                }
            }
            goalsByAddress = goalRanges.ToArray();
            Array.Sort(goalsByAddress, static (a, b) => a.Start.CompareTo(b.Start));
            if (defragRequest == null)
            {
                supporting = [];
            }
            else
            {
                var sup = new List<int>();
                for (int index = 0; index < fileCount; index++)
                    if (eligible[index] != 0 && targets[index] < 0 && pinned[index] == 0) sup.Add(index);
                supporting = sup.ToArray();
            }
            Reconcile(free, blockedFiles);

            // Returns eligible files that received no placement while their clusters were open to other goals.
            List<int> PlanPlacements()
            {
                Array.Fill(targets, -1);
                constrained.Clear(); scattered.Clear();
                order = candidates;
                long cursor = 0;
                var unplaced = new List<int>();
                using var placements = FreeSpaceIndex.CreateFromBitmap(domain, layout.TotalClusters, progress: _ => checkpoint());
                if (previous != null)
                    foreach (int index in previous.order)
                    {
                        CheckWork();
                        if (previous.targets[index] < 0 || eligible[index] == 0 || pinned[index] != 0 || previous.lengths[index] != lengths[index]) continue;
                        if (previous.scattered.TryGetValue(index, out var prevParts))
                        {
                            bool fits = true;
                            foreach (var part in prevParts) if (!placements.Contains(part.Lcn, part.Length)) { fits = false; break; }
                            if (!fits) continue;
                            foreach (var part in prevParts) placements.Reserve(part.Lcn, part.Length);
                            targets[index] = previous.targets[index];
                            scattered[index] = prevParts;
                        }
                        else
                        {
                            long prevTarget = previous.targets[index], prevLen = lengths[index];
                            if (!placements.Contains(prevTarget, prevLen)) continue;
                            placements.Reserve(prevTarget, prevLen);
                            targets[index] = prevTarget;
                        }
                    }
                foreach (int index in order)
                {
                    CheckWork();
                    if (eligible[index] == 0 || pinned[index] != 0) { constrained.Add(index); continue; }
                    if (lengths[index] == 0) continue;
                    if (targets[index] >= 0) { cursor = Math.Max(cursor, targets[index] + lengths[index]); continue; }
                    if (defragRequest != null && files[index].Extents.Count < 2) continue;
                    long target = -1, preserved = 0;
                    if (defragRequest != null)
                    {
                        ReadOnlySpan<Extent> fileExtents = files.GetExtents(index);
                        var anchors = new Dictionary<long, long>();
                        foreach (var extent in fileExtents)
                        {
                            long anchor = extent.Lcn - extent.Vcn;
                            if (anchor >= 0) anchors[anchor] = anchors.GetValueOrDefault(anchor) + extent.Length;
                        }
                        foreach (var (anchor, clusters) in anchors)
                        {
                            if (clusters <= preserved || !placements.Contains(anchor, lengths[index])) continue;
                            if (snapshotMaxFragmentClusters > 0 && !AnchorPreservesLargeExtents(fileExtents, anchor, snapshotMaxFragmentClusters)) continue;
                            target = anchor; preserved = clusters;
                        }
                    }
                    // Packing takes the lowest range that holds the whole stream, so a smaller
                    // stream later in physical order still fills a hole a larger one skipped.
                    if (target < 0)
                    {
                        if (defragRequest != null && snapshotMaxFragmentClusters > 0 && LayoutPlanner.HasExtentAtOrAbove(files.GetExtents(index), snapshotMaxFragmentClusters))
                        {
                            if (KeepInPlace(index)) constrained.Add(index);
                            else { constrained.Add(index); unplaced.Add(index); }
                            continue;
                        }
                        long after = defragRequest == null && !packing ? cursor : 0;
                        target = vssAlignment > 1
                            ? placements.FindFirstFit(lengths[index], after: after, alignment: vssAlignment)
                            : placements.FindFirstFit(lengths[index], after: after);
                        if (target < 0 && vssAlignment > 1) target = placements.FindFirstFit(lengths[index], after: after);
                    }
                    // Out of order but contiguous is preferable to leaving the stream in place.
                    if (target < 0 && defragRequest == null) target = placements.FindFirstFit(lengths[index]);
                    if (target < 0)
                    {
                        if (KeepInPlace(index)) constrained.Add(index);
                        else if (!Scatter(index)) { constrained.Add(index); unplaced.Add(index); }
                        continue;
                    }
                    placements.Reserve(target, lengths[index]);
                    targets[index] = target;
                    cursor = Math.Max(cursor, target + lengths[index]);
                }
                if (defragRequest != null)
                {
                    var displaced = new List<int>();
                    var keptInPlace = new List<int>();
                    for (int index = 0; index < fileCount; index++)
                    {
                        if (eligible[index] == 0) continue;
                        CheckWork();
                        if (targets[index] >= 0 || pinned[index] != 0 || constrained.Contains(index)) continue;
                        if (!KeepInPlace(index)) displaced.Add(index);
                        else keptInPlace.Add(index);
                    }
                    // Keep supporting files contiguous when a target displaces them. Unaffected
                    // files retain their physical anchors and consume no relocation budget.
                    // When free space is broken into small gaps (Swiss-cheese), coalesce a minimal
                    // window of contiguous neighbors instead of pinning blockers in a cascade.
                    List<(int Index, long Start, long Length)>? keptSorted = null;
                    bool[]? keptEvicted = null;
                    int coalesceStart = 0;
                    var coalescedNeighbors = new List<int>();
                    foreach (int index in displaced.OrderByDescending(index => lengths[index]).ThenBy(index => index))
                    {
                        CheckWork();
                        long target = vssAlignment > 1
                            ? placements.FindFirstFit(lengths[index], alignment: vssAlignment)
                            : placements.FindFirstFit(lengths[index]);
                        if (target < 0 && vssAlignment > 1) target = placements.FindFirstFit(lengths[index]);
                        if (target >= 0) { placements.Reserve(target, lengths[index]); targets[index] = target; }
                        else if (TryCoalesceNeighborsFor(index)) { }
                        else if (!Scatter(index)) { constrained.Add(index); unplaced.Add(index); continue; }
                        cursor = Math.Max(cursor, targets[index] + lengths[index]);
                    }
                    order = order.Concat(displaced.Where(index => targets[index] >= 0)).Concat(coalescedNeighbors).Distinct().ToArray();

                    bool TryCoalesceNeighborsFor(int displacedIndex)
                    {
                        long needed = lengths[displacedIndex];
                        if (keptSorted == null)
                        {
                            keptSorted = new List<(int Index, long Start, long Length)>(keptInPlace.Count);
                            foreach (int keptIdx in keptInPlace)
                            {
                                var ext = files.GetExtents(keptIdx);
                                if (ext.Length == 1)
                                    keptSorted.Add((keptIdx, ext[0].Lcn, ext[0].Length));
                            }
                            keptSorted.Sort(static (a, b) => a.Start.CompareTo(b.Start));
                            keptEvicted = new bool[keptSorted.Count];
                        }
                        int n = keptSorted.Count;
                        if (n == 0) return false;

                        for (int pass = 0; pass < 2; pass++)
                        {
                            int begin = pass == 0 ? coalesceStart : 0;
                            int limit = pass == 0 ? n : coalesceStart;
                            int i = begin;
                            while (i < limit)
                            {
                                CheckWork();
                                if (keptEvicted![i]) { i++; continue; }
                                long leadFree = placements.AvailableBefore(keptSorted[i].Start);
                                long regionStart = keptSorted[i].Start - leadFree;
                                long freeAccum = leadFree;
                                int j = i;
                                while (j < n && !keptEvicted[j])
                                {
                                    CheckWork();
                                    long jEnd = keptSorted[j].Start + keptSorted[j].Length;
                                    long gapAfter = placements.AvailableFrom(jEnd);
                                    freeAccum += gapAfter;
                                    if (freeAccum >= needed)
                                    {
                                        // Release kept neighbors [i..j] so their gaps coalesce into one contiguous run.
                                        for (int m = i; m <= j; m++)
                                            placements.Release(keptSorted[m].Start, keptSorted[m].Length);
                                        long pos = regionStart;
                                        for (int m = i; m <= j; m++)
                                        {
                                            var entry = keptSorted[m];
                                            if (!placements.Reserve(pos, entry.Length))
                                                throw new InvalidOperationException("Neighbor coalescing reservation failed.");
                                            targets[entry.Index] = pos;
                                            keptEvicted[m] = true;
                                            coalescedNeighbors.Add(entry.Index);
                                            pos += entry.Length;
                                        }
                                        if (!placements.Reserve(pos, needed))
                                            throw new InvalidOperationException("Displaced blocker reservation failed after coalescing.");
                                        targets[displacedIndex] = pos;
                                        coalesceStart = j + 1 < n ? j + 1 : 0;
                                        return true;
                                    }
                                    if (j + 1 < n && !keptEvicted[j + 1] && keptSorted[j + 1].Start == jEnd + gapAfter)
                                        j++;
                                    else
                                        break;
                                }
                                i = j + 1;
                            }
                        }
                        return false;
                    }
                }
                return unplaced;

                bool KeepInPlace(int index)
                {
                    ReadOnlySpan<Extent> extents = files.GetExtents(index);
                    foreach (var e in extents)
                        if (!placements.Contains(e.Lcn, e.Length)) return false;
                    foreach (var extent in extents) placements.Reserve(extent.Lcn, extent.Length);
                    return true;
                }

                // No contiguous range remains, but the domain still holds enough clusters. A
                // multi-extent goal keeps the stream movable instead of pinning clusters that
                // other goals already claimed.
                bool Scatter(int index)
                {
                    var parts = new List<Extent>();
                    long vcn = 0;
                    while (vcn < lengths[index])
                    {
                        // Largest ranges first keeps the goal to as few extents as possible.
                        long remaining = lengths[index] - vcn;
                        long start = placements.FindFirstFit(Math.Min(remaining, placements.Largest));
                        if (start < 0 || placements.Largest == 0) break;
                        long length = Math.Min(remaining, placements.AvailableFrom(start));
                        placements.Reserve(start, length);
                        parts.Add(new(vcn, start, length));
                        vcn += length;
                    }
                    // Defragmentation and packing must not spend writes on a layout that is no less fragmented.
                    if (vcn < lengths[index] || (defragRequest != null || packing) && parts.Count >= files[index].Extents.Count)
                    {
                        foreach (var part in parts) placements.Release(part.Lcn, part.Length);
                        return false;
                    }
                    targets[index] = parts[0].Lcn;
                    scattered[index] = parts.ToArray();
                    return true;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(eligible);
            ArrayPool<byte>.Shared.Return(pinned);
        }
    }

    private Extent[] Goal(int index) =>
        scattered.TryGetValue(index, out var parts) ? parts : [new(0, targets[index], lengths[index])];

    private void CheckWork()
    {
        if ((++workSinceCheckpoint & 1023) == 0) checkpoint();
    }

    private static bool AnchorPreservesLargeExtents(ReadOnlySpan<Extent> extents, long anchor, long maxFragmentClusters)
    {
        foreach (var extent in extents)
            if (!extent.IsSparse && extent.Length >= maxFragmentClusters && extent.Lcn != anchor + extent.Vcn)
                return false;
        return true;
    }

    private static bool CanSupport(in FileEntry file, JobRequest request)
    {
        if (file.Size < request.MinimumFileBytes || request.MaximumFileBytes > 0 && file.Size > request.MaximumFileBytes) return false;
        if ((file.Flags & StreamFlags.Metadata) != 0)
            return request.Operation == Operation.OptimizeMft && (file.FileId & 0xFFFFFFFFFFFF) == 0;
        return (file.Flags & StreamFlags.Directory) == 0 || request.Operation == Operation.DirectoryIndexes;
    }

    private static bool TryClaimExtents(ReadOnlySpan<Extent> extents, byte[] domain, long totalClusters, out long totalLen)
    {
        totalLen = 0;
        for (int i = 0; i < extents.Length; i++)
        {
            var extent = extents[i];
            if (extent.IsSparse || extent.Lcn < 0 || extent.Length <= 0 || extent.End > totalClusters ||
                BitmapOperations.CountRange(domain, extent.Lcn, extent.Length) != extent.Length)
            {
                // Roll back any clusters already cleared for earlier extents of this file.
                for (int j = 0; j < i; j++)
                    BitmapOperations.SetRange(domain, extents[j].Lcn, extents[j].Length, true);
                totalLen = 0;
                return false;
            }
            BitmapOperations.SetRange(domain, extent.Lcn, extent.Length, false);
            totalLen = checked(totalLen + extent.Length);
        }
        return totalLen > 0;
    }

    private static bool HasDenseVcns(ReadOnlySpan<Extent> extents)
    {
        long vcn = 0;
        foreach (var extent in extents)
        {
            if (extent.IsSparse || extent.Length <= 0 || extent.Vcn != vcn) return false;
            vcn = checked(vcn + extent.Length);
        }
        return vcn > 0;
    }

    public void Reconcile(FreeSpaceIndex allocation, IReadOnlySet<ulong>? blockedFiles)
    {
        free = allocation;
        pending.Clear(); sources.Clear(); ready.Clear(); vacating.Clear(); arrivedBySource.Clear();
        foreach (int index in order)
        {
            CheckWork();
            long fileTarget = targets[index];
            if (fileTarget < 0 || constrained.Contains(index)) continue;
            ref readonly FileEntry file = ref files[index];
            if (!file.Movable || blockedFiles?.Contains(file.FileId) == true)
            { constrained.Add(index); continue; }
            ReadOnlySpan<Extent> extents = files.GetExtents(index);
            long vcnCheck = 0;
            bool dense = true;
            foreach (var e in extents)
            {
                if (e.IsSparse || e.Length <= 0 || e.Vcn != vcnCheck) { dense = false; break; }
                vcnCheck = checked(vcnCheck + e.Length);
            }
            if (!dense || vcnCheck == 0 || vcnCheck != lengths[index])
            { constrained.Add(index); continue; }
            if (!scattered.TryGetValue(index, out var goal))
            {
                foreach (var extent in extents)
                {
                    long target = fileTarget + extent.Vcn;
                    if (extent.Lcn != target) Add(new(index, extent.Vcn, extent.Lcn, target, extent.Length));
                }
            }
            else
            {
                int part = 0;
                foreach (var extent in extents)
                {
                    // Split each source extent at goal-extent boundaries; both are ordered by VCN.
                    for (long vcn = extent.Vcn; vcn < extent.Vcn + extent.Length;)
                    {
                        while (goal[part].Vcn + goal[part].Length <= vcn) part++;
                        long length = Math.Min(extent.Vcn + extent.Length, goal[part].Vcn + goal[part].Length) - vcn;
                        long source = extent.Lcn + vcn - extent.Vcn, target = goal[part].Lcn + vcn - goal[part].Vcn;
                        if (source != target) Add(new(index, vcn, source, target, length));
                        vcn += length;
                    }
                }
            }
        }
        foreach (int index in supporting)
        {
            CheckWork();
            ref readonly FileEntry file = ref files[index];
            ReadOnlySpan<Extent> extents = files.GetExtents(index);
            if (!file.Movable || blockedFiles?.Contains(file.FileId) == true || !HasDenseVcns(extents)) continue;
            foreach (var extent in extents) Add(new(index, extent.Vcn, extent.Lcn, -1, extent.Length));
        }
        AllocationInvalid = false;
    }

    public MovePlan NextBatch(long budget, long chunk, int maximumMoves)
    {
        var moves = new List<PlannedMove>(Math.Min(maximumMoves, pending.Count));
        long clusters = 0;
        if (free.Largest == 0 && vacating.Count == 0 && arrivedBySource.Count == 0)
        {
            foreach (var item in pending) constrained.Add(item.File);
            pending.Clear(); ready.Clear();
        }
        // Free space below the lowest pending goal belongs to no goal: a stream displaced
        // there is never displaced again.
        long front = pending.Count == 0 ? 0 : pending.Min!.Target;
        // Goal ranges that verified moves have cleared are filled first, wherever they lie.
        List<Piece>? deferredReady = null;
        foreach (var piece in ready.ToArray())
        {
            if (moves.Count >= maximumMoves || budget <= 0) break;
            ready.Remove(piece);
            CheckWork();
            if (!pending.Contains(piece)) continue;
            if (Retired(piece.File)) { Withdraw(piece); continue; }
            if (arrivedBySource.ContainsKey(piece.Source)) { (deferredReady ??= []).Add(piece); continue; }
            if (free.AvailableFrom(piece.Target) >= piece.Length) Fill(piece, piece.Target, piece.Length);
        }
        if (deferredReady != null) foreach (var piece in deferredReady) ready.Add(piece);
        // Sweep the remaining goals in address order: clear each range, then fill it. A run
        // of goals that yield nothing ends the batch, but an empty batch scans every goal.
        long after = 0;
        int idle = 0;
        bool exhausted = false, scanned = false;
        while (moves.Count < maximumMoves && budget > 0 && !exhausted && (moves.Count == 0 || idle < 64))
        {
            CheckWork();
            var piece = pending.GetViewBetween(Key(after), Key(long.MaxValue)).Min;
            if (piece == null) { scanned = true; break; }
            after = piece.Target + piece.Length;
            if (Retired(piece.File)) { Withdraw(piece); continue; }
            int before = moves.Count;
            Advance(piece);
            idle = moves.Count > before ? 0 : idle + 1;
        }
        if (moves.Count == 0 && scanned && budget > 0 && vacating.Count == 0 && arrivedBySource.Count == 0)
        {
            // Nothing can move while goals remain and nothing is in flight: their space is unreachable.
            foreach (var item in pending) constrained.Add(item.File);
            pending.Clear(); ready.Clear();
        }
        return new(moves.ToArray(), clusters, order.Length, constrained.Count,
            "Fixed final placements; cleared goal ranges are filled first, then a sweep in goal order clears the next ranges. Displaced extents go to their own goal when it is free, otherwise beyond it.");

        void Fill(Piece piece, long at, long length)
        {
            for (long offset = at - piece.Target; length > 0 && moves.Count < maximumMoves && budget > 0;)
            {
                long count = Math.Min(Math.Min(chunk, budget), length);
                Emit(piece, offset, piece.Target + offset, count, staging: false);
                piece = new(piece.File, piece.Vcn + offset + count, piece.Source + offset + count, piece.Target + offset + count, piece.Length - offset - count);
                offset = 0; length -= count;
            }
        }

        // Clears the occupants of one goal range and fills whatever part of it is free.
        void Advance(Piece goal)
        {
            long start = goal.Target, end = goal.Target + goal.Length;
            var occupants = new List<Piece>();
            if (start > 0)
            {
                var head = Predecessor(sources, start - 1);
                if (head != null && head.Source + head.Length > start) occupants.Add(head);
            }
            foreach (var piece in sources.GetViewBetween(Key(start), Key(end - 1))) occupants.Add(piece);
            // Every cluster of the range is free, owned by a registered extent, or being
            // vacated by a move of this batch. Anything else is a barrier the plan cannot clear.
            long covered = start;
            bool waiting = false;
            foreach (var piece in occupants)
            {
                // A blocked occupant cannot move. Retire the goal before any move is written
                // for it; the deferred re-plan gives it a new target.
                if (IsBlocked(piece.File)) { constrained.Add(goal.File); Withdraw(goal); return; }
                if (piece.Source > covered && !Gap(covered, piece.Source)) return;
                covered = Math.Max(covered, piece.Source + piece.Length);
            }
            if (covered < end && !Gap(covered, end)) return;
            bool stuck = false;
            foreach (var piece in occupants)
            {
                if (moves.Count >= maximumMoves || budget <= 0) return;
                // A piece whose staging move is still in flight moves on once it lands.
                if (arrivedBySource.ContainsKey(piece.Source)) { waiting = true; continue; }
                // The whole piece moves, not only the overlap: the rest lies in a later goal
                // range and would be displaced anyway, and a split piece costs a move per part.
                switch (Displace(piece, goal))
                {
                    case Displacement.Pinned: return;
                    case Displacement.ShiftInstead: stuck = true; break;
                    case Displacement.NoScratch:
                        // In-flight moves free space once verified; small fills now would
                        // only split streams. Only when nothing is in flight must we make do.
                        if (moves.Count > 0) { exhausted = true; return; }
                        if (vacating.Count > 0) return;
                        stuck = true; break;
                }
            }
            // Fill the free part of the range. A small run waits for the clearing moves
            // unless nothing else can proceed, so that filling stays in whole chunks.
            for (long at = free.FindFirstFit(1, end, start); at >= 0 && moves.Count < maximumMoves && budget > 0; at = free.FindFirstFit(1, end, at))
            {
                CheckWork();
                var piece = Predecessor(pending, at);
                if (piece == null || piece.File != goal.File || piece.Target + piece.Length <= at) break;
                long run = Math.Min(free.AvailableFrom(at), piece.Target + piece.Length - at);
                if (run < Math.Min(chunk, piece.Target + piece.Length - at) && !stuck && (occupants.Count > 0 || waiting)) break;
                Fill(piece, at, run);
                at += run;
                if (at >= end) break;
            }

            bool Gap(long from, long to)
            {
                if (free.AvailableFrom(from) >= to - from) return true;
                var inFlight = Predecessor(vacating, to - 1);
                if (inFlight != null && inFlight.Source + inFlight.Length > from) { waiting = true; return true; }
                // A retired, failed or externally changed file pins an originally movable
                // target. Retire the whole goal; moving its other pieces would only fragment it.
                constrained.Add(goal.File);
                Withdraw(goal);
                return false;
            }
        }

        // Moves an occupant out of a goal range: to its own goal when that is free, to a
        // permanent place for a blocker, otherwise to scratch space.
        Displacement Displace(Piece piece, Piece goal)
        {
            long offset = 0, remaining = piece.Length;
            while (remaining > 0 && moves.Count < maximumMoves && budget > 0)
            {
                CheckWork();
                long size = Math.Min(Math.Min(chunk, budget), remaining);
                long destination; bool final = false;
                if (piece.Target >= 0 && Math.Min(free.AvailableFrom(piece.Target + offset), size) == size)
                { destination = piece.Target + offset; final = true; }
                else if (piece.Target < 0)
                {
                    (destination, long room) = SupportingDestination();
                    if (destination < 0 || room == 0)
                    {
                        // No permanent room for this blocker. Retire the dependent goal.
                        constrained.Add(goal.File); Withdraw(goal);
                        return Displacement.Pinned;
                    }
                    size = Math.Min(size, room);
                }
                else
                {
                    destination = Scratch(piece, size, goal.Target, goal.Target + goal.Length, out long room);
                    if (destination < 0) return Displacement.NoScratch;
                    // Shifting a stream within its own range moves only the free run each
                    // batch; take scratch only where it allows a larger move than that.
                    if (piece.File == goal.File && room <= free.AvailableFrom(goal.Target) + free.AvailableFrom(piece.Source + piece.Length)) return Displacement.ShiftInstead;
                    size = Math.Min(size, room);
                }
                Emit(piece, offset, destination, size, staging: !final);
                piece = new(piece.File, piece.Vcn + offset + size, piece.Source + offset + size, piece.Target < 0 ? -1 : piece.Target + offset + size, piece.Length - offset - size);
                offset = 0; remaining -= size;
            }
            return Displacement.Moved;
        }

        // Scratch beyond the occupant's own goal, or below the front, is never displaced
        // again; any other run ahead is displaced again when the sweep reaches it. Space
        // between the front and the current range is never used: the sweep has just
        // cleared it. A whole placement in a later region is preferred to a split one in
        // an earlier region; the smallest run that holds the piece keeps large runs for
        // large pieces, and a split takes the largest run available.
        long Scratch(Piece piece, long size, long rangeStart, long rangeEnd, out long room)
        {
            long goalEnd = piece.Target + piece.Length, beyond = Math.Max(goalEnd, rangeEnd);
            Span<(long Before, long After)> regions = [(long.MaxValue, beyond), (front, 0), (long.MaxValue, rangeEnd)];
            long found = free.FindBestFit(size, after: beyond);
            if (found < 0) found = free.FindBestFit(size, front);
            // Free space that no pending goal claims, such as a gap before a barrier, is
            // permanent scratch wherever it lies.
            if (found < 0) found = free.FindBestFit(size, rangeEnd, front, (start, _) => !Claimed(start, size));
            // Ahead of the current range the farthest run keeps the piece out of the
            // sweep's way for as long as possible, so that its own goal is reached first.
            if (found < 0) found = free.FindLastFit(size, after: rangeEnd);
            if (found >= 0) { room = size; return found; }
            long best = -1, bestRoom = 0;
            foreach (var (before, after) in regions)
            {
                long largest = free.FindLargest(before, after, out long available);
                if (largest >= 0 && available > bestRoom) { best = largest; bestRoom = available; }
            }
            room = bestRoom;
            return best;
        }

        void Emit(Piece piece, long offset, long destination, long count, bool staging)
        {
            if (!free.Reserve(destination, count)) throw new InvalidOperationException("Relocation destination is not free.");
            Remove(piece);
            if (offset > 0) Add(piece with { Length = offset });
            if (offset + count < piece.Length) Add(new(piece.File, piece.Vcn + offset + count,
                piece.Source + offset + count, piece.Target < 0 ? -1 : piece.Target + offset + count, piece.Length - offset - count));
            if (staging && piece.Target >= 0)
            {
                var displaced = new Piece(piece.File, piece.Vcn + offset, destination, piece.Target + offset, count);
                Add(displaced); arrivedBySource[destination] = displaced;
            }
            if (!vacating.Add(new(piece.File, piece.Vcn + offset, piece.Source + offset, -1, count))) throw new InvalidOperationException("Relocation sources overlap.");
            moves.Add(new(files[piece.File].FileId, piece.File, piece.Vcn + offset, piece.Source + offset, destination, count));
            clusters += count; budget -= count;
        }
    }

    public void MoveCompleted(PlannedMove move)
    {
        vacating.Remove(Key(move.SourceLcn));
        if (arrivedBySource.Remove(move.DestinationLcn, out var piece) && pending.Contains(piece) && !constrained.Contains(piece.File))
            ready.Add(piece);
    }

    public void MoveAborted(PlannedMove move)
    {
        vacating.Remove(Key(move.SourceLcn));
        arrivedBySource.Remove(move.DestinationLcn);
        // The move did not happen, so no part of the stream is at the destination. Remove the
        // staged pieces registered there; the plan continues and the destination can be reused.
        List<Piece>? staged = null;
        foreach (var piece in sources.GetViewBetween(Key(move.DestinationLcn), Key(move.DestinationLcn + move.Clusters - 1)))
            if (piece.File == move.FileIndex) (staged ??= []).Add(piece);
        if (staged != null) foreach (var piece in staged) Remove(piece);
    }

    private bool IsBlocked(int file) => blocked is { Count: > 0 } && blocked.Contains(files[file].FileId);
    // A blocked file leaves the plan when the sweep first reaches one of its pieces.
    private bool Retired(int file)
    {
        if (constrained.Contains(file)) return true;
        if (!IsBlocked(file)) return false;
        constrained.Add(file);
        return true;
    }

    // Verified moves free their sources; goals over that space are filled before the sweep continues.
    public void SpaceReleased(long start, long length)
    {
        var predecessor = Predecessor(pending, start);
        if (predecessor != null && predecessor.Target + predecessor.Length > start) ready.Add(predecessor);
        foreach (var piece in pending.GetViewBetween(Key(start), Key(start + length - 1))) ready.Add(piece);
    }

    private (long Start, long Length) SupportingDestination()
    {
        // Permanent blocker destinations must not consume a pending file's final placement.
        long after = 0;
        foreach (var goal in goalsByAddress)
        {
            CheckWork();
            long start = free.FindFirstFit(1, goal.Start, after);
            if (start >= 0) return (start, Math.Min(free.AvailableFrom(start), goal.Start - start));
            after = goal.End;
        }
        long tail = free.FindFirstFit(1, after: after);
        return (tail, tail < 0 ? 0 : free.AvailableFrom(tail));
    }

    // Whether a pending goal covers any part of [start, start + length).
    private bool Claimed(long start, long length)
    {
        var before = Predecessor(pending, start);
        return before != null && before.Target + before.Length > start || pending.GetViewBetween(Key(start), Key(start + length - 1)).Min != null;
    }

    private static Piece Key(long address) => new(0, 0, address, address, 0);
    private static Piece? Predecessor(SortedSet<Piece> set, long address)
    {
        // The lower bound has both coordinates zero; physical and target addresses are nonnegative.
        return set.GetViewBetween(Key(0), Key(address)).Max;
    }

    private void Add(Piece piece)
    {
        if (!sources.Add(piece)) throw new InvalidOperationException("Relocation sources overlap.");
        if (piece.Target < 0) return;
        if (!pending.Add(piece)) throw new InvalidOperationException("Relocation targets overlap.");
    }
    private void Remove(Piece piece) { pending.Remove(piece); sources.Remove(piece); ready.Remove(piece); }
    // A retired file keeps its sources registered: they stay allocated and pin dependent goals.
    // Its remaining pieces are withdrawn lazily when the sweep reaches them.
    private void Withdraw(Piece piece) { pending.Remove(piece); ready.Remove(piece); }

    public Dictionary<(ulong Id, string Stream), ClusterRange> CaptureGoals()
    {
        var goals = new Dictionary<(ulong, string), ClusterRange>();
        foreach (int index in order)
            if (targets[index] >= 0 && !scattered.ContainsKey(index)) goals.Add((files[index].FileId, files.FormatStreamName(index)), new(targets[index], lengths[index]));
        return goals;
    }
}
