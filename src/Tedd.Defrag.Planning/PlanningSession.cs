using Tedd.Defrag.Core;

namespace Tedd.Defrag.Planning;

/// <summary>Continuation for one job against a stable file inventory.</summary>
public sealed class PlanningSession : IDisposable
{
    private readonly HashSet<ulong> _blockedFiles = [];
    private readonly Dictionary<ulong, int> _inFlightByFile = [];
    private int _inFlightTotal;
    private int _candidateCursor;
    private FileTable? _candidateFiles;
    private Operation _candidateOperation;
    private int[]? _candidateOrder;
    private PackPlanningState? _packPlan;
    private FreeSpaceIndex? _freeSpace;
    private ClusterRange _reservedZone;
    private RelocationPlanningState? _relocationPlan;
    internal RelocationPlanningState? RelocationPlan
    {
        get => _relocationPlan;
        set { _relocationPlan = value; if (value != null) RelocationPlanBuilds++; }
    }
    /// <summary>Relocation plans built in this session, including each re-plan after failed moves.</summary>
    public int RelocationPlanBuilds { get; private set; }

    public IReadOnlySet<ulong> BlockedFiles => _blockedFiles;
    public void BlockFile(ulong fileId) => _blockedFiles.Add(fileId);
    public bool HasInFlightMoves => _inFlightTotal > 0;
    public bool HasRelocationPlan => RelocationPlan != null;
    internal bool IsFileInFlight(ulong fileId) => _inFlightByFile.ContainsKey(fileId);
    internal int CandidateCursor { get => _candidateCursor; set => _candidateCursor = value; }

    public void MovePlanned(PlannedMove move)
    {
        _inFlightTotal++;
        _inFlightByFile[move.FileId] = _inFlightByFile.GetValueOrDefault(move.FileId) + 1;
    }

    private void ReleaseInFlight(ulong fileId)
    {
        if (!_inFlightByFile.TryGetValue(fileId, out int count)) return;
        if (count <= 1) _inFlightByFile.Remove(fileId);
        else _inFlightByFile[fileId] = count - 1;
        if (_inFlightTotal > 0) _inFlightTotal--;
    }

    internal int[]? CandidateOrder(FileTable files, Operation operation) =>
        ReferenceEquals(_candidateFiles, files) && _candidateOperation == operation ? _candidateOrder : null;

    internal void RememberCandidateOrder(FileTable files, Operation operation, ReadOnlySpan<int> order)
    {
        EnsureContext(files, operation);
        _candidateFiles = files;
        _candidateOperation = operation;
        _candidateOrder = order.ToArray();
        _candidateCursor = 0;
        _packPlan = null;
    }

    internal FreeSpaceIndex? FreeSpace(FileTable files, Operation operation) =>
        ReferenceEquals(_candidateFiles, files) && _candidateOperation == operation ? _freeSpace : null;

    internal void RememberFreeSpace(FileTable files, Operation operation, FreeSpaceIndex freeSpace, ClusterRange reservedZone = default)
    {
        EnsureContext(files, operation);
        _candidateFiles = files;
        _candidateOperation = operation;
        _freeSpace?.Dispose();
        _freeSpace = freeSpace;
        _reservedZone = reservedZone;
    }

    internal PackPlanningState? PackPlan(FileTable files) =>
        _packPlan != null && ReferenceEquals(_candidateFiles, files) ? _packPlan : null;

    internal void RememberPackPlan(FileTable files, PackPlanningState plan)
    {
        ResetPhysicalPlan();
        _candidateFiles = files;
        _candidateOperation = Operation.Pack;
        _candidateOrder = null;
        _packPlan = plan;
    }

    public bool HasActivePlan(Operation operation) => operation == Operation.Pack
        ? _packPlan != null
        : _candidateOperation == operation && (_candidateOrder != null || _freeSpace != null);

    public void MoveVerified(PlannedMove move)
    {
        ReleaseInFlight(move.FileId);
        RelocationPlan?.MoveCompleted(move);
        long start = move.SourceLcn, end = start + move.Clusters;
        if (_reservedZone.Length == 0 || end <= _reservedZone.Start || start >= _reservedZone.End) Release(start, end - start);
        else
        {
            if (start < _reservedZone.Start) Release(start, _reservedZone.Start - start);
            if (end > _reservedZone.End) Release(_reservedZone.End, end - _reservedZone.End);
        }
        void Release(long address, long length)
        {
            _freeSpace?.Release(address, length);
            RelocationPlan?.SpaceReleased(address, length);
        }
    }
    public void MoveRejected(PlannedMove move)
    {
        ReleaseInFlight(move.FileId);
        RelocationPlan?.MoveAborted(move);
        _freeSpace?.Release(move.DestinationLcn, move.Clusters);
        _packPlan?.ReleaseDestination(move.DestinationLcn, move.Clusters);
    }
    public void MoveFailed(PlannedMove move)
    {
        ReleaseInFlight(move.FileId);
        RelocationPlan?.MoveAborted(move);
    }

    public void InvalidateAllocationPlan(Operation operation)
    {
        _inFlightByFile.Clear();
        _inFlightTotal = 0;
        _candidateCursor = 0;
        _freeSpace?.Dispose();
        _freeSpace = null;
        if (RelocationPlan != null) RelocationPlan.AllocationInvalid = true;
        if (operation == Operation.Pack)
        {
            _candidateFiles = null;
            _candidateOrder = null;
            _packPlan = null;
        }
    }

    public void ResetPhysicalPlan()
    {
        _inFlightByFile.Clear();
        _inFlightTotal = 0;
        _candidateCursor = 0;
        _candidateFiles = null;
        _candidateOrder = null;
        _packPlan = null;
        RelocationPlan = null;
        _freeSpace?.Dispose();
        _freeSpace = null;
    }

    public void Dispose() => ResetPhysicalPlan();

    public Dictionary<(ulong Id, string Stream), ClusterRange>? CapturePlacementGoals() => RelocationPlan?.CaptureGoals();

    private void EnsureContext(FileTable files, Operation operation)
    {
        if (_candidateFiles == null || ReferenceEquals(_candidateFiles, files) && _candidateOperation == operation) return;
        ResetPhysicalPlan();
    }
}
