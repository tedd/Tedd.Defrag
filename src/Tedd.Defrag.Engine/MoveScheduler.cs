using Tedd.Defrag.Core;

namespace Tedd.Defrag.Engine;

/// <summary>One outstanding move per file identity, including all its streams.
/// Only the coordinator touches journals, layouts, control state and progress.</summary>
internal static class MoveScheduler
{
    public static void Run(PlannedMove[] moves, int depth, Func<PlannedMove, bool> prepare,
        Action<PlannedMove> execute, Action<PlannedMove, Exception?> complete,
        Action checkpoint, Action<int, int, int> report, Action<PlannedMove>? skip = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        if (depth == 1)
        {
            // Preserve exact plan order and avoid task/queue overhead for serial policies.
            int done = 0, serialPeak = 0;
            try
            {
                foreach (var move in moves)
                {
                    checkpoint();
                    if (prepare(move))
                    {
                        serialPeak = 1; report(done, 1, serialPeak);
                        Exception? error = null;
                        try { execute(move); } catch (Exception e) { error = e; }
                        complete(move, error);
                    }
                    // A refused move must release its reservations, as in the streaming path.
                    else skip?.Invoke(move);
                    report(++done, 0, serialPeak);
                }
            }
            finally { report(done, 0, serialPeak); }
            return;
        }
        bool supplied = false;
        RunStreaming(moves, _ =>
        {
            if (supplied) return [];
            supplied = true;
            return [];
        }, depth, prepare, execute, complete, skip, shouldStopRefill: null, checkpoint,
            (completed, pending, peak, _) => report(completed, pending, peak));
    }

    /// <summary>
    /// Continuously replenishes independent per-file lanes while moves are in flight,
    /// overlapping incremental planning with kernel I/O and eliminating batch-drain tails.
    /// </summary>
    public static void RunStreaming(PlannedMove[] initialMoves, Func<int, PlannedMove[]> refill, int depth,
        Func<PlannedMove, bool> prepare, Action<PlannedMove> execute, Action<PlannedMove, Exception?> complete,
        Action<PlannedMove>? skip, Func<bool>? shouldStopRefill, Action checkpoint, Action<int, int, int, int> report)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        var lanes = new Dictionary<ulong, Queue<PlannedMove>>(Math.Max(depth * 4, 64));
        var activeFiles = new HashSet<ulong>(depth);
        var readyLanes = new Queue<ulong>(Math.Max(depth * 4, 64));
        var active = new List<(ulong FileId, PlannedMove Move, Task<Exception?> Task)>(depth);
        var waitScratch = new Task[depth];
        int lowWater = Math.Max(depth * 2, 16);
        int refillBatch = Math.Clamp(depth * 16, 64, 512);
        int maxQueuedMoves = Math.Max(refillBatch * 2, depth * 32);
        int finished = 0, peak = 0, totalEnqueued = 0, queuedMoves = 0;
        bool exhaustedSinceLastCompletion = false;

        EnqueueMoves(initialMoves);

