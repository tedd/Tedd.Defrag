using Tedd.Defrag.Core;
using Tedd.Defrag.Core.FileSystems;

namespace Tedd.Defrag.Engine;

public interface IFileSystemDefragger
{
    bool Supports(FileSystemSupport fileSystem, Operation operation);
    DefragResult Defragment(DefragContext context, CancellationToken token);
}

public sealed record DefragResult(JobState State, string Message, double Progress, double? TotalProgress = null);

public sealed class DefragContext
{
    private readonly Func<VolumeLayout> _getLayout;
    private readonly Action _checkpoint;
    private readonly Action _resetPacing;
    private readonly Action<long> _pace;
    private readonly Action<string, PlannedMove, string?> _journal;
    private readonly Action<string, int> _addWarning;
    private readonly Action<IEnumerable<string>> _addWarnings;
    private readonly Action<JobState, double, string?, bool> _reportState;
    private readonly Action<double?, string?, bool> _reportProgress;
    private readonly Action<double?> _setTotalProgress;
    private readonly Action<long> _setEstimatedMoveBytes;
    private readonly Action<WorkProgress?> _setPlanningWork;
    private readonly Action<WorkProgress?> _setExecutionWork;
    private readonly Action<WorkProgress?> _setScanWork;
    private readonly Action<long, int, int, int> _recordPlanBatch;
    private readonly Action _recordMoveAttempt;
    private readonly Action<long, bool> _recordMoveCompleted;
    private readonly Action _recordMoveFailed;
    private readonly Action _markLayoutIndexDirty;
    private readonly Action _saveLayoutIndex;
    private readonly Action<bool> _rebuildMap;
    private readonly Action<bool> _publish;
    private readonly Func<CancellationToken, VolumeLayout> _refreshBitmap;
    private readonly Func<CancellationToken, VolumeLayout> _rescan;

    internal DefragContext(
        IJobVolume volume,
        JobRequest request,
        PathRules rules,
        Func<VolumeLayout> getLayout,
        MapCell[] map,
        string scopeSummary,
        bool hasPriorFailures,
        Action checkpoint,
        Action resetPacing,
        Action<long> pace,
        Action<string, PlannedMove, string?> journal,
        Action<string, int> addWarning,
        Action<IEnumerable<string>> addWarnings,
        Action<JobState, double, string?, bool> reportState,
        Action<double?, string?, bool> reportProgress,
        Action<double?> setTotalProgress,
        Action<long> setEstimatedMoveBytes,
        Action<WorkProgress?> setPlanningWork,
        Action<WorkProgress?> setExecutionWork,
        Action<WorkProgress?> setScanWork,
        Action<long, int, int, int> recordPlanBatch,
        Action recordMoveAttempt,
        Action<long, bool> recordMoveCompleted,
        Action recordMoveFailed,
        Action markLayoutIndexDirty,
        Action saveLayoutIndex,
        Action<bool> rebuildMap,
        Action<bool> publish,
        Func<CancellationToken, VolumeLayout> refreshBitmap,
        Func<CancellationToken, VolumeLayout> rescan)
    {
        Volume = volume;
        Request = request;
        Rules = rules;
        _getLayout = getLayout;
        Map = map;
        ScopeSummary = scopeSummary;
        HasPriorFailures = hasPriorFailures;
        _checkpoint = checkpoint;
        _resetPacing = resetPacing;
        _pace = pace;
        _journal = journal;
        _addWarning = addWarning;
        _addWarnings = addWarnings;
        _reportState = reportState;
        _reportProgress = reportProgress;
        _setTotalProgress = setTotalProgress;
        _setEstimatedMoveBytes = setEstimatedMoveBytes;
        _setPlanningWork = setPlanningWork;
        _setExecutionWork = setExecutionWork;
        _setScanWork = setScanWork;
        _recordPlanBatch = recordPlanBatch;
        _recordMoveAttempt = recordMoveAttempt;
        _recordMoveCompleted = recordMoveCompleted;
        _recordMoveFailed = recordMoveFailed;
        _markLayoutIndexDirty = markLayoutIndexDirty;
        _saveLayoutIndex = saveLayoutIndex;
        _rebuildMap = rebuildMap;
        _publish = publish;
        _refreshBitmap = refreshBitmap;
        _rescan = rescan;
    }

    public IJobVolume Volume { get; }
    public JobRequest Request { get; }
    public PathRules Rules { get; }
    public VolumeLayout Layout => _getLayout();
    public MapCell[] Map { get; }
    public string ScopeSummary { get; }
    public bool HasPriorFailures { get; }

    public void Checkpoint() => _checkpoint();
    public void ResetPacing() => _resetPacing();
    public void Pace(long bytes) => _pace(bytes);
    public void Journal(string phase, PlannedMove move, string? detail = null) => _journal(phase, move, detail);
    public void AddWarning(string warning, int maxWarnings = 50) => _addWarning(warning, maxWarnings);
    public void AddWarnings(IEnumerable<string> warnings) => _addWarnings(warnings);
    public void ReportState(JobState state, double progress, string? message = null, bool forcePublish = false) => _reportState(state, progress, message, forcePublish);
    public void ReportProgress(double? progress = null, string? message = null, bool forcePublish = false) => _reportProgress(progress, message, forcePublish);
    public void SetTotalProgress(double? totalProgress) => _setTotalProgress(totalProgress);
    public void SetEstimatedMoveBytes(long bytes) => _setEstimatedMoveBytes(bytes);
    public void SetPlanningWork(WorkProgress? work) => _setPlanningWork(work);
    public void SetExecutionWork(WorkProgress? work) => _setExecutionWork(work);
    public void SetScanWork(WorkProgress? work) => _setScanWork(work);
    public void RecordPlanBatch(long batchPlannedBytes, int batchPlannedMoves, int filesConsidered, int filesBlocked)
        => _recordPlanBatch(batchPlannedBytes, batchPlannedMoves, filesConsidered, filesBlocked);
    public void RecordMoveAttempt() => _recordMoveAttempt();
    public void RecordMoveCompleted(long bytesMoved, bool verified) => _recordMoveCompleted(bytesMoved, verified);
    public void RecordMoveFailed() => _recordMoveFailed();
    public void MarkLayoutIndexDirty() => _markLayoutIndexDirty();
    public void SaveLayoutIndex() => _saveLayoutIndex();
    public void RebuildMap(bool onlyIfDue = false) => _rebuildMap(onlyIfDue);
    public void Publish(bool force = false) => _publish(force);
    public VolumeLayout RefreshBitmap(CancellationToken token) => _refreshBitmap(token);
    public VolumeLayout Rescan(CancellationToken token) => _rescan(token);
}
