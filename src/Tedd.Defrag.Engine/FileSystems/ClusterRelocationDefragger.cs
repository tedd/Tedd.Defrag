using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Tedd.Defrag.Core;
using Tedd.Defrag.Core.FileSystems;
using Tedd.Defrag.Planning;
using Tedd.Defrag.Visualization;

namespace Tedd.Defrag.Engine.FileSystems;

public abstract class ClusterRelocationDefragger : IFileSystemDefragger
{
    public abstract bool Supports(FileSystemSupport fileSystem, Operation operation);

    public DefragResult Defragment(DefragContext context, CancellationToken token)
    {
        var request = context.Request;
        var volume = context.Volume;
        var rules = context.Rules;
        var layout = context.Layout;
        bool verifyMoves = request.Resources.VerifyMoves || volume.FileSystem.RequiresMoveVerification;

        context.SetEstimatedMoveBytes(JobProgressEstimate.MoveBytes(layout, request, rules, context.Checkpoint));
        context.SetTotalProgress(0);

        bool ordered = request.Operation is Operation.Alphabetical or Operation.Size or Operation.Created or Operation.Modified or Operation.Extension or Operation.DirectoryLocality or Operation.PackAndDefrag;
        long moved = 0;
        int plannedMoves = 0, attemptedMoves = 0, verifiedMoves = 0, failedMoves = 0;
        int filesConsidered = 0, filesBlocked = 0;
        bool noMovesPlanned = false;
        var executionWatch = new Stopwatch();
        var moveActivity = new WorkerActivity();

        using var session = new PlanningSession();
        var planner = new LayoutPlanner();
        while (request.MaxMoveBytes == 0 || moved < request.MaxMoveBytes)
        {
            context.Checkpoint();
            bool continuingPlan = session.HasActivePlan(request.Operation);
            if (!continuingPlan)
                context.ReportState(JobState.Planning, 0, "Calculating eligible placements", forcePublish: true);

            var plan = planner.Plan(layout, request with { MaxMoveBytes = request.MaxMoveBytes == 0 ? 0 : request.MaxMoveBytes - moved }, token, session,
                p =>
                {
                    context.SetPlanningWork(p);
                    if (!continuingPlan)
                        context.ReportProgress(p.Total > 0 ? (double)p.Completed / p.Total : 0, p.Phase);
                }, context.Checkpoint);

            long batchPlannedBytes = plan.ClustersToMove * layout.Volume.BytesPerCluster;
            filesConsidered = Math.Max(filesConsidered, plan.FilesConsidered);
            filesBlocked = plan.FilesBlocked;
            if (plan.Moves.Length == 0)
            {
                context.RecordPlanBatch(0, 0, filesConsidered, filesBlocked);
                noMovesPlanned = plannedMoves == 0;
                break;
            }
            plannedMoves += plan.Moves.Length;
            context.RecordPlanBatch(batchPlannedBytes, plan.Moves.Length, filesConsidered, filesBlocked);

            if (request.Preview)
            {
                foreach (var move in plan.Moves)
                    MapAggregator.Activity(context.Map, layout.TotalClusters, move.DestinationLcn, move.Clusters, false);
                return new DefragResult(JobState.Completed,
                    $"Preview of first batch: {plan.Moves.Length:N0} moves · {Format.Bytes(batchPlannedBytes)} · {plan.FilesBlocked:N0} constrained files. Execution continues through further batches. No writes performed. " + context.ScopeSummary,
                    1);
            }

            int failuresBeforeBatch = failedMoves;
            bool allocationUncertain = false;
            // Metadata moves remain serial. User queue depth applies to independent ordinary files.
            int depth = request.Operation is Operation.OptimizeMft or Operation.DirectoryIndexes or Operation.DirectoryLocality
                ? 1 : request.Resources.MoveQueueDepth;
            if (!executionWatch.IsRunning) { executionWatch.Start(); context.ResetPacing(); }
            var batchWatch = Stopwatch.StartNew();
            long bytesBeforeBatch = moved;
            context.SetExecutionWork(new("Starting batch", 0, plan.Moves.Length, "batch moves", depth));
            context.ReportState(JobState.Running, 0, forcePublish: true);

            MoveScheduler.Run(plan.Moves, depth, move =>
            {
                context.Checkpoint();
                ref readonly FileEntry file = ref layout.Table[move.FileIndex];
                if (session.BlockedFiles.Contains(file.FileId)) return false;
                context.Pace(move.Clusters * layout.Volume.BytesPerCluster);
                context.Checkpoint();
                MapAggregator.Activity(context.Map, layout.TotalClusters, move.SourceLcn, move.Clusters, false);
                context.ReportProgress(message: layout.Table.FormatPath(move.FileIndex));
                context.Journal("intent", move);
                attemptedMoves++;
                context.RecordMoveAttempt();
                return true;
            }, move =>
            {
                moveActivity.Enter();
                try { volume.ExecuteMove(layout.Table.MaterializeFileLayout(move.FileIndex), move, rules, verifyMoves); }
                finally { moveActivity.Exit(); }
            }, (move, error) =>
            {
                ref readonly FileEntry file = ref layout.Table[move.FileIndex];
                try
                {
                    if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
                    // With immediate verification disabled, the final mandatory scan reconciles this optimistic model.
                    LayoutMutation.Apply(layout, move);
                }
                catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
                {
                    bool notSubmitted = e is MovePreconditionException;
                    if (notSubmitted) session.MoveRejected(move); else allocationUncertain = true;
                    failedMoves++;
                    context.RecordMoveFailed();
                    session.BlockFile(file.FileId);
                    layout.Table.SetFlags(move.FileIndex, file.Flags | StreamFlags.Excluded);
                    context.Journal(notSubmitted ? "preflight-rejected" : "reconcile-required", move, e.Message);
                    context.AddWarning($"{layout.Table.FormatPath(move.FileIndex)}: {e.Message}", 50);
                    return;
                }
                session.MoveVerified(move);
                context.MarkLayoutIndexDirty();
                long moveBytes = move.Clusters * layout.Volume.BytesPerCluster;
                moved += moveBytes;
                if (verifyMoves) verifiedMoves++;
                context.RecordMoveCompleted(moveBytes, verifyMoves);
                // Publication failures must stop dispatch, not count a verified native move as failed too.
                context.Journal(verifyMoves ? "verified" : "awaiting-final-scan", move);
                context.RebuildMap(onlyIfDue: true);
                MapAggregator.Activity(context.Map, layout.TotalClusters, move.DestinationLcn, move.Clusters, true);
                context.Publish();
            }, context.Checkpoint, (completed, pending, peak) =>
            {
                context.SetExecutionWork(new(verifyMoves ? "Relocating and verifying" : "Relocating; final scan pending", completed, plan.Moves.Length, "batch moves", depth,
                    moveActivity.Active, moveActivity.Peak, moveActivity.Active, moveActivity.Peak, moved - bytesBeforeBatch, batchWatch.ElapsedMilliseconds,
                    verifyMoves ? $"{volume.Info.FileSystem} filesystem I/O; scalar validation" : $"{volume.Info.FileSystem} filesystem I/O; final full scan will reconcile allocation",
                    verifyMoves
                        ? $"{pending:N0} submitted requests pending (peak {peak:N0}); {verifiedMoves:N0} verified, {failedMoves:N0} not moved. Per-file sequences stay serial; metadata queue depth is 1. Device scheduling remains under Windows control."
                        : $"{pending:N0} submitted requests pending (peak {peak:N0}); {attemptedMoves - failedMoves:N0} completed, {failedMoves:N0} not moved. Per-file sequences stay serial; metadata queue depth is 1. Device scheduling remains under Windows control."));
                context.ReportProgress((double)completed / plan.Moves.Length, forcePublish: completed == plan.Moves.Length);
            });

            if (failedMoves > failuresBeforeBatch && allocationUncertain)
            {
                // An indeterminate request may have changed allocation before
                // verification failed. Refresh before rebuilding speculative state.
                var refreshWork = new WorkProgress("Refreshing allocation", 0, 0, "clusters", ActiveWorkers: 1, PeakWorkers: 1, Detail: "Indeterminate bitmap refresh before the physical plan can be rebuilt.");
                context.SetScanWork(refreshWork);
                context.ReportState(JobState.Scanning, 0, $"Refreshing allocation: {failedMoves - failuresBeforeBatch:N0} moves could not be confirmed; continuing with other files", forcePublish: true);
                layout = context.RefreshBitmap(token);
                context.SetScanWork(refreshWork with { Phase = "Allocation refreshed", ActiveWorkers = 0, InFlightIo = 0 });
                // An ambiguous move invalidates speculative physical cursors.
                // Rebuild them from the verified bitmap before continuing.
                session.InvalidateAllocationPlan(request.Operation);
            }
            else if (failedMoves > failuresBeforeBatch)
            {
                // Reconstruct reservations for every skipped move while retaining final targets.
                session.InvalidateAllocationPlan(request.Operation);
            }
        }

        context.SetTotalProgress(.99);
        context.SetScanWork(null);
        context.ReportState(JobState.Scanning, 0, "Reconciling actual allocation after execution", forcePublish: true);
        var placementGoals = session.CapturePlacementGoals();
        Dictionary<(string Path, string StreamName), ClusterRange>? pathPlacementGoals = null;
        if (placementGoals != null && volume.FileSystem.UsesDirectoryScan)
        {
            pathPlacementGoals = new Dictionary<(string Path, string StreamName), ClusterRange>(placementGoals.Count);
            var preTable = layout.Table;
            for (int i = 0; i < preTable.Count; i++)
            {
                string stream = preTable.FormatStreamName(i);
                if (placementGoals.TryGetValue((preTable[i].FileId, stream), out var goal))
                    pathPlacementGoals[(preTable.FormatPath(i).ToUpperInvariant(), stream)] = goal;
            }
        }
        session.ResetPhysicalPlan();
        layout = context.Rescan(token);

        var postTable = layout.Table;
        bool remainingFragmentation = false;
        if (request.Operation is not (Operation.Pack or Operation.PrepareShrink))
        {
            for (int i = 0; i < postTable.Count; i++)
            {
                ref readonly FileEntry f = ref postTable[i];
                if (f.Fragmented && f.Movable && rules.IsSelected(postTable, i) && !rules.IsExcluded(postTable, i)
                    && f.Size >= request.MinimumFileBytes && (request.MaximumFileBytes == 0 || f.Size <= request.MaximumFileBytes)
                    && (request.Operation == Operation.OptimizeMft ? (f.FileId & 0xFFFFFFFFFFFF) == 0 : (f.Flags & StreamFlags.Metadata) == 0)
                    && (request.Operation == Operation.DirectoryIndexes ? (f.Flags & StreamFlags.Directory) != 0 : (f.Flags & StreamFlags.Directory) == 0 || request.Operation == Operation.DirectoryLocality)
                    && (request.Operation is not (Operation.MinimumWrite or Operation.FilesOnly) || f.Extents.Count >= request.MinimumFragments))
                {
                    remainingFragmentation = true;
                    break;
                }
            }
        }
        bool budgetReached = request.MaxMoveBytes > 0 && request.MaxMoveBytes - moved < layout.Volume.BytesPerCluster;
        int unmetPlacements;
        if (pathPlacementGoals != null)
        {
            for (int i = 0; i < postTable.Count; i++)
            {
                var key = (postTable.FormatPath(i).ToUpperInvariant(), postTable.FormatStreamName(i));
                if (!pathPlacementGoals.TryGetValue(key, out var goal)) continue;
                ReadOnlySpan<Extent> extents = postTable.GetExtents(i);
                if (extents.Length == 1 && extents[0] == new Extent(0, goal.Start, goal.Length))
                    pathPlacementGoals.Remove(key);
            }
            unmetPlacements = pathPlacementGoals.Count;
        }
        else if (placementGoals != null)
        {
            for (int i = 0; i < postTable.Count; i++)
            {
                string stream = postTable.FormatStreamName(i);
                if (!placementGoals.TryGetValue((postTable[i].FileId, stream), out var goal)) continue;
                ReadOnlySpan<Extent> extents = postTable.GetExtents(i);
                if (extents.Length == 1 && extents[0] == new Extent(0, goal.Start, goal.Length))
                    placementGoals.Remove((postTable[i].FileId, stream));
            }
            unmetPlacements = placementGoals.Count;
        }
        else
        {
            unmetPlacements = 0;
        }

        var state = context.HasPriorFailures || failedMoves > 0 || filesBlocked > 0 || !layout.Complete || budgetReached || unmetPlacements > 0 || remainingFragmentation ? JobState.Partial : JobState.Completed;
        string message = (noMovesPlanned
            ? filesConsidered == 0
                ? "No allocated streams matched the selected scope and limits."
                : filesBlocked > 0
                ? $"No relocations were possible: {filesBlocked:N0} of {filesConsidered:N0} considered files were constrained or ineligible."
                : unmetPlacements > 0
                ? $"No moves completed; {unmetPlacements:N0} planned placements remain unsatisfied."
                : ordered
                ? $"Requested layout already satisfied within the selected scope. Streams considered: {filesConsidered:N0}."
                : $"No eligible extents required relocation among {filesConsidered:N0} considered files."
            : (verifyMoves
                ? $"{Format.Bytes(moved)} relocated and verified in {verifiedMoves:N0} moves. "
                : $"{Format.Bytes(moved)} relocated in {attemptedMoves - failedMoves:N0} moves; the final scan reconciled the resulting layout. ")
                + (failedMoves > 0 ? $"Unable to move {session.BlockedFiles.Count:N0} files ({failedMoves:N0} moves); their data is unaffected and other eligible files were processed. " : "")
                + (unmetPlacements > 0 ? $"{unmetPlacements:N0} planned {(unmetPlacements == 1 ? "placement was" : "placements were")} not confirmed by the final scan. " : "")
                + (state == JobState.Partial ? "Budget, eligibility, scan, or placement constraints leave a partial result." : "Eligible optimization complete."))
                + (noMovesPlanned && !layout.Complete ? " File coverage is partial." : "") + " " + context.ScopeSummary;
        return new DefragResult(state, message, 1, 1);
    }
}
