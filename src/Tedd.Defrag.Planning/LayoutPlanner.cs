using Tedd.Defrag.Core;
using System.Buffers;
using System.Diagnostics;

namespace Tedd.Defrag.Planning;

public sealed class LayoutPlanner
{
    public MovePlan Plan(VolumeLayout layout, JobRequest request, CancellationToken cancellationToken = default, PlanningSession? session = null,
        Action<WorkProgress>? progress = null, Action? checkpoint = null, int? maximumMovesOverride = null)
    {
        request.Validate();
        var watch = Stopwatch.StartNew(); long lastReport = -1000;
        int peakWorkers = 0;
        var table = layout.Table;
        int workers = WorkerPolicy.PlanningWorkers(request.Resources, table.Count);
        int maximumMoves = maximumMovesOverride is > 0 ? maximumMovesOverride.Value : checked(request.Resources.MoveQueueDepth * 1024);
        void Checkpoint() { cancellationToken.ThrowIfCancellationRequested(); checkpoint?.Invoke(); }
        void Report(string phase, long done, long total, string unit, int active = 1, int peak = 1, bool force = false)
        {
            peakWorkers = Math.Max(peakWorkers, peak);
            if (!force && watch.ElapsedMilliseconds - lastReport < 200) return;
            progress?.Invoke(new(phase, done, total, unit, phase == "Sorting candidates" ? workers : 1,
                active, peak, ElapsedMilliseconds: watch.ElapsedMilliseconds,
                Acceleration: phase == "Indexing free space" ? WorkerPolicy.BitmapAcceleration :
                    phase == "Ordering physical extents" ? "Stable 16-bit radix sort over contiguous extent records" : "Scalar CPU",
                Detail: phase == "Sorting candidates" ? "Parallel partition sort; deterministic merge. Small inventories use one worker." :
                    phase is "Ordering physical extents" or "Continuing pack plan"
                        ? "Tail sources and leading free ranges are retained as monotonic cursors across execution windows."
                        : "Destination reservations are serial; each destination is unique and source space is retained until the batch finishes."));
            lastReport = watch.ElapsedMilliseconds;
        }
        var rules = PathRules.ForJob(request);
        long snapshotMaxFragmentClusters = SnapshotPolicy.MaxFragmentClusters(request, layout.Volume);
        int vssAlignment = SnapshotPolicy.AlignmentClusters(request, layout.Volume);

        if (request.Operation == Operation.Pack)
        {
            var pack = session?.PackPlan(table);
            if (pack == null)
            {
                Report("Indexing free space", 0, layout.TotalClusters, "clusters", force: true);
                var destList = new List<ClusterRange>(4096);
                BitmapOperations.CollectFreeRanges(layout.Bitmap, layout.TotalClusters, destList, layout.MftZone,
                    cancellationToken, n => { Checkpoint(); Report("Indexing free space", n, layout.TotalClusters, "clusters"); });
                var destinations = destList.ToArray();
                Report("Indexing physical extents", 0, table.Count, "files", force: true);
                pack = PackPlanningState.Create(layout, request, rules, session?.BlockedFiles, destinations,
                    done => Report("Indexing physical extents", done, table.Count, "files"),
                    (done, total) => Report("Ordering physical extents", done, total, "radix entries", force: done == 0 || done == total),
                    Checkpoint, cancellationToken);
                session?.RememberPackPlan(table, pack);
            }
            else Report("Continuing pack plan", pack.SourcesConsumed, pack.SourceCount, "physical extents", active: 0, peak: 0, force: true);

            long packRemaining = request.MaxMoveBytes == 0 ? long.MaxValue : request.MaxMoveBytes / layout.Volume.BytesPerCluster;
            long packChunk = Math.Max(1, 16L * 1024 * 1024 / layout.Volume.BytesPerCluster);
            var plan = pack.NextBatch(packRemaining, packChunk, maximumMoves);
            progress?.Invoke(new("Plan ready", pack.SourcesConsumed, pack.SourceCount, "physical extents", 1, 0, peakWorkers,
                ElapsedMilliseconds: watch.ElapsedMilliseconds, Acceleration: WorkerPolicy.BitmapAcceleration + "; contiguous radix-ordered extents",
                Detail: $"{plan.Moves.Length:N0} moves, {plan.ClustersToMove:N0} clusters, {plan.FilesBlocked:N0} constrained files. Physical cursors persist across {maximumMoves:N0}-move execution windows."));
            return plan;
        }

        bool retainFreeSpace = session != null;
        var free = retainFreeSpace ? session!.FreeSpace(table, request.Operation) : null;
        if (free == null)
        {
            Report("Indexing free space", 0, layout.TotalClusters, "clusters", force: true);
            free = FreeSpaceIndex.CreateFromBitmap(layout.Bitmap, layout.TotalClusters, layout.MftZone,
                cancellationToken, n => { Checkpoint(); Report("Indexing free space", n, layout.TotalClusters, "clusters"); });
            if (retainFreeSpace) session!.RememberFreeSpace(table, request.Operation, free, layout.MftZone);
        }
        else Report("Free-space index ready", 1, 1, "allocation index", active: 0, peak: 0, force: true);
        using var freeOwner = retainFreeSpace ? null : free;
        long remaining = request.MaxMoveBytes == 0 ? long.MaxValue : request.MaxMoveBytes / layout.Volume.BytesPerCluster;
        long chunk = Math.Max(1, 16L * 1024 * 1024 / layout.Volume.BytesPerCluster);
        if (vssAlignment > 1 && chunk >= vssAlignment) chunk = (chunk / vssAlignment) * vssAlignment;
        // A failed move adds a barrier that fixed goals may overlap. Re-plan around it
        // from the cached order rather than retiring every dependent goal in turn.
        RelocationPlanningState? previousPlan = null;
        if (session?.RelocationPlan is { AllocationInvalid: true } stale) { previousPlan = stale; session.RelocationPlan = null; }
        if (session?.RelocationPlan is { } activePlan)
        {
            Report("Continuing relocation plan", 0, 0, "streams", active: 0, peak: 0, force: true);
            return RelocationBatch(activePlan);
        }
        // Pack and defragment is a fixed placement in current physical order: every eligible
        // stream gets one contiguous goal at the lowest range that holds it.
        bool ordered = request.Operation is Operation.Alphabetical or Operation.Size or Operation.Created or Operation.Modified or Operation.Extension or Operation.DirectoryLocality or Operation.PackAndDefrag;
        bool reusableOrder = session != null;
        int[]? rememberedOrder = reusableOrder && session != null ? session.CandidateOrder(table, request.Operation) : null;
        using var orderOwner = rememberedOrder == null ? new PooledBuffer<int>(table.Count) : null;
        int[] order;
        int orderCount;
        if (rememberedOrder != null)
        {
            order = rememberedOrder;
            orderCount = rememberedOrder.Length;
            Report("Candidate order ready", orderCount, orderCount, "candidate entries", active: 0, peak: 0, force: true);
        }
        else
        {
            string indexPhase = request.Operation == Operation.MinimumWrite ? "Indexing defrag candidates" : "Indexing candidates";
            Report(indexPhase, 0, table.Count, "files", force: true);
            for (int index = 0; index < table.Count; index++)
            {
                if ((index & 4095) == 0) { Checkpoint(); Report(indexPhase, index, table.Count, "files"); }
                if (IsCandidate(index)) orderOwner!.Add(index);
            }
            Report(indexPhase, table.Count, table.Count, "files", force: true);
            orderCount = orderOwner!.Count;
            workers = WorkerPolicy.PlanningWorkers(request.Resources, orderCount);
            long sortWork = (long)orderCount * (workers > 1 ? 2 : 1);
            Report("Sorting candidates", 0, sortWork, "sort / merge entries", force: true);
            long[]? integerKeys = null;
            double[]? scoreKeys = null;
            string[]? textKeys = null;
            string[]? pathKeys = null;
            int[]? fileIndices = null;
            bool descendingInteger = false;
            try
            {
                fileIndices = ArrayPool<int>.Shared.Rent(Math.Max(1, orderCount));
                orderOwner.Span.CopyTo(fileIndices);
                for (int position = 0; position < orderCount; position++) orderOwner.Array[position] = position;
                if (request.Operation is Operation.Size or Operation.Created or Operation.Modified or Operation.PrepareShrink or Operation.PackAndDefrag)
                {
                    integerKeys = ArrayPool<long>.Shared.Rent(Math.Max(1, orderCount));
                    descendingInteger = request.Operation == Operation.PrepareShrink;
                    for (int position = 0; position < orderCount; position++)
                    {
                        int fileIdx = fileIndices[position];
                        ref readonly FileEntry file = ref table[fileIdx];
                        integerKeys[position] = request.Operation switch
                        {
                            Operation.Size => file.Size,
                            Operation.Created => table.GetCreatedUtcTicks(fileIdx),
                            Operation.Modified => table.GetModifiedUtcTicks(fileIdx),
                            Operation.PackAndDefrag => LowestLcn(table.GetExtents(fileIdx)),
                            _ => HighestLcn(table.GetExtents(fileIdx))
                        };
                    }
                }
                else if (request.Operation is Operation.Alphabetical or Operation.Extension or Operation.DirectoryLocality)
                {
                    pathKeys = ArrayPool<string>.Shared.Rent(Math.Max(1, orderCount));
                    if (request.Operation != Operation.Alphabetical) textKeys = ArrayPool<string>.Shared.Rent(Math.Max(1, orderCount));
                    else textKeys = pathKeys;
                    for (int position = 0; position < orderCount; position++)
                    {
                        string path = table.FormatPath(fileIndices[position]);
                        pathKeys[position] = path;
                        if (!ReferenceEquals(textKeys, pathKeys)) textKeys[position] = request.Operation == Operation.Extension
                            ? Path.GetExtension(path) : Path.GetDirectoryName(path) ?? "";
                    }
                }
                else
                {
                    scoreKeys = ArrayPool<double>.Shared.Rent(Math.Max(1, orderCount));
                    for (int position = 0; position < orderCount; position++) scoreKeys[position] = Score(in table[fileIndices[position]]);
                }

                Comparison<int> comparison;
                if (integerKeys != null)
                {
                    var keys = integerKeys;
                    var indices = fileIndices;
                    comparison = descendingInteger
                        ? (a, b) => { int c = keys[b].CompareTo(keys[a]); return c != 0 ? c : indices[a].CompareTo(indices[b]); }
                        : (a, b) => { int c = keys[a].CompareTo(keys[b]); return c != 0 ? c : indices[a].CompareTo(indices[b]); };
                }
                else if (scoreKeys != null)
                {
                    var keys = scoreKeys;
                    var indices = fileIndices;
                    comparison = (a, b) => { int c = keys[b].CompareTo(keys[a]); return c != 0 ? c : indices[a].CompareTo(indices[b]); };
                }
                else if (ReferenceEquals(textKeys, pathKeys))
                {
                    var keys = pathKeys!;
                    var indices = fileIndices;
                    comparison = (a, b) => { int c = StringComparer.OrdinalIgnoreCase.Compare(keys[a], keys[b]); return c != 0 ? c : indices[a].CompareTo(indices[b]); };
                }
                else
                {
                    var tKeys = textKeys!;
                    var pKeys = pathKeys!;
                    var indices = fileIndices;
                    comparison = (a, b) =>
                    {
                        int c = StringComparer.OrdinalIgnoreCase.Compare(tKeys[a], tKeys[b]);
                        if (c == 0) c = StringComparer.OrdinalIgnoreCase.Compare(pKeys[a], pKeys[b]);
                        return c != 0 ? c : indices[a].CompareTo(indices[b]);
                    };
                }
                ParallelOrder.Sort(orderOwner.Array, orderCount, workers, comparison,
                    (done, active, peak) => Report("Sorting candidates", done, sortWork, "sort / merge entries", active, peak), Checkpoint, cancellationToken);
                for (int position = 0; position < orderCount; position++) orderOwner.Array[position] = fileIndices[orderOwner.Array[position]];
            }
            finally
            {
                if (integerKeys != null) ArrayPool<long>.Shared.Return(integerKeys);
                if (scoreKeys != null) ArrayPool<double>.Shared.Return(scoreKeys);
                if (textKeys != null && !ReferenceEquals(textKeys, pathKeys)) ArrayPool<string>.Shared.Return(textKeys, clearArray: true);
                if (pathKeys != null) ArrayPool<string>.Shared.Return(pathKeys, clearArray: true);
                if (fileIndices != null) ArrayPool<int>.Shared.Return(fileIndices);
            }
            if (reusableOrder && session != null)
            {
                session.RememberCandidateOrder(table, request.Operation, orderOwner.Span);
                order = session.CandidateOrder(table, request.Operation)!;
            }
            else order = orderOwner.Array;
        }
        if (ordered)
        {
            Report("Calculating fixed placements", 0, orderCount, "files", force: true);
            var relocationPlan = new RelocationPlanningState(layout, order, orderCount, free, rules,
                session?.BlockedFiles, Checkpoint, previous: previousPlan, packing: request.Operation == Operation.PackAndDefrag);
            if (session != null) session.RelocationPlan = relocationPlan;
            return RelocationBatch(relocationPlan);
        }
        using var moves = new PooledBuffer<PlannedMove>(maximumMoves);
        long planned = 0;
        int blocked = 0, considered = 0;
        Span<long> anchorKeys = stackalloc long[16];
        Span<long> anchorCounts = stackalloc long[16];
        Dictionary<long, long>? overflowAnchors = null;
        Report(request.Operation == Operation.MinimumWrite && rememberedOrder != null ? "Continuing minimum-write plan" : "Reserving destinations",
            0, orderCount, "files", force: true);
        int startPosition = session?.CandidateCursor ?? 0;
        if (startPosition < 0 || startPosition >= orderCount) startPosition = 0;
        bool reachedLimit = false;
        for (int scanned = 0; scanned < orderCount; scanned++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((scanned & 1023) == 0) { Checkpoint(); Report("Reserving destinations", scanned, orderCount, "files"); }
            int position = startPosition + scanned;
            if (position >= orderCount) position -= orderCount;
            int index = order[position];
            ref readonly FileEntry file = ref table[index];
            ulong fileId = file.FileId;
            if (!rules.IsSelected(table, index)) continue;
            bool metadata = (file.Flags & StreamFlags.Metadata) != 0, directory = (file.Flags & StreamFlags.Directory) != 0;
            if (request.Operation == Operation.OptimizeMft ? (fileId & 0xFFFFFFFFFFFF) != 0 : metadata) continue;
            if (request.Operation == Operation.DirectoryIndexes ? !directory : directory && request.Operation != Operation.DirectoryLocality) continue;
            if (file.Size < request.MinimumFileBytes || (request.MaximumFileBytes > 0 && file.Size > request.MaximumFileBytes)) continue;
            if (request.Operation is Operation.MinimumWrite or Operation.FilesOnly && file.Extents.Count < request.MinimumFragments) continue;
            considered++;
            if (session?.IsFileInFlight(fileId) == true) continue;
            if (!file.Movable || rules.IsExcluded(table, index) || session?.BlockedFiles.Contains(fileId) == true) { blocked++; continue; }
            ReadOnlySpan<Extent> extents = table.GetExtents(index);
            if (extents.Length == 0) continue;
            bool pack = request.Operation == Operation.PrepareShrink;
            long total = 0;
            bool allocatedInBitmap = true;
            foreach (var e in extents)
            {
                if (e.IsSparse || e.Lcn < 0 || e.Length <= 0 || e.End > layout.TotalClusters ||
                    BitmapOperations.CountRange(layout.Bitmap, e.Lcn, e.Length) != e.Length)
                {
                    allocatedInBitmap = false;
                    break;
                }
                total = checked(total + e.Length);
            }
            if (!allocatedInBitmap) { blocked++; continue; }
            if (pack)
            {
                long boundary = request.ShrinkBoundaryBytes / layout.Volume.BytesPerCluster;
                void PlanExtent(Extent e)
                {
                    long offset = boundary < e.End ? Math.Max(0, boundary - e.Lcn) : e.Length;
                    while (offset < e.Length && remaining > 0 && moves.Count < maximumMoves)
                    {
                        long size = Math.Min(Math.Min(chunk, e.Length - offset), remaining);
                        long target = free.FindFirstFit(1, Math.Min(e.Lcn + offset, boundary));
                        if (target < 0) break;
                        size = Math.Min(size, Math.Min(free.AvailableFrom(target), Math.Min(e.Lcn + offset, boundary) - target));
                        if (size == 0) break;
                        Add(index, fileId, e.Vcn + offset, e.Lcn + offset, target, size);
                        offset += size;
                    }
                }
                if (extents.Length == 1) PlanExtent(extents[0]);
                else
                {
                    var physicalOrder = ArrayPool<Extent>.Shared.Rent(extents.Length);
                    try
                    {
                        extents.CopyTo(physicalOrder);
                        Array.Sort(physicalOrder, 0, extents.Length, DescendingPhysicalExtentComparer.Instance);
                        foreach (var extent in physicalOrder.AsSpan(0, extents.Length)) PlanExtent(extent);
                    }
                    finally { ArrayPool<Extent>.Shared.Return(physicalOrder); }
                }
            }
            else
            {
                if (extents.Length < 2) continue;
                long anchorTarget = -1, anchorClusters = 0;
                bool deferCurrentFile = false;
                if (extents.Length > 1)
                {
                    int anchorCount = 0;
                    bool overflowed = false;
                    foreach (var extent in extents)
                    {
                        long anchor = extent.Lcn - extent.Vcn;
                        if (anchor < 0) continue;
                        if (!overflowed)
                        {
                            int found = -1;
                            for (int a = 0; a < anchorCount; a++)
                                if (anchorKeys[a] == anchor) { found = a; break; }
                            if (found >= 0) anchorCounts[found] += extent.Length;
                            else if (anchorCount < 16) { anchorKeys[anchorCount] = anchor; anchorCounts[anchorCount] = extent.Length; anchorCount++; }
                            else
                            {
                                overflowAnchors ??= new Dictionary<long, long>(32);
                                overflowAnchors.Clear();
                                for (int a = 0; a < anchorCount; a++) overflowAnchors[anchorKeys[a]] = anchorCounts[a];
                                overflowAnchors[anchor] = overflowAnchors.GetValueOrDefault(anchor) + extent.Length;
                                overflowed = true;
                            }
                        }
                        else
                        {
                            overflowAnchors![anchor] = overflowAnchors.GetValueOrDefault(anchor) + extent.Length;
                        }
                    }
                    if (!overflowed)
                    {
                        // Sort descending by preserved clusters (tiny N <= 16, zero alloc).
                        for (int a = 1; a < anchorCount; a++)
                        {
                            long key = anchorKeys[a], cnt = anchorCounts[a];
                            int b = a - 1;
                            while (b >= 0 && anchorCounts[b] < cnt)
                            {
                                anchorKeys[b + 1] = anchorKeys[b];
                                anchorCounts[b + 1] = anchorCounts[b];
                                b--;
                            }
                            anchorKeys[b + 1] = key;
                            anchorCounts[b + 1] = cnt;
                        }
                        for (int a = 0; a < anchorCount; a++)
                        {
                            long anchor = anchorKeys[a], preserved = anchorCounts[a];
                            if (total - preserved > remaining) continue;
                            long required = 0; bool fits = true;
                            foreach (var extent in extents)
                            {
                                if (extent.Lcn == anchor + extent.Vcn) continue;
                                if (snapshotMaxFragmentClusters > 0 && extent.Length >= snapshotMaxFragmentClusters) { fits = false; break; }
                                if (!free.Contains(anchor + extent.Vcn, extent.Length)) { fits = false; break; }
                                required += (extent.Length - 1) / chunk + 1;
                            }
                            if (!fits) continue;
                            if (moves.Count > 0 && required > maximumMoves - moves.Count) { deferCurrentFile = true; break; }
                            anchorTarget = anchor; anchorClusters = preserved; break;
                        }
                    }
                    else
                    {
                        foreach (var (anchor, preserved) in overflowAnchors!.OrderByDescending(item => item.Value))
                        {
                            if (total - preserved > remaining) continue;
                            long required = 0; bool fits = true;
                            foreach (var extent in extents)
                            {
                                if (extent.Lcn == anchor + extent.Vcn) continue;
                                if (snapshotMaxFragmentClusters > 0 && extent.Length >= snapshotMaxFragmentClusters) { fits = false; break; }
                                if (!free.Contains(anchor + extent.Vcn, extent.Length)) { fits = false; break; }
                                required += (extent.Length - 1) / chunk + 1;
                            }
                            if (!fits) continue;
                            if (moves.Count > 0 && required > maximumMoves - moves.Count) { deferCurrentFile = true; break; }
                            anchorTarget = anchor; anchorClusters = preserved; break;
                        }
                    }
                }
                if (deferCurrentFile)
                {
                    if (session != null && orderCount > 0) session.CandidateCursor = position;
                    reachedLimit = true;
                    break;
                }
                if (anchorTarget >= 0 && anchorClusters > 0)
                {
                    foreach (var extent in extents)
                    {
                        long destination = anchorTarget + extent.Vcn;
                        if (extent.Lcn != destination) MoveExtent(extent, ref destination);
                    }
                }
                else if (total <= remaining)
                {
                    if (snapshotMaxFragmentClusters > 0 && HasExtentAtOrAbove(extents, snapshotMaxFragmentClusters))
                    {
                        blocked++;
                        continue;
                    }
                    long target = vssAlignment > 1 ? free.FindFirstFit(total, alignment: vssAlignment) : free.FindFirstFit(total);
                    if (target < 0 && vssAlignment > 1) target = free.FindFirstFit(total);
                    long requiredMoves = 0;
                    foreach (var extent in extents) requiredMoves += (extent.Length - 1) / chunk + 1;
                    if (target < 0) { blocked++; continue; }
                    if (moves.Count > 0 && requiredMoves > maximumMoves - moves.Count)
                    {
                        if (session != null && orderCount > 0) session.CandidateCursor = position;
                        reachedLimit = true;
                        break;
                    }
                    foreach (var extent in extents) MoveExtent(extent, ref target);
                }
                else blocked++;

                void MoveExtent(Extent e, ref long destination)
                {
                    for (long offset = 0; offset < e.Length;)
                    {
                        long size = Math.Min(chunk, e.Length - offset);
                        Add(index, fileId, e.Vcn + offset, e.Lcn + offset, destination, size);
                        offset += size; destination += size;
                    }
                }
            }
            if (moves.Count >= maximumMoves || remaining <= 0)
            {
                if (session != null && orderCount > 0) session.CandidateCursor = (position + 1) % orderCount;
                reachedLimit = true;
                break;
            }
        }
        if (!reachedLimit && session != null) session.CandidateCursor = 0;
        bool fragmentedTarget = false;
        bool canRelocateBlockers = request.Operation is Operation.MinimumWrite or Operation.FilesOnly or Operation.OptimizeMft or Operation.DirectoryIndexes;
        if (canRelocateBlockers && moves.Count == 0 && remaining > 0 && session?.HasInFlightMoves != true)
            for (int position = 0; position < orderCount; position++)
            {
                if ((position & 1023) == 0) Checkpoint();
                int fileIndex = order[position];
                ref readonly FileEntry file = ref table[fileIndex];
                if (file.Fragmented && file.Movable && !rules.IsExcluded(table, fileIndex) && session?.BlockedFiles.Contains(file.FileId) != true &&
                    CanDefragmentUnderSnapshotCap(table.GetExtents(fileIndex), snapshotMaxFragmentClusters))
                { fragmentedTarget = true; break; }
            }
        if (fragmentedTarget)
        {
            // A lack of whole-file free ranges does not make a fragmented stream
            // immovable. Preserve its largest feasible anchor and clear blockers.
            var relocation = new RelocationPlanningState(layout, order, orderCount, free, rules,
                session?.BlockedFiles, Checkpoint, request, previousPlan,
                snapshotMaxFragmentClusters: snapshotMaxFragmentClusters, vssAlignment: vssAlignment);
            if (session != null) session.RelocationPlan = relocation;
            return RelocationBatch(relocation);
        }
        progress?.Invoke(new("Plan ready", considered, orderCount, "considered files", workers, 0, peakWorkers,
            ElapsedMilliseconds: watch.ElapsedMilliseconds, Acceleration: WorkerPolicy.BitmapAcceleration + "; scalar sort / placement",
            Detail: $"{moves.Count:N0} moves, {planned:N0} clusters, {blocked:N0} constrained files. Up to {maximumMoves:N0} moves feed a continuously replenished execution queue."));
        return new(moves.ToArray(), planned, considered, blocked,
            "Bounded free-destination plan. Existing anchors are preserved where possible; excluded objects are never moved. Constraints may prevent full packing or ordering.");

        MovePlan RelocationBatch(RelocationPlanningState relocation)
        {
            var batch = relocation.NextBatch(remaining, chunk, maximumMoves);
            if (session != null) foreach (var move in batch.Moves) session.MovePlanned(move);
            progress?.Invoke(new("Plan ready", batch.FilesConsidered, batch.FilesConsidered, "considered files", 1, 0, peakWorkers,
                ElapsedMilliseconds: watch.ElapsedMilliseconds,
                Detail: $"{batch.Moves.Length:N0} moves, {batch.ClustersToMove:N0} clusters, {batch.FilesBlocked:N0} constrained files. Fixed targets persist across execution windows; verified source space unlocks dependent moves."));
            return batch;
        }

        void Add(int index, ulong id, long vcn, long source, long destination, long count)
        {
            if (!free.Reserve(destination, count)) throw new InvalidOperationException("Planner attempted an overlapping destination.");
            var move = new PlannedMove(id, index, vcn, source, destination, count);
            moves.Add(move);
            session?.MovePlanned(move);
            planned += count; remaining -= count;
            // Source space is deliberately not recycled until verified: failed moves cannot invalidate downstream destinations.
        }

        bool IsCandidate(int fileIndex)
        {
            if (!rules.IsSelected(table, fileIndex)) return false;
            ref readonly FileEntry file = ref table[fileIndex];
            bool metadata = (file.Flags & StreamFlags.Metadata) != 0, directory = (file.Flags & StreamFlags.Directory) != 0;
            if (request.Operation == Operation.OptimizeMft ? (file.FileId & 0xFFFFFFFFFFFF) != 0 : metadata) return false;
            if (request.Operation == Operation.DirectoryIndexes ? !directory : directory && request.Operation != Operation.DirectoryLocality) return false;
            if (file.Size < request.MinimumFileBytes || request.MaximumFileBytes > 0 && file.Size > request.MaximumFileBytes) return false;
            return request.Operation is not (Operation.MinimumWrite or Operation.FilesOnly) || file.Extents.Count >= request.MinimumFragments;
        }
    }
    private static long LowestLcn(ReadOnlySpan<Extent> extents)
    {
        long lowest = long.MaxValue;
        foreach (var extent in extents)
            if (!extent.IsSparse) lowest = Math.Min(lowest, extent.Lcn);
        return lowest;
    }
    private static long HighestLcn(ReadOnlySpan<Extent> extents)
    {
        long highest = 0;
        foreach (var extent in extents)
            if (!extent.IsSparse) highest = Math.Max(highest, extent.End);
        return highest;
    }
    private static double Score(in FileEntry f) => (f.Extents.Count - 1d) / Math.Max(1, f.Size);

