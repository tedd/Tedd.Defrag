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
    public void ParseAndNormalizeExtentsWithRefCountMergesContiguousAndFlagsSharedAndSparse()
    {
        byte[] page = new byte[16 + 4 * 24];
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(0), 4);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(8), 0);

        // Extent 0: VCN 0..2 at LCN 10, RefCount = 1
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(16), 2);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(24), 10);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(32), 1);

        // Extent 1: VCN 2..5 at LCN 12 (contiguous with Extent 0!), RefCount = 2 (shared)
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(40), 5);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(48), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(56), 2);

        // Extent 2: VCN 5..8 at LCN -1 (sparse), RefCount = 0
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(64), 8);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(72), -1);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(80), 0);

        // Extent 3: VCN 8..10 at LCN 30, RefCount = 1
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(88), 10);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(96), 30);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(104), 1);

        var dest = new List<Extent>();
        int rawCount = 0;
        bool hasShared = false;
        bool hasSparse = false;
        long nextVcn = FileSystemQueries.ParseAndNormalizeExtentsWithRefCountPage(page, 0, 100, dest, ref rawCount, ref hasShared, ref hasSparse);

        Assert.Equal(10, nextVcn);
        Assert.Equal(4, rawCount);
        Assert.True(hasShared);
        Assert.True(hasSparse);
        Assert.Equal([new Extent(0, 10, 5), new Extent(5, -1, 3), new Extent(8, 30, 2)], dest);
    }

    [Fact]
    public void ParseAndNormalizeExtentsWithRefCountHonorsRoundedDownStartingVcn()
    {
        // Continuation page: caller asked for expectedVcn = 10, driver rounded StartingVcn down to 6.
        // Extent 0: VCN 6..8 @ LCN 50 (completely before expectedVcn -> skipped)
        // Extent 1: VCN 8..13 @ LCN 60 (overlaps expectedVcn -> trimmed to VCN 10..13 @ LCN 62)
        byte[] page = new byte[16 + 2 * 24];
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(0), 2);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(8), 6);

        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(16), 8);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(24), 50);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(32), 1);

        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(40), 13);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(48), 60);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(56), 1);

        var dest = new List<Extent> { new(0, 100, 10) };
        int rawCount = 1;
        bool hasShared = false;
        bool hasSparse = false;
        long nextVcn = FileSystemQueries.ParseAndNormalizeExtentsWithRefCountPage(page, 10, 200, dest, ref rawCount, ref hasShared, ref hasSparse);

        Assert.Equal(13, nextVcn);
        Assert.False(hasShared);
        Assert.False(hasSparse);
        Assert.Equal([new Extent(0, 100, 10), new Extent(10, 62, 3)], dest);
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

    [Fact]
    public void DeduplicationPreStepRunsBeforeScanAndReportsDetailedStatistics()
    {
        var volume = new StubRefsVolume();
        var request = Request(Operation.MinimumWrite) with
        {
            DeduplicateBeforeDefrag = true,
            VerifyDeduplicationMatches = true,
            DeduplicationChunkClusters = 1
        };
        int dedupeCalledWhenScansWas = -1;
        var reportedStats = new DeduplicationStatistics(
            Status: "Deduplication complete",
            CurrentPath: null,
            Progress: 1.0,
            FilesTotal: 10,
            FilesProcessed: 10,
            FilesSkipped: 1,
            FilesFailed: 0,
            BytesTotal: 10 * 1024 * 1024,
            BytesProcessed: 10 * 1024 * 1024,
            ClustersScanned: 2560,
            ClustersDeduplicated: 512,
            BytesSaved: 2 * 1024 * 1024,
            HashMatches: 512,
            HashCollisions: 0,
            BytesPerSecond: 50 * 1024 * 1024,
            ClustersPerSecond: 12800,
            FilesPerSecond: 50.0,
            ElapsedMilliseconds: 200,
            VerifiedByteByByte: true);

        var result = Run(volume, request, dedupe: (req, _, report, checkpoint, _) =>
        {
            checkpoint();
            dedupeCalledWhenScansWas = volume.Scans;
            Assert.True(req.VerifyDeduplicationMatches);
            report(reportedStats with { Status = "Deduplicating ReFS clusters", Progress = 0.5, CurrentPath = @"V:\file.bin" });
            return new DeduplicationResult(reportedStats, []);
        });

        Assert.Equal(0, dedupeCalledWhenScansWas); // Must run BEFORE ScanVolume!
        Assert.Equal(JobState.Partial, result.State);
        Assert.NotNull(result.Deduplication);
        Assert.Equal(512, result.Deduplication!.ClustersDeduplicated);
        Assert.Equal(2 * 1024 * 1024, result.Deduplication.BytesSaved);
        Assert.Equal(12800, result.Deduplication.ClustersPerSecond);
        Assert.Equal(50.0, result.Deduplication.FilesPerSecond);
        Assert.True(result.Deduplication.VerifiedByteByByte);
        Assert.Contains(result.Warnings!, w => w.Contains("512 clusters deduplicated") && w.Contains("clusters/s") && w.Contains("files/s"));
    }

    [Fact]
    public void DeduplicationPreStepSkipsCleanlyOnNonRefsVolume()
    {
        var fatInfo = Info with { FileSystem = "FAT32" };
        var volume = new StubRefsVolume { VolumeInfo = fatInfo };
        var request = Request(Operation.Analyze) with { DeduplicateBeforeDefrag = true };
        bool dedupeCalled = false;

        var result = Run(volume, request, dedupe: (_, _, _, _, _) =>
        {
            dedupeCalled = true;
            return DeduplicationResult.Empty;
        });

        Assert.False(dedupeCalled);
        Assert.Equal(JobState.Partial, result.State);
        Assert.Equal("Skipped · deduplication requires ReFS", result.Deduplication?.Status);
        Assert.Contains(result.Warnings!, w => w.Contains("requires ReFS"));
    }

    [Fact]
    public void TryFindExtentRangeHandlesContiguousMultiExtentAndSparseRanges()
    {
        ExtentRefCount[] extents =
        [
            new(0, 100, 4, 1),
            new(4, 200, 4, 3),
            new(8, -1, 4, 0),
            new(12, 300, 4, 1)
        ];

        int cursor = 0;
        Assert.True(RefsDeduplication.TryFindExtentRange(extents, ref cursor, 0, 2, out long lcn0, out uint ref0));
        Assert.Equal(100, lcn0);
        Assert.Equal(1u, ref0);

        Assert.True(RefsDeduplication.TryFindExtentRange(extents, ref cursor, 3, 2, out long lcn1, out uint ref1));
        Assert.Equal(103, lcn1);
        Assert.Equal(3u, ref1);

        Assert.False(RefsDeduplication.TryFindExtentRange(extents, ref cursor, 8, 2, out _, out _));

        Assert.True(RefsDeduplication.TryFindExtentRange(extents, ref cursor, 12, 4, out long lcn2, out uint ref2));
        Assert.Equal(300, lcn2);
        Assert.Equal(1u, ref2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65537)]
    public void InvalidDeduplicationChunkClustersRejected(int chunkClusters)
    {
        var req = Request(Operation.Analyze) with { DeduplicateBeforeDefrag = true, DeduplicationChunkClusters = chunkClusters };
        Assert.Throws<ArgumentException>(() => req.Validate());
    }

    private static byte[] Page(long start, long available, byte[] bits)
    {
        byte[] page = new byte[16 + bits.Length];
        BinaryPrimitives.WriteInt64LittleEndian(page, start);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(8), available);
        bits.CopyTo(page, 16);
        return page;
    }

    private static JobSnapshot Run(StubRefsVolume volume, JobRequest request, Action? maintenance = null,
        Func<JobRequest, VolumeInfo, Action<DeduplicationStatistics>, Action, CancellationToken, DeduplicationResult>? dedupe = null)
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
            }, runDeduplication: dedupe).Run(request, default);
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
            _extents = layout.Table.GetExtents(0).ToArray();
        }

        public void Dispose() { }
    }
}
