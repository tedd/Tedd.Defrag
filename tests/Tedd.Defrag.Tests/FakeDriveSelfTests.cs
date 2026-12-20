using System.ComponentModel;
using Tedd.Defrag.Core;
using Tedd.Defrag.Engine;
using Tedd.Defrag.Tests.FakeDrive;
using Xunit;

namespace Tedd.Defrag.Tests;

/// <summary>
/// Self-tests verifying that <see cref="FakeDrive.FakeDrive"/> accurately models physical cluster storage,
/// content hashing, extent coalescing, preflight validation, fault injection, and corruption detection.
/// </summary>
public sealed class FakeDriveSelfTests
{
    [Fact]
    public void FakeDrivePreservesClusterPayloadsAndCoalescesExtentsOnMove()
    {
        var drive = new FakeDriveBuilder(256)
            .WithFile("Data\\a.bin", [new Extent(0, 10, 4), new Extent(4, 30, 4)])
            .Build();

        drive.VerifyIntegrity();
        var file = Assert.Single(drive.Files);
        Assert.Equal(2, file.Extents.Count);

        var rules = new PathRules([], []);
        var snapshot = drive.Scan(FakeDriveRunner.CreateRequest(Operation.Analyze), (_, _, _) => { }, () => { }, default);
        var layout = snapshot.Table.MaterializeFileLayout(0);

        // Move second fragment right after first fragment at LCN 14.
        drive.ExecuteMove(layout, new PlannedMove(file.FileId, 0, 4, 30, 14, 4), rules, verifyResult: true);
        drive.VerifyIntegrity();

        var extent = Assert.Single(file.Extents);
        Assert.Equal(new Extent(0, 10, 8), extent);
        Assert.Equal(1, drive.GetTelemetry().MoveSuccesses);
        Assert.Equal(4, drive.GetTelemetry().ClustersMoved);
    }

    [Fact]
    public void FakeDriveRejectsStaleSourceAndOccupiedDestinationWithoutCorruptingData()
    {
        var drive = new FakeDriveBuilder(128)
            .WithFile("Data\\a.bin", [new Extent(0, 10, 4)])
            .WithFile("Data\\b.bin", [new Extent(0, 20, 4)])
            .Build();

        var rules = new PathRules([], []);
        var snapshot = drive.Scan(FakeDriveRunner.CreateRequest(Operation.Analyze), (_, _, _) => { }, () => { }, default);
        var layoutA = snapshot.Table.MaterializeFileLayout(0);

        // Wrong source LCN -> MovePreconditionException
        Assert.Throws<MovePreconditionException>(() =>
            drive.ExecuteMove(layoutA, new PlannedMove(layoutA.FileId, 0, 0, 12, 40, 4), rules, verifyResult: true));

        // Occupied destination LCN -> Win32Exception(87) and planner collision recorded
        var ex = Assert.Throws<Win32Exception>(() =>
            drive.ExecuteMove(layoutA, new PlannedMove(layoutA.FileId, 0, 0, 10, 20, 4), rules, verifyResult: true));
        Assert.Equal(87, ex.NativeErrorCode);
        Assert.Equal(1, drive.GetTelemetry().PlannerDestinationCollisions);
        Assert.Equal(1, drive.GetTelemetry().PreflightFailures);
        drive.VerifyIntegrity();
    }

    [Fact]
    public void FakeDriveEnforcesNtfsFatAndRefsFilesystemRules()
    {
        var fatDrive = new FakeDriveBuilder(64, fileSystem: "FAT32")
            .WithFile("a.bin", [new Extent(0, 10, 2)], streamName: ":ads:$DATA")
            .Build();
        var fatSnap = fatDrive.Scan(FakeDriveRunner.CreateRequest(Operation.Analyze), (_, _, _) => { }, () => { }, default);
        Assert.False(fatSnap.Complete);
        Assert.Throws<MovePreconditionException>(() =>
            fatDrive.ExecuteMove(fatSnap.Table.MaterializeFileLayout(0), new PlannedMove(32, 0, 0, 10, 20, 2), new PathRules([], []), true));

        var refsDrive = new FakeDriveBuilder(64, fileSystem: "ReFS")
            .WithFile("cloned.bin", [new Extent(0, 10, 2)], sharedExtents: true)
            .Build();
        var refsSnap = refsDrive.Scan(FakeDriveRunner.CreateRequest(Operation.Analyze), (_, _, _) => { }, () => { }, default);
        Assert.False(refsSnap.Complete);
        Assert.Throws<MovePreconditionException>(() =>
            refsDrive.ExecuteMove(refsSnap.Table.MaterializeFileLayout(0), new PlannedMove(32, 0, 0, 10, 20, 2), new PathRules([], []), true));
    }

    [Fact]
    public async Task FakeDriveDetectsConcurrentSameFileMoves()
    {
        var drive = new FakeDriveBuilder(128)
            .WithFile("a.bin", [new Extent(0, 10, 2), new Extent(2, 20, 2)])
            .Build();
        drive.SimulatedMoveLatencyMs = 80;

        var snap = drive.Scan(FakeDriveRunner.CreateRequest(Operation.Analyze), (_, _, _) => { }, () => { }, default);
        var layout = snap.Table.MaterializeFileLayout(0);
        var rules = new PathRules([], []);

        var t1 = Task.Run(() => drive.ExecuteMove(layout, new PlannedMove(32, 0, 0, 10, 40, 2), rules, true));
        await Task.Delay(20);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            drive.ExecuteMove(layout, new PlannedMove(32, 0, 2, 20, 50, 2), rules, true));
        await t1;

        Assert.Contains("Concurrency violation", ex.Message);
        Assert.Equal(1, drive.GetTelemetry().ConcurrentSameFileViolations);
    }

    [Fact]
    public void FakeDriveTracksExternalAllocationsAndPreflightStaleness()
    {
        var drive = new FakeDriveBuilder(128)
            .WithFile("a.bin", [new Extent(0, 10, 4)])
            .Build();

        long ext = drive.AllocateExternalClusters(40, 4);
        Assert.Equal(4, ext);

        var snap = drive.Scan(FakeDriveRunner.CreateRequest(Operation.Analyze), (_, _, _) => { }, () => { }, default);
        var layout = snap.Table.MaterializeFileLayout(0);

        // Moving into externally allocated clusters fails with ERROR_DISK_FULL (112) and tracks live collision (not planner bug).
        var ex = Assert.Throws<Win32Exception>(() =>
            drive.ExecuteMove(layout, new PlannedMove(32, 0, 0, 10, 40, 4), new PathRules([], []), true));
        Assert.Equal(112, ex.NativeErrorCode);
        Assert.Equal(1, drive.GetTelemetry().LiveDestinationCollisions);
        Assert.Equal(0, drive.GetTelemetry().PlannerDestinationCollisions);
        drive.VerifyIntegrity();
    }
}
