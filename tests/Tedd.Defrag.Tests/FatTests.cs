using Tedd.Defrag.Core;
using Tedd.Defrag.Engine;
using Tedd.Defrag.Persistence;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class FatTests
{
    private static VolumeInfo Info => new("fat-fixture", @"V:\", "fixture", "FAT32", 64 * 4096, 40 * 4096, 4096, true, true, [], "fixture");

    private static JobRequest Request(Operation operation, bool preview = false) => new()
    {
        Volume = @"V:\",
        Operation = operation,
        Preview = preview,
        MinimumFragments = 2,
        Resources = ResourcePolicy.Performance
    };

    [Fact]
    public void AnalysisReportsMovableFilesWithPartialCoverageAndNoNtfsMetadata()
    {
        var volume = new StubFatVolume();
        var result = Run(volume, Request(Operation.Analyze));
        Assert.Equal(JobState.Partial, result.State);
        Assert.Equal(1, volume.Scans);
        Assert.Equal(1, result.FragmentedFiles);
        Assert.Equal(1, result.EligibleStreamsAtOrAboveThreshold);
        Assert.Equal(0, result.MftExtents);
        Assert.Equal(0, result.PlannedMoves);
        Assert.Equal(64, result.TotalClusters);
        Assert.Contains("partial", result.Message);
    }

    [Theory]
    [InlineData(Operation.OptimizeMft)]
    [InlineData(Operation.DirectoryIndexes)]
    [InlineData(Operation.SlabConsolidate)]
    [InlineData(Operation.ZeroFreeSpace)]
    public void UnsupportedOperationsFailBeforeScanningOrMoving(Operation operation)
    {
        var volume = new StubFatVolume();
        var result = Run(volume, Request(operation, preview: true));
        Assert.Equal(JobState.Failed, result.State);
        Assert.Equal(0, volume.Scans);
    }

    [Fact]
    public void MinimumWriteDefragmentsAndAlwaysVerifiesMovesEvenWhenVerifyMovesIsDisabled()
    {
        var volume = new StubFatVolume();
        var request = Request(Operation.MinimumWrite) with
        {
            Resources = ResourcePolicy.Performance with { VerifyMoves = false }
        };

        var result = Run(volume, request);

        Assert.Equal(JobState.Partial, result.State); // FAT file coverage is partial.
        Assert.Equal(2, volume.Scans);
        Assert.True(volume.Moves.Count > 0);
        Assert.All(volume.VerifyFlags, Assert.True);
        Assert.Equal(volume.Moves.Count, result.VerifiedMoves);
        Assert.Equal(0, result.FragmentedFiles);
        Assert.Contains("verified", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OrderedPlacementReconcilesByPathWhenSnapshotIdsChangeOnRescan()
    {
        var volume = new StubFatVolume { RescanIdOffset = 100 };
        var result = Run(volume, Request(Operation.Alphabetical));

        Assert.Equal(JobState.Partial, result.State);
        Assert.Equal(2, volume.Scans);
        Assert.DoesNotContain("not confirmed", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DirtyVolumeBlocksExecutionBeforeScanning()
    {
        var volume = new StubFatVolume { Dirty = true };
        var result = Run(volume, Request(Operation.MinimumWrite));

        Assert.Equal(JobState.Failed, result.State);
        Assert.Contains("dirty", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, volume.Scans);
    }

    [Fact]
    public void DefragOnSsdRequiresExplicitOptIn()
    {
        var blocked = Run(new StubFatVolume { VolumeInfo = Info with { SeekPenalty = false } }, Request(Operation.MinimumWrite));
        Assert.Equal(JobState.Failed, blocked.State);
        Assert.Contains("explicit opt-in", blocked.Message);

        var allowed = Run(new StubFatVolume { VolumeInfo = Info with { SeekPenalty = false } }, Request(Operation.MinimumWrite) with { AllowSsdRelocation = true });
        Assert.Equal(JobState.Partial, allowed.State);
        Assert.Equal(0, allowed.FragmentedFiles);
    }

    [Fact]
    public void CompressionTargetsAreSkippedWithoutBlockingFatDefrag()
    {
        var volume = new StubFatVolume();
        var request = Request(Operation.MinimumWrite, preview: true) with
        {
            CompressionTargets = [new(new PathRule(@"V:\Data"), CompressionMode.Xpress4K)]
        };

        var result = Run(volume, request);

        Assert.Equal(JobState.Completed, result.State);
        Assert.Equal("Skipped · compression requires NTFS", result.CompressionStatus);
        Assert.Contains(result.Warnings!, warning => warning.Contains("FAT32") && warning.Contains("remains available"));
    }

    [Fact]
    public void RecommendationsUseCustomFileDefragWithoutNtfsMetadataSteps()
    {
        Assert.Equal([Operation.MinimumWrite, Operation.ReTrim], MaintenanceRecommendation.SelectSteps(Info, 4, 8, 5, 5));
        Assert.Equal([Operation.MinimumWrite, Operation.ReTrim], MaintenanceRecommendation.SelectSteps(Info with { SeekPenalty = false }, 4, 8, 5, 5));
        Assert.Equal([Operation.ReTrim], MaintenanceRecommendation.SelectSteps(Info with { SeekPenalty = false }, 4, 8, 0, 0));
        Assert.Equal([Operation.Automatic], MaintenanceRecommendation.SelectSteps(Info with { SeekPenalty = null }, 4, 8, 5, 5));
    }

    private static JobSnapshot Run(StubFatVolume volume, JobRequest request)
    {
        string root = Path.Combine(Path.GetTempPath(), "Tedd.Defrag.FatTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JobStore(root);
            store.SaveRequest(request);
            new JobExecutor(store, _ => volume, (_, _, report, checkpoint, _) =>
            {
                checkpoint();
                report("Windows fixture result");
            }).Run(request, default);
            return Assert.IsType<JobSnapshot>(store.ReadReport(request.Id));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class StubFatVolume : IJobVolume
    {
        private readonly byte[] _bitmap = new byte[8];
        private Extent[] _extents = [new(0, 8, 1), new(1, 10, 1)];

        public StubFatVolume()
        {
            BitmapOperations.SetRange(_bitmap, 8, 1, true);
            BitmapOperations.SetRange(_bitmap, 10, 1, true);
        }

        public VolumeInfo VolumeInfo { get; set; } = FatTests.Info;
        public VolumeInfo Info => VolumeInfo;
        public bool Dirty { get; init; }
        public ulong RescanIdOffset { get; init; }
        public int Scans { get; private set; }
        public List<PlannedMove> Moves { get; } = [];
        public List<bool> VerifyFlags { get; } = [];

        public bool IsDirty() => Dirty;

        public VolumeLayout Scan(JobRequest request, Action<double, long, string> progress, Action checkpoint,
            CancellationToken token, Action<WorkProgress>? diagnostics = null, Action<ScanMapUpdate>? mapProgress = null)
        {
            Scans++;
            checkpoint();
            ulong fileId = Scans > 1 ? 1 + RescanIdOffset : 1;
            FileLayout file = new(fileId, @"V:\file.bin", "", StreamFlags.None, 8192, 0, 0, _extents.ToArray());
            return new(Info, 64, _bitmap.ToArray(), [file], DateTimeOffset.UtcNow, 1, 0, false, ["Partial FAT32 file coverage"]);
        }

        public byte[] ReadBitmap(JobRequest request, Action checkpoint, CancellationToken token) => _bitmap.ToArray();

        public void ExecuteMove(FileLayout file, PlannedMove move, PathRules rules, bool verifyResult)
        {
            Moves.Add(move);
            VerifyFlags.Add(verifyResult);
            var layout = new VolumeLayout(Info, 64, _bitmap, [file with { Extents = _extents.ToArray() }], DateTimeOffset.UtcNow, 1, 0, false, []);
            LayoutMutation.Apply(layout, move);
            _extents = layout.Table.GetExtents(0).ToArray();
        }

        public void Dispose() { }
    }
}
