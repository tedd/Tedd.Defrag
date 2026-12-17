using System.Buffers.Binary;
using Tedd.Defrag.Core;
using Tedd.Defrag.Engine;
using Tedd.Defrag.Maintenance;
using Tedd.Defrag.Persistence;
using Tedd.Defrag.Windows;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class RefsTests
{
    private static VolumeInfo Info => new("refs-fixture", @"V:\", "fixture", "ReFS", 64 * 4096, 40 * 4096, 4096, true, true, [], "fixture");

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
        var volume = new StubRefsVolume();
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
    [InlineData(Operation.ZeroFreeSpace)]
    public void UnsupportedOperationsFailBeforeScanningOrMoving(Operation operation)
    {
        var volume = new StubRefsVolume();
        var result = Run(volume, Request(operation, preview: true));
        Assert.Equal(JobState.Failed, result.State);
        Assert.Equal(0, volume.Scans);
    }

    [Fact]
    public void MinimumWriteDefragmentsAndAlwaysVerifiesMovesEvenWhenVerifyMovesIsDisabled()
    {
        var volume = new StubRefsVolume();
        var request = Request(Operation.MinimumWrite) with
        {
            Resources = ResourcePolicy.Performance with { VerifyMoves = false }
        };

        var result = Run(volume, request);

        Assert.Equal(JobState.Partial, result.State); // ReFS file coverage is partial.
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
        var volume = new StubRefsVolume { RescanIdOffset = 100 };
        var result = Run(volume, Request(Operation.Alphabetical));

        Assert.Equal(JobState.Partial, result.State);
        Assert.Equal(2, volume.Scans);
        Assert.DoesNotContain("not confirmed", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DirtyVolumeBlocksExecutionBeforeScanning()
    {
        var volume = new StubRefsVolume { Dirty = true };
        var result = Run(volume, Request(Operation.MinimumWrite));

        Assert.Equal(JobState.Failed, result.State);
        Assert.Contains("dirty", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, volume.Scans);
    }

    [Fact]
    public void DefragOnSsdRequiresExplicitOptIn()
    {
        var blocked = Run(new StubRefsVolume { VolumeInfo = Info with { SeekPenalty = false } }, Request(Operation.MinimumWrite));
        Assert.Equal(JobState.Failed, blocked.State);
        Assert.Contains("explicit opt-in", blocked.Message);

        var allowed = Run(new StubRefsVolume { VolumeInfo = Info with { SeekPenalty = false } }, Request(Operation.MinimumWrite) with { AllowSsdRelocation = true });
        Assert.Equal(JobState.Partial, allowed.State);
        Assert.Equal(0, allowed.FragmentedFiles);
    }

    [Fact]
    public void CompressionTargetsAreSkippedWithoutBlockingRefsDefrag()
    {
        var volume = new StubRefsVolume();
        var request = Request(Operation.MinimumWrite, preview: true) with
        {
            CompressionTargets = [new(new PathRule(@"V:\Data"), CompressionMode.Xpress4K)]
        };

        var result = Run(volume, request);

        Assert.Equal(JobState.Completed, result.State);
        Assert.Equal("Skipped · compression requires NTFS", result.CompressionStatus);
        Assert.Contains(result.Warnings!, warning => warning.Contains("ReFS") && warning.Contains("remains available"));
    }

    [Theory]
    [InlineData(Operation.ReTrim, "/L")]
    [InlineData(Operation.Automatic, "/O")]
    [InlineData(Operation.SlabConsolidate, "/K")]
    [InlineData(Operation.WindowsDefrag, "/D")]
    public void MaintenancePreviewAndExecutionRemainAvailableOnRefs(Operation operation, string flag)
    {
        bool executed = false;
        var previewRequest = new JobRequest { Volume = @"V:\", Operation = operation, Preview = true, Resources = ResourcePolicy.Performance };
        var preview = Run(new StubRefsVolume(), previewRequest, () => executed = true);
        Assert.Equal(JobState.Completed, preview.State);
        Assert.False(executed);
        Assert.Contains($"V: {flag} /U /V", preview.Message);

        var volume = new StubRefsVolume();
        var runRequest = new JobRequest { Volume = @"V:\", Operation = operation, Preview = false, Resources = ResourcePolicy.Performance };
        var run = Run(volume, runRequest, () => executed = true);
        Assert.Equal(JobState.Partial, run.State);
        Assert.True(executed);
        Assert.Equal(2, volume.Scans);
    }

    [Fact]
    public void RecommendationsUseCustomFileDefragWithoutNtfsMetadataSteps()
    {
        Assert.Equal([Operation.MinimumWrite, Operation.ReTrim], MaintenanceRecommendation.SelectSteps(Info, 4, 8, 5, 5));
        Assert.Equal([Operation.MinimumWrite, Operation.ReTrim], MaintenanceRecommendation.SelectSteps(Info with { SeekPenalty = false }, 4, 8, 5, 5));
        Assert.Equal([Operation.ReTrim], MaintenanceRecommendation.SelectSteps(Info with { SeekPenalty = false }, 4, 8, 0, 0));
        Assert.Equal([Operation.Automatic], MaintenanceRecommendation.SelectSteps(Info with { SeekPenalty = null }, 4, 8, 5, 5));
    }

    [Fact]
    public void RetrievalPointersWithRefCountParsesSharedAndUnsharedExtents()
    {
        byte[] page = new byte[16 + 3 * 24];
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(0), 3);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(8), 0);

        // Extent 0: VCN 0..2 at LCN 10, RefCount = 1 (exclusive)
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(16), 2);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(24), 10);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(32), 1);

        // Extent 1: VCN 2..5 at LCN -1, RefCount = 0 (sparse)
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(40), 5);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(48), -1);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(56), 0);

        // Extent 2: VCN 5..9 at LCN 20, RefCount = 2 (block-cloned / shared)
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(64), 9);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(72), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(80), 2);

        var parsed = new List<ExtentRefCount>();
        long nextVcn = FileSystemQueries.ParseRetrievalPointersWithRefCountPage(page, 0, parsed);

        Assert.Equal(9, nextVcn);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(new ExtentRefCount(0, 10, 2, 1), parsed[0]);
        Assert.False(parsed[0].IsShared);
        Assert.True(parsed[1].IsSparse);
        Assert.False(parsed[1].IsShared);
        Assert.Equal(new ExtentRefCount(5, 20, 4, 2), parsed[2]);
        Assert.True(parsed[2].IsShared);
    }

    [Fact]
    public void ExtentNormalizationAndBitmapPagesRemainValidated()
    {
        Assert.Equal([new Extent(0, 10, 5), new(5, -1, 3), new(8, 15, 1)],
            FileSystemQueries.NormalizeExtents([new(0, 10, 2), new(2, 12, 3), new(5, -1, 3), new(8, 15, 1)], 20));
        Assert.Throws<IOException>(() => FileSystemQueries.NormalizeExtents([new(0, 19, 2)], 20));

        byte[] bitmap = new byte[3];
        Assert.Equal(16, VolumeBitmap.CopyPage(Page(0, 19, [0xAA, 0x55]), 0, 19, bitmap));
        Assert.Equal(19, VolumeBitmap.CopyPage(Page(8, 11, [0x55, 0x07]), 16, 19, bitmap));
        Assert.Equal(new byte[] { 0xAA, 0x55, 0x07 }, bitmap);
        Assert.Throws<NotSupportedException>(() => WindowsMaintenance.Validate(Request(Operation.ReTrim, true), Info with { TrimEnabled = false }));
    }

    private static byte[] Page(long start, long available, byte[] bits)
    {
        byte[] page = new byte[16 + bits.Length];
        BinaryPrimitives.WriteInt64LittleEndian(page, start);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(8), available);
        bits.CopyTo(page, 16);
        return page;
    }

    private static JobSnapshot Run(StubRefsVolume volume, JobRequest request, Action? maintenance = null)
    {
        string root = Path.Combine(Path.GetTempPath(), "Tedd.Defrag.RefsTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JobStore(root);
            store.SaveRequest(request);
            new JobExecutor(store, _ => volume, (_, _, report, checkpoint, _) =>
            {
                checkpoint();
                maintenance?.Invoke();
                report("Windows fixture result");
            }).Run(request, default);
            return Assert.IsType<JobSnapshot>(store.ReadReport(request.Id));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class StubRefsVolume : IJobVolume
    {
        private readonly byte[] _bitmap = new byte[8];
        private Extent[] _extents = [new(0, 8, 1), new(1, 10, 1)];

        public StubRefsVolume()
        {
            BitmapOperations.SetRange(_bitmap, 8, 1, true);
            BitmapOperations.SetRange(_bitmap, 10, 1, true);
        }

        public VolumeInfo VolumeInfo { get; set; } = RefsTests.Info;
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
            return new(Info, 64, _bitmap.ToArray(), [file], DateTimeOffset.UtcNow, 1, 0, false, ["Partial ReFS file coverage"]);
        }

        public byte[] ReadBitmap(JobRequest request, Action checkpoint, CancellationToken token) => _bitmap.ToArray();

        public void ExecuteMove(FileLayout file, PlannedMove move, PathRules rules, bool verifyResult)
        {
            Moves.Add(move);
            VerifyFlags.Add(verifyResult);
            var layout = new VolumeLayout(Info, 64, _bitmap, [file with { Extents = _extents.ToArray() }], DateTimeOffset.UtcNow, 1, 0, false, []);
            LayoutMutation.Apply(layout, move);
            _extents = layout.Files[0].Extents;
        }

        public void Dispose() { }
    }
}
