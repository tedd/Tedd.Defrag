using System.Buffers.Binary;
using System.Text;
using Tedd.Defrag.Client;
using Tedd.Defrag.Core;
using Tedd.Defrag.Engine;
using Tedd.Defrag.Maintenance;
using Tedd.Defrag.Persistence;
using Tedd.Defrag.Planning;
using Tedd.Defrag.Tests.FakeDrive;
using Tedd.Defrag.Windows;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class DriveSnapshotTests
{
    private static readonly VolumeSnapshotInfo ActiveSnapshots = new(
        SnapshotDetectionState.Present,
        Count: 2,
        DiffUsedBytes: 512L * 1024 * 1024,
        DiffAllocatedBytes: 1024L * 1024 * 1024,
        DiffMaxBytes: 10L * 1024 * 1024 * 1024,
        OldestCreatedAt: new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero),
        NewestCreatedAt: new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero));

    [Theory]
    [InlineData(@"C:\System Volume Information", true)]
    [InlineData(@"C:\System Volume Information\", true)]
    [InlineData(@"C:\System Volume Information\{3808876b-c176-4e48-b7ae-04046e6cc752}", true)]
    [InlineData(@"\\?\D:\system volume information\tracking.log", true)]
    [InlineData(@"E:/System Volume Information/subdir/file.bin", true)]
    [InlineData(@"C:\System Volume Information Backup\file.bin", false)]
    [InlineData(@"C:\Data\System Volume Information\file.bin", false)]
    [InlineData(@"C:\System Volume Info\file.bin", false)]
    [InlineData(@"System Volume Information\file.bin", false)]
    public void SystemVolumeInformationPathMatchingIsExact(string path, bool expected)
    {
        Assert.Equal(expected, PathRules.IsSystemVolumeInformationPath(path));
    }

    [Fact]
    public void PathRulesForJobExcludesSystemVolumeInformationByDefaultAndHonorsOptOut()
    {
        var defaultRules = PathRules.ForJob(new JobRequest { Volume = @"V:\" });
        Assert.True(defaultRules.HasExclusions);
        Assert.True(defaultRules.IsExcluded(@"V:\System Volume Information\{guid}"));
        Assert.False(defaultRules.IsExcluded(@"V:\Data\file.bin"));

        var includedRules = PathRules.ForJob(new JobRequest
        {
            Volume = @"V:\",
            Snapshots = new SnapshotPolicy { ExcludeSystemVolumeInformation = false }
        });
        Assert.False(includedRules.HasExclusions);
        Assert.False(includedRules.IsExcluded(@"V:\System Volume Information\{guid}"));
    }

    [Fact]
    public void BuiltInSystemVolumeInformationExclusionDoesNotBlockWindowsMaintenance()
    {
        var info = new VolumeInfo("v", @"V:\", "Data", "NTFS", 10L * 1024 * 1024 * 1024, 5L * 1024 * 1024 * 1024,
            4096, true, true, [], "fixture", ActiveSnapshots);
        var request = new JobRequest { Volume = @"V:\", Operation = Operation.Automatic, Preview = false };
        Assert.Equal("/O", WindowsMaintenance.Validate(request, info));
    }

    [Theory]
    [InlineData(@"\\?\Volume{11111111-2222-3333-4444-555555555555}\", "VOLUME{11111111-2222-3333-4444-555555555555}")]
    [InlineData(@"Win32_Volume.DeviceID=""\\\\?\\Volume{11111111-2222-3333-4444-555555555555}\\""", "VOLUME{11111111-2222-3333-4444-555555555555}")]
    [InlineData(@"c:\", @"C:\")]
    [InlineData(@"", null)]
    public void ExtractVolumeKeyNormalizesWin32AndWmiIdentifiers(string raw, string? expected)
    {
        Assert.Equal(expected, VolumeSnapshotDiscovery.ExtractVolumeKey(raw));
    }

    [Fact]
    public void TryParseVolSnapNamesCountHandlesEmptySingleMultipleAndMalformedBuffers()
    {
        byte[] empty = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(empty, 0);
        Assert.True(VolumeSnapshotDiscovery.TryParseVolSnapNamesCount(empty, out int zero));
        Assert.Equal(0, zero);

        byte[] multi = BuildVolSnapBuffer(
            @"\Device\HarddiskVolumeShadowCopy1",
            @"\Device\HarddiskVolumeShadowCopy2",
            @"\Device\HarddiskVolumeShadowCopy3");
        Assert.True(VolumeSnapshotDiscovery.TryParseVolSnapNamesCount(multi, out int three));
        Assert.Equal(3, three);

        // Truncated header and odd byte length fail cleanly.
        Assert.False(VolumeSnapshotDiscovery.TryParseVolSnapNamesCount(new byte[2], out _));
        byte[] oddLen = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(oddLen, 3);
        Assert.False(VolumeSnapshotDiscovery.TryParseVolSnapNamesCount(oddLen, out _));
    }

    [Fact]
    public void ParseStorageBytesHandlesUnboundedAndNumericValues()
    {
        Assert.Equal(0, VolumeSnapshotDiscovery.ParseStorageBytes(ulong.MaxValue));
        Assert.Equal(0, VolumeSnapshotDiscovery.ParseStorageBytes(ulong.MaxValue.ToString()));
        Assert.Equal(1024L * 1024 * 1024, VolumeSnapshotDiscovery.ParseStorageBytes((ulong)(1024L * 1024 * 1024)));
        Assert.Equal(4096, VolumeSnapshotDiscovery.ParseStorageBytes("4096"));
        Assert.Equal(0, VolumeSnapshotDiscovery.ParseStorageBytes(null));
    }

    [Fact]
    public void ExecutionPolicyMatrixEnforcesProtectBlockAndAllowModes()
    {
        var ntfsWithSnapshots = new VolumeInfo("v", @"V:\", "Data", "NTFS", 10L * 1024 * 1024 * 1024, 5L * 1024 * 1024 * 1024,
            4096, true, true, [], "fixture", ActiveSnapshots);
        var refsWithSnapshots = ntfsWithSnapshots with { FileSystem = "ReFS" };

        // Protect mode: allows Analyze, targeted defrag, and Windows maintenance; blocks high-churn operations.
        Assert.Null(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.Analyze }, ntfsWithSnapshots));
        Assert.Null(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.MinimumWrite }, ntfsWithSnapshots));
        Assert.Null(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.FilesOnly }, ntfsWithSnapshots));
        Assert.Null(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.Automatic }, ntfsWithSnapshots));
        Assert.Null(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.ReTrim }, ntfsWithSnapshots));

        Assert.NotNull(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.Pack }, ntfsWithSnapshots));
        Assert.NotNull(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.PackAndDefrag }, ntfsWithSnapshots));
        Assert.NotNull(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.Alphabetical }, ntfsWithSnapshots));
        Assert.NotNull(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.ZeroFreeSpace }, ntfsWithSnapshots));
        Assert.NotNull(SnapshotPolicy.CheckExecutionPolicy(new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.MinimumWrite,
            CompressionTargets = [new(new PathRule(@"V:\Archive"), CompressionMode.Xpress4K)]
        }, ntfsWithSnapshots));
        Assert.NotNull(SnapshotPolicy.CheckExecutionPolicy(new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.MinimumWrite,
            DeduplicateBeforeDefrag = true
        }, refsWithSnapshots));

        // Block mode: allows pure Analyze; blocks all mutating work.
        var block = new SnapshotPolicy { Mode = SnapshotHandlingMode.Block };
        Assert.Null(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.Analyze, Snapshots = block }, ntfsWithSnapshots));
        Assert.NotNull(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.MinimumWrite, Snapshots = block }, ntfsWithSnapshots));
        Assert.NotNull(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.ReTrim, Snapshots = block }, ntfsWithSnapshots));
        Assert.NotNull(SnapshotPolicy.CheckExecutionPolicy(new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.Analyze,
            CompressionTargets = [new(new PathRule(@"V:\Archive"), CompressionMode.Lzx)],
            Snapshots = block
        }, ntfsWithSnapshots));

        // Allow mode: permits everything.
        var allow = new SnapshotPolicy { Mode = SnapshotHandlingMode.Allow };
        Assert.Null(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.Pack, Snapshots = allow }, ntfsWithSnapshots));
        Assert.Null(SnapshotPolicy.CheckExecutionPolicy(new JobRequest { Volume = @"V:\", Operation = Operation.ZeroFreeSpace, Snapshots = allow }, ntfsWithSnapshots));
    }

    [Fact]
    public void FreeSpaceIndexFindFirstFitAlignedRespectsVssBlockAlignment()
    {
        using var index = new FreeSpaceIndex([new ClusterRange(1, 4), new ClusterRange(10, 10)]);
        // [1..5) cannot hold 4 clusters aligned to 4 (aligned start is 4, leaving only 1 cluster).
        // [10..20) has aligned start 12, leaving 8 clusters >= 4.
        Assert.Equal(12, index.FindFirstFit(4, alignment: 4));
        Assert.Equal(1, index.FindFirstFit(4, alignment: 1));
        Assert.Equal(-1, index.FindFirstFit(9, alignment: 4));
    }

    [Fact]
    public void ProtectModeAlignsRelocationsTo16KiBWhenSnapshotsAreActive()
    {
        // 4 KiB clusters -> 16 KiB VSS alignment = 4 clusters.
        // Free runs: [1..7) (unaligned start, only 3 clusters from aligned LCN 4), [20..40) (aligned at 20).
        // Fragmented 4-cluster file sits at LCN 50 (2) and LCN 60 (2).
        var drive = new FakeDriveBuilder(totalClusters: 128, bytesPerCluster: 4096)
            .WithBarrier(0, 1)
            .WithBarrier(7, 13)
            .WithBarrier(40, 10)
            .WithFile(@"small.bin", [new Extent(0, 50, 2), new Extent(2, 60, 2)])
            .WithBarrier(52, 8) // Block both anchor 50 (needs 52..54) and anchor 58 (needs 58..60) so whole-file relocation runs.
            .Drive;
        drive.Info = drive.Info with { Snapshots = ActiveSnapshots };

        var request = new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.MinimumWrite,
            Preview = false,
            MinimumFragments = 2,
            Snapshots = new SnapshotPolicy
            {
                Mode = SnapshotHandlingMode.Protect,
                AlignToVssBlockSize = true,
                MaxFragmentBytes = 64L * 1024 * 1024
            }
        };

        var result = RunOnFakeDrive(drive, request);
        Assert.Equal(JobState.Completed, result.State);
        Assert.Equal(ActiveSnapshots, result.Snapshots);
        Assert.NotEmpty(drive.MoveHistory);
        // Whole-file move destination starts at LCN 20 (multiple of 4), skipping unaligned [1..7).
        Assert.Equal(20, drive.MoveHistory.Min(m => m.Move.DestinationLcn));
        Assert.Equal(0, drive.MoveHistory.Min(m => m.Move.DestinationLcn) % 4);
    }

    [Fact]
    public void ProtectModeSkipsLargeExtentsAndPreservesLargeAnchorWhileDefragmentingSmallFragments()
    {
        // Cap set to 16 KiB (4 clusters) for compact deterministic fixture testing.
        // largeAll.bin has 2 extents of 6 clusters each (both >= 4) -> must NOT be moved.
        // anchored.bin has a 6-cluster anchor at LCN 40 (VCN 0..6) plus two 1-cluster trailing pieces
        // at LCN 80 and LCN 90, with free space at LCN 46..48 -> keeps the 6-cluster anchor and moves ONLY the 2 tiny extents!
        var drive = new FakeDriveBuilder(totalClusters: 200, bytesPerCluster: 4096)
            .WithFile(@"largeAll.bin", [new Extent(0, 10, 6), new Extent(6, 25, 6)])
            .WithFile(@"anchored.bin", [new Extent(0, 40, 6), new Extent(6, 80, 1), new Extent(7, 90, 1)])
            .Drive;
        drive.Info = drive.Info with { Snapshots = ActiveSnapshots };

        var request = new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.MinimumWrite,
            Preview = false,
            MinimumFragments = 2,
            Snapshots = new SnapshotPolicy
            {
                Mode = SnapshotHandlingMode.Protect,
                AlignToVssBlockSize = true,
                MaxFragmentBytes = 4 * 4096 // 16 KiB = 4 clusters
            }
        };

        var result = RunOnFakeDrive(drive, request);
        Assert.Equal(JobState.Partial, result.State); // largeAll.bin intentionally constrained by snapshot protection
        Assert.Contains(result.Warnings!, w => w.Contains("Snapshot protection active"));

        // largeAll.bin must not have moved at all.
        var largeFile = drive.Files.Single(f => f.Path == @"V:\largeAll.bin");
        Assert.Equal(2, largeFile.Extents.Count);
        Assert.Equal(10, largeFile.Extents[0].Lcn);
        Assert.Equal(25, largeFile.Extents[1].Lcn);

        // anchored.bin must be contiguous at LCN 40..48 with zero moves of its 6-cluster anchor.
        var anchoredFile = drive.Files.Single(f => f.Path == @"V:\anchored.bin");
        Assert.Single(anchoredFile.Extents);
        Assert.Equal(new Extent(0, 40, 8), anchoredFile.Extents[0]);
        Assert.All(drive.MoveHistory, m => Assert.True(m.Move.Clusters < 4));
    }

    [Fact]
    public void ProtectModeExcludesSystemVolumeInformationEvenWhenFileIsOtherwiseMovable()
    {
        var drive = new FakeDriveBuilder(totalClusters: 128, bytesPerCluster: 4096)
            .WithFile(@"System Volume Information\{test-shadow}", [new Extent(0, 10, 2), new Extent(2, 20, 2)])
            .WithFile(@"Data\normal.bin", [new Extent(0, 30, 2), new Extent(2, 40, 2)])
            .Drive;
        drive.Info = drive.Info with { Snapshots = ActiveSnapshots };

        var request = new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.MinimumWrite,
            Preview = false,
            MinimumFragments = 2,
            Snapshots = SnapshotPolicy.Default
        };

        var result = RunOnFakeDrive(drive, request);
        Assert.Equal(JobState.Partial, result.State);

        var svi = drive.Files.Single(f => f.Path.Contains("System Volume Information", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, svi.Extents.Count);
        Assert.Equal(10, svi.Extents[0].Lcn);

        var normal = drive.Files.Single(f => f.Path == @"V:\Data\normal.bin");
        Assert.Single(normal.Extents);
    }

    [Fact]
    public void BlockAndProtectModesRejectDisallowedExecutionButAllowReadOnlyPreviewAndAnalyze()
    {
        var drive = new FakeDriveBuilder(totalClusters: 128, bytesPerCluster: 4096)
            .WithFile(@"Data\a.bin", [new Extent(0, 10, 2), new Extent(2, 30, 2)])
            .Drive;
        drive.Info = drive.Info with { Snapshots = ActiveSnapshots };

        // Block mode refuses MinimumWrite execution before scanning or moving.
        var blockedExec = RunOnFakeDrive(drive, new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.MinimumWrite,
            Preview = false,
            MinimumFragments = 2,
            Snapshots = new SnapshotPolicy { Mode = SnapshotHandlingMode.Block }
        });
        Assert.Equal(JobState.Failed, blockedExec.State);
        Assert.Contains("Block writes", blockedExec.Message);
        Assert.Empty(drive.MoveHistory);

        // Block mode still allows read-only Analyze and reports snapshots.
        var analyze = RunOnFakeDrive(drive, new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.Analyze,
            Preview = true,
            Snapshots = new SnapshotPolicy { Mode = SnapshotHandlingMode.Block }
        });
        Assert.Equal(JobState.Completed, analyze.State);
        Assert.Equal(ActiveSnapshots, analyze.Snapshots);

        // Protect mode refuses Pack execution, but allows Pack preview with an advisory warning.
        var packExec = RunOnFakeDrive(drive, new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.Pack,
            Preview = false,
            Snapshots = SnapshotPolicy.Default
        });
        Assert.Equal(JobState.Failed, packExec.State);
        Assert.Contains("Snapshot protection blocks high-write work", packExec.Message);
        Assert.Empty(drive.MoveHistory);

        var packPreview = RunOnFakeDrive(drive, new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.Pack,
            Preview = true,
            Snapshots = SnapshotPolicy.Default
        });
        Assert.Equal(JobState.Completed, packPreview.State);
        Assert.Contains(packPreview.Warnings!, w => w.Contains("Preview notice:") && w.Contains("Pack"));
        Assert.Empty(drive.MoveHistory);

        // Allow mode permits Pack execution while recording snapshot info and warnings.
        var packAllow = RunOnFakeDrive(drive, new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.Pack,
            Preview = false,
            Snapshots = new SnapshotPolicy { Mode = SnapshotHandlingMode.Allow }
        });
        Assert.Equal(JobState.Completed, packAllow.State);
        Assert.Equal(ActiveSnapshots, packAllow.Snapshots);
        Assert.Contains(packAllow.Warnings!, w => w.Contains("2 Volume Shadow Copies"));
        Assert.NotEmpty(drive.MoveHistory);
    }

    [Fact]
    public void ProtectModeDoesNotDisplaceLargeBlockerExtentsDuringBlockerClearing()
    {
        // Tight volume where fragmented target (2 + 2 = 4 clusters) has no whole-file free range:
        // free gaps are only 2 clusters wide, and a large contiguous 6-cluster supporting file blocks
        // the target's anchor. Under Protect mode with cap = 4 clusters, the 6-cluster supporting file
        // must remain pinned in place rather than being displaced.
        var drive = new FakeDriveBuilder(totalClusters: 24, bytesPerCluster: 4096)
            .WithFile(@"target.bin", [new Extent(0, 0, 2), new Extent(2, 10, 2)])
            .WithFile(@"bigBlocker.bin", [new Extent(0, 2, 6)])
            .WithBarrier(12, 10) // Leaves only [8..10) and [22..24) free (max gap 2 clusters).
            .Drive;
        drive.Info = drive.Info with { Snapshots = ActiveSnapshots };

        var request = new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.MinimumWrite,
            Preview = false,
            MinimumFragments = 2,
            Snapshots = new SnapshotPolicy
            {
                Mode = SnapshotHandlingMode.Protect,
                MaxFragmentBytes = 4 * 4096 // 4 clusters
            }
        };

        var result = RunOnFakeDrive(drive, request);
        var blocker = drive.Files.Single(f => f.Path == @"V:\bigBlocker.bin");
        Assert.Single(blocker.Extents);
        Assert.Equal(new Extent(0, 2, 6), blocker.Extents[0]);
        Assert.DoesNotContain(drive.MoveHistory, m => m.Move.FileId == blocker.FileId);
    }

    [Fact]
    public void ClearBeforeAndCreateAfterClearsBeforePackAndCreatesFreshSnapshotAfter()
    {
        var drive = new FakeDriveBuilder(totalClusters: 128, bytesPerCluster: 4096)
            .WithFile(@"Data\a.bin", [new Extent(0, 40, 4), new Extent(4, 80, 4)])
            .Drive;
        drive.Info = drive.Info with { Snapshots = ActiveSnapshots };

        var events = new List<string>();
        var freshSnapshot = new VolumeSnapshotInfo(SnapshotDetectionState.Present, Count: 1, Detail: "Fresh post-defrag snapshot");

        var request = new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.Pack,
            Preview = false,
            Snapshots = new SnapshotPolicy
            {
                Mode = SnapshotHandlingMode.Protect,
                ClearBeforeAndCreateAfter = true
            }
        };

        var result = RunOnFakeDrive(drive, request,
            clearSnapshots: (root, _) =>
            {
                events.Add("clear:" + root);
                drive.Info = drive.Info with { Snapshots = VolumeSnapshotInfo.None() };
                return new SnapshotActionResult(root, VolumeSnapshotInfo.None(), 2, null, $"Cleared 2 Volume Shadow Copies on {root}.");
            },
            createSnapshot: (root, _) =>
            {
                events.Add("create:" + root);
                drive.Info = drive.Info with { Snapshots = freshSnapshot };
                return new SnapshotActionResult(root, freshSnapshot, 1, "{fresh-id}", $"Created a new Volume Shadow Copy on {root}.");
            });

        Assert.Equal(JobState.Completed, result.State);
        Assert.Equal(["clear:V:\\", "create:V:\\"], events);
        Assert.NotEmpty(drive.MoveHistory);
        Assert.Equal(freshSnapshot, result.Snapshots);
        Assert.Contains("Created a new Volume Shadow Copy", result.Message);
        Assert.Contains(result.Warnings!, w => w.Contains("Cleared 2 Volume Shadow Copies"));
    }

    [Fact]
    public void ClearBeforeAndCreateAfterNeverModifiesSnapshotsOnPreviewAnalyzeOrDirtyValidationFailure()
    {
        var drive = new FakeDriveBuilder(totalClusters: 128, bytesPerCluster: 4096)
            .WithFile(@"Data\a.bin", [new Extent(0, 40, 4), new Extent(4, 80, 4)])
            .Drive;
        drive.Info = drive.Info with { Snapshots = ActiveSnapshots };

        int clearCalls = 0, createCalls = 0;
        SnapshotActionResult OnClear(string root, CancellationToken _) { clearCalls++; return new(root, VolumeSnapshotInfo.None(), 2, null, "Cleared"); }
        SnapshotActionResult OnCreate(string root, CancellationToken _) { createCalls++; return new(root, ActiveSnapshots, 1, "{id}", "Created"); }

        // Preview must not modify snapshots.
        var preview = RunOnFakeDrive(drive, new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.Pack,
            Preview = true,
            Snapshots = new SnapshotPolicy { Mode = SnapshotHandlingMode.Protect, ClearBeforeAndCreateAfter = true }
        }, OnClear, OnCreate);
        Assert.Equal(JobState.Completed, preview.State);
        Assert.Equal(0, clearCalls);
        Assert.Equal(0, createCalls);
        Assert.Contains(preview.Warnings!, w => w.Contains("Preview notice:") && w.Contains("cleared before execution"));

        // Read-only Analyze must not modify snapshots.
        var analyze = RunOnFakeDrive(drive, new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.Analyze,
            Preview = false,
            Snapshots = new SnapshotPolicy { Mode = SnapshotHandlingMode.Protect, ClearBeforeAndCreateAfter = true }
        }, OnClear, OnCreate);
        Assert.Equal(JobState.Completed, analyze.State);
        Assert.Equal(0, clearCalls);
        Assert.Equal(0, createCalls);

        // Dirty volume fails before clearing existing snapshots.
        drive.Dirty = true;
        var dirty = RunOnFakeDrive(drive, new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.Pack,
            Preview = false,
            Snapshots = new SnapshotPolicy { Mode = SnapshotHandlingMode.Protect, ClearBeforeAndCreateAfter = true }
        }, OnClear, OnCreate);
        Assert.Equal(JobState.Failed, dirty.State);
        Assert.Equal(0, clearCalls);
        Assert.Equal(0, createCalls);
    }

    [Fact]
    public void PostJobSnapshotFailurePreservesRelocationAndMarksResultPartial()
    {
        var drive = new FakeDriveBuilder(totalClusters: 128, bytesPerCluster: 4096)
            .WithFile(@"Data\a.bin", [new Extent(0, 40, 4), new Extent(4, 80, 4)])
            .Drive;
        drive.Info = drive.Info with { Snapshots = ActiveSnapshots };

        var result = RunOnFakeDrive(drive, new JobRequest
        {
            Volume = @"V:\",
            Operation = Operation.Pack,
            Preview = false,
            Snapshots = new SnapshotPolicy { Mode = SnapshotHandlingMode.Protect, ClearBeforeAndCreateAfter = true }
        },
        clearSnapshots: (root, _) => new(root, VolumeSnapshotInfo.None(), 2, null, $"Cleared 2 Volume Shadow Copies on {root}."),
        createSnapshot: (_, _) => throw new IOException("Insufficient shadow storage space."));

        Assert.Equal(JobState.Partial, result.State);
        Assert.NotEmpty(drive.MoveHistory);
        Assert.Contains("Post-job snapshot creation failed", result.Message);
        Assert.Contains(result.Warnings!, w => w.Contains("Insufficient shadow storage space."));
    }

    [Fact]
    public void BuildManagerStartInfoPrefersSystemPropertiesProtectionAndFallsBackToControlPanel()
    {
        var direct = VolumeSnapshotManager.BuildManagerStartInfo(_ => true, @"C:\Windows\System32");
        Assert.Equal(@"C:\Windows\System32\SystemPropertiesProtection.exe", direct.FileName);
        Assert.True(direct.UseShellExecute);

        var fallback = VolumeSnapshotManager.BuildManagerStartInfo(_ => false, @"C:\Windows\System32");
        Assert.Equal(@"C:\Windows\System32\control.exe", fallback.FileName);
        Assert.Equal("sysdm.cpl,,4", fallback.Arguments);
        Assert.True(fallback.UseShellExecute);
    }

    [Fact]
    public void CreateExceptionForCodeTranslatesVssErrorCodes()
    {
        Assert.IsType<UnauthorizedAccessException>(VolumeSnapshotManager.CreateExceptionForCode(1, @"C:\"));
        Assert.IsType<NotSupportedException>(VolumeSnapshotManager.CreateExceptionForCode(4, @"E:\"));
        var storageErr = Assert.IsType<IOException>(VolumeSnapshotManager.CreateExceptionForCode(6, @"C:\"));
        Assert.Contains("shadow storage", storageErr.Message, StringComparison.OrdinalIgnoreCase);
        var maxErr = Assert.IsType<IOException>(VolumeSnapshotManager.CreateExceptionForCode(8, @"C:\"));
        Assert.Contains("Maximum number", maxErr.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DefragClientSendsSnapshotStatusCreateAndClearCommands()
    {
        var received = new List<BrokerCommand>();
        var createdInfo = new VolumeSnapshotInfo(SnapshotDetectionState.Present, 1);
        var client = new DefragClient(
            (command, _) =>
            {
                received.Add(command);
                return command.Action switch
                {
                    "ping" => Task.FromResult(new BrokerReply(true, Worker: new WorkerIdentity(BrokerProtocol.BuildVersion, 123, "worker.exe"))),
                    "snapshot-status" => Task.FromResult(new BrokerReply(true, VolumeSnapshots: ActiveSnapshots)),
                    "snapshot-create" => Task.FromResult(new BrokerReply(true, VolumeSnapshots: createdInfo,
                        SnapshotAction: new SnapshotActionResult(@"C:\", createdInfo, 1, "{id}", "Created"))),
                    "snapshot-clear" => Task.FromResult(new BrokerReply(true, VolumeSnapshots: VolumeSnapshotInfo.None(),
                        SnapshotAction: new SnapshotActionResult(@"C:\", VolumeSnapshotInfo.None(), 2, null, "Cleared"))),
                    _ => Task.FromResult(new BrokerReply(true))
                };
            },
            () => () => { },
            (_, _) => Task.CompletedTask);

        var status = await client.QueryVolumeSnapshotsAsync(@"C:\");
        Assert.Equal(ActiveSnapshots, status);

        var created = await client.CreateVolumeSnapshotAsync(@"C:\");
        Assert.Equal(1, created.AffectedCount);

        var cleared = await client.ClearVolumeSnapshotsAsync(@"C:\");
        Assert.Equal(2, cleared.AffectedCount);

        Assert.Contains(received, c => c.Action == "snapshot-status" && c.Volume == @"C:\");
        Assert.Contains(received, c => c.Action == "snapshot-create" && c.Volume == @"C:\" && c.ClientBuild == BrokerProtocol.BuildVersion);
        Assert.Contains(received, c => c.Action == "snapshot-clear" && c.Volume == @"C:\" && c.ClientBuild == BrokerProtocol.BuildVersion);
    }

    private static JobSnapshot RunOnFakeDrive(
        FakeDrive.FakeDrive drive,
        JobRequest request,
        Func<string, CancellationToken, SnapshotActionResult>? clearSnapshots = null,
        Func<string, CancellationToken, SnapshotActionResult>? createSnapshot = null)
    {
        string root = Path.Combine(Path.GetTempPath(), "Tedd.Defrag.Tests", "Snapshot_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JobStore(root);
            store.SaveRequest(request);
            new JobExecutor(store, _ => drive, clearSnapshots: clearSnapshots, createSnapshot: createSnapshot)
                .Run(request, CancellationToken.None);
            return Assert.IsType<JobSnapshot>(store.ReadReport(request.Id));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static byte[] BuildVolSnapBuffer(params string[] names)
    {
        var sb = new StringBuilder();
        foreach (string name in names) sb.Append(name).Append('\0');
        sb.Append('\0');
        byte[] payload = Encoding.Unicode.GetBytes(sb.ToString());
        byte[] buffer = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)payload.Length);
        payload.CopyTo(buffer, 4);
        return buffer;
    }
}