        try
        {
            while (true)
            {
                checkpoint();
                bool stopRefill = shouldStopRefill?.Invoke() == true;
                if (!stopRefill && !exhaustedSinceLastCompletion && readyLanes.Count < lowWater && queuedMoves < maxQueuedMoves)
                {
                    var more = refill(refillBatch);
                    if (more.Length > 0) EnqueueMoves(more);
                    else exhaustedSinceLastCompletion = true;
                }
                while (!stopRefill && active.Count < depth && readyLanes.TryDequeue(out ulong fileId))
                {
                    Start(fileId);
                    stopRefill = shouldStopRefill?.Invoke() == true;
                }
                report(finished, active.Count, peak, totalEnqueued);
                if (active.Count == 0)
                {
                    if (stopRefill || readyLanes.Count == 0)
                    {
                        if (!stopRefill && !exhaustedSinceLastCompletion) continue;
                        break;
                    }
                    continue;
                }
                int index = FindCompleted();
                if (index < 0)
                {
                    WaitAnyActive(100);
                    continue;
                }
                var completedEntry = active[index];
                active.RemoveAt(index);
                activeFiles.Remove(completedEntry.FileId);
                complete(completedEntry.Move, completedEntry.Task.GetAwaiter().GetResult());
                finished++;
                exhaustedSinceLastCompletion = false;
                // Keep each file sequence in its lane for locality, until completed or blocked.
                checkpoint();
                if (shouldStopRefill?.Invoke() != true && lanes.TryGetValue(completedEntry.FileId, out var lane) && lane.Count > 0)
                    Start(completedEntry.FileId);
                else if (!lanes.TryGetValue(completedEntry.FileId, out var remainingLane) || remainingLane.Count == 0)
                    lanes.Remove(completedEntry.FileId);
            }
        }
        finally
        {
            // Cancellation, pause-boundary failure or journaling failure must not orphan native requests.
            // Apply every completed result before the volume can close or a terminal report is saved.
            Exception? drainError = null;
            foreach (var pending in active)
            {
                var error = pending.Task.GetAwaiter().GetResult();
                activeFiles.Remove(pending.FileId);
                try { complete(pending.Move, error); }
                catch (Exception e) { drainError ??= e; }
                finished++;
            }
            active.Clear();
            // Release any queued moves that were never started (e.g. stopped early for replanning or cancellation).
            if (skip != null)
            {
                foreach (var lane in lanes.Values)
                {
                    while (lane.TryDequeue(out var unstarted))
                    {
                        queuedMoves--;
                        try { skip(unstarted); }
                        catch (Exception e) { drainError ??= e; }
                    }
                }
            }
            lanes.Clear();
            readyLanes.Clear();
            report(finished, 0, peak, totalEnqueued);
            if (drainError != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(drainError).Throw();
        }

        void EnqueueMoves(PlannedMove[] batch)
        {
            for (int i = 0; i < batch.Length; i++)
            {
                var move = batch[i];
                totalEnqueued++;
                queuedMoves++;
                if (!lanes.TryGetValue(move.FileId, out var lane))
                {
                    lane = new Queue<PlannedMove>(4);
                    lanes.Add(move.FileId, lane);
                    lane.Enqueue(move);
                    if (!activeFiles.Contains(move.FileId))
                        readyLanes.Enqueue(move.FileId);
                }
                else
                {
                    bool wasEmpty = lane.Count == 0;
                    lane.Enqueue(move);
                    if (wasEmpty && !activeFiles.Contains(move.FileId))
                        readyLanes.Enqueue(move.FileId);
                }
            }
        }

        void Start(ulong fileId)
        {
            if (!lanes.TryGetValue(fileId, out var lane) || !lane.TryDequeue(out var move))
            {
                lanes.Remove(fileId);
                return;
            }
            queuedMoves--;
            checkpoint();
            if (!prepare(move))
            {
                skip?.Invoke(move);
                finished++;
                while (lane.TryDequeue(out var skipped))
                {
                    queuedMoves--;
                    skip?.Invoke(skipped);
                    finished++;
                }
                lanes.Remove(fileId);
                exhaustedSinceLastCompletion = false;
                return;
            }
            activeFiles.Add(fileId);
            var task = Task.Run<Exception?>(() =>
            {
                try { execute(move); return null; }
                catch (Exception e) { return e; }
            });
            active.Add((fileId, move, task));
            peak = Math.Max(peak, active.Count);
        }

        int FindCompleted()
        {
            for (int i = 0; i < active.Count; i++)
                if (active[i].Task.IsCompleted) return i;
            return -1;
        }

        void WaitAnyActive(int millisecondsTimeout)
        {
            int count = active.Count;
            Task[] tasks = count == waitScratch.Length ? waitScratch : new Task[count];
            for (int i = 0; i < count; i++) tasks[i] = active[i].Task;
            Task.WaitAny(tasks, millisecondsTimeout);
            if (ReferenceEquals(tasks, waitScratch)) Array.Clear(waitScratch, 0, count);
        }
    }
}