    internal static bool HasExtentAtOrAbove(ReadOnlySpan<Extent> extents, long maxFragmentClusters)
    {
        if (maxFragmentClusters <= 0) return false;
        foreach (var extent in extents)
            if (!extent.IsSparse && extent.Length >= maxFragmentClusters) return true;
        return false;
    }

    internal static bool CanDefragmentUnderSnapshotCap(ReadOnlySpan<Extent> extents, long maxFragmentClusters)
    {
        if (maxFragmentClusters <= 0) return true;
        long? requiredAnchor = null;
        foreach (var extent in extents)
        {
            if (extent.IsSparse || extent.Length < maxFragmentClusters) continue;
            long anchor = extent.Lcn - extent.Vcn;
            if (anchor < 0) return false;
            if (requiredAnchor == null) requiredAnchor = anchor;
            else if (requiredAnchor.Value != anchor) return false;
        }
        return true;
    }

    private sealed class DescendingPhysicalExtentComparer : IComparer<Extent>
    {
        public static DescendingPhysicalExtentComparer Instance { get; } = new();
        public int Compare(Extent x, Extent y)
        {
            int comparison = y.Lcn.CompareTo(x.Lcn);
            return comparison != 0 ? comparison : y.Vcn.CompareTo(x.Vcn);
        }
    }
}

internal sealed class PooledBuffer<T>(int capacity) : IDisposable
{
    private T[] _data = ArrayPool<T>.Shared.Rent(Math.Max(1, capacity));
    public int Count { get; private set; }
    public T[] Array => _data;
    public Span<T> Span => _data.AsSpan(0, Count);
    public void Add(T value)
    {
        if (Count == _data.Length)
        {
            var larger = ArrayPool<T>.Shared.Rent(checked(_data.Length * 2));
            _data.AsSpan(0, Count).CopyTo(larger);
            ArrayPool<T>.Shared.Return(_data, System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            _data = larger;
        }
        _data[Count++] = value;
    }
    public T[] ToArray() => Span.ToArray();
    public void Dispose() { ArrayPool<T>.Shared.Return(_data, System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<T>()); _data = []; Count = 0; }
}
