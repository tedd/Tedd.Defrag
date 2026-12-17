using Tedd.Defrag.Core;
using Tedd.Defrag.Core.FileSystems;
using Tedd.Defrag.Engine;
using Tedd.Defrag.Engine.FileSystems;
using Tedd.Defrag.Persistence;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class FileSystemDefraggerTests
{
    [Fact]
    public void RegistryResolvesNtfsFatAndRefsDefraggers()
    {
        var ntfs = FileSystemCapabilities.Get("NTFS");
        var fat = FileSystemCapabilities.Get("FAT32");
        var refs = FileSystemCapabilities.Get("ReFS");

        Assert.IsType<NtfsDefragger>(FileSystemDefragger.Find(ntfs));
        Assert.IsType<NtfsDefragger>(FileSystemDefragger.Get(ntfs));
        Assert.True(ntfs.SupportsCompression);
        Assert.True(ntfs.SupportsDirtyCheck);
        Assert.False(ntfs.RequiresMoveVerification);

        Assert.IsType<FatDefragger>(FileSystemDefragger.Find(fat));
        Assert.IsType<FatDefragger>(FileSystemDefragger.Get(fat));
        Assert.False(fat.SupportsCompression);
        Assert.True(fat.SupportsDirtyCheck);
        Assert.True(fat.RequiresMoveVerification);

        Assert.IsType<RefsDefragger>(FileSystemDefragger.Find(refs));
        Assert.IsType<RefsDefragger>(FileSystemDefragger.Get(refs));
        Assert.False(refs.SupportsCompression);
        Assert.True(refs.SupportsDirtyCheck);
        Assert.True(refs.RequiresMoveVerification);
    }

    [Fact]
    public void RefsDefraggerSupportsOnlyRefsCustomDefragOperations()
    {
        IFileSystemDefragger defragger = new RefsDefragger();
        var ntfs = FileSystemCapabilities.Get("NTFS");
        var fat = FileSystemCapabilities.Get("FAT32");
        var refs = FileSystemCapabilities.Get("ReFS");

        foreach (var operation in Enum.GetValues<Operation>())
        {
            bool expectedRefs = operation is not (Operation.Analyze or Operation.ZeroFreeSpace)
                && !FileSystemCapabilities.IsWindowsMaintenance(operation)
                && refs.Supports(operation);
            Assert.Equal(expectedRefs, defragger.Supports(refs, operation));
            Assert.False(defragger.Supports(ntfs, operation));
            Assert.False(defragger.Supports(fat, operation));
        }

        Assert.False(defragger.Supports(refs, (Operation)999));
    }

    [Fact]
    public void FatDefraggerSupportsOnlyFatCustomDefragOperations()
    {
        IFileSystemDefragger defragger = new FatDefragger();
        var ntfs = FileSystemCapabilities.Get("NTFS");
        var fat = FileSystemCapabilities.Get("FAT32");
        var refs = FileSystemCapabilities.Get("ReFS");

        foreach (var operation in Enum.GetValues<Operation>())
        {
            bool expectedFat = operation is not (Operation.Analyze or Operation.ZeroFreeSpace)
                && !FileSystemCapabilities.IsWindowsMaintenance(operation)
                && fat.Supports(operation);
            Assert.Equal(expectedFat, defragger.Supports(fat, operation));
            Assert.False(defragger.Supports(ntfs, operation));
            Assert.False(defragger.Supports(refs, operation));
        }

        Assert.False(defragger.Supports(fat, (Operation)999));
    }

    [Fact]
    public void NtfsDefraggerSupportsOnlyNtfsCustomDefragOperations()
    {
        IFileSystemDefragger defragger = new NtfsDefragger();
        var ntfs = FileSystemCapabilities.Get("NTFS");
        var fat = FileSystemCapabilities.Get("FAT32");
        var refs = FileSystemCapabilities.Get("ReFS");

        foreach (var operation in Enum.GetValues<Operation>())
        {
            bool expectedNtfs = operation is not (Operation.Analyze or Operation.ZeroFreeSpace)
                && !FileSystemCapabilities.IsWindowsMaintenance(operation);
            Assert.Equal(expectedNtfs, defragger.Supports(ntfs, operation));
            Assert.False(defragger.Supports(fat, operation));
            Assert.False(defragger.Supports(refs, operation));
        }

        Assert.False(defragger.Supports(ntfs, (Operation)999));
    }

    [Fact]
    public void JobExecutorDelegatesCustomDefragThroughInterface()
    {
        var defragger = new StubDefragger(supports: true, context =>
        {
            context.RecordPlanBatch(4096, 1, 1, 0);
            context.RecordMoveAttempt();
            context.RecordMoveCompleted(4096, verified: true);
            return new DefragResult(JobState.Completed, "Stub defrag complete.", 1, 1);
        });
        var request = new JobRequest { Volume = @"V:\", Operation = Operation.MinimumWrite, Preview = false, Resources = ResourcePolicy.Performance };

        var report = Run(request, defragger);

        Assert.Equal(1, defragger.Calls);
        Assert.Equal(JobState.Completed, report.State);
        Assert.Equal("Stub defrag complete.", report.Message);
        Assert.Equal(4096, report.BytesMoved);
        Assert.Equal(1, report.PlannedMoves);
        Assert.Equal(1, report.VerifiedMoves);
    }

    [Fact]
    public void JobExecutorFailsWhenResolvedDefraggerDoesNotSupportOperation()
    {
        var defragger = new StubDefragger(supports: false, _ => throw new InvalidOperationException("Should not run"));
        var request = new JobRequest { Volume = @"V:\", Operation = Operation.MinimumWrite, Preview = true, Resources = ResourcePolicy.Performance };

        var report = Run(request, defragger);

        Assert.Equal(0, defragger.Calls);
        Assert.Equal(JobState.Failed, report.State);
        Assert.Contains("not supported", report.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static JobSnapshot Run(JobRequest request, IFileSystemDefragger defragger)
    {
        string root = Path.Combine(Path.GetTempPath(), "Tedd.Defrag.DefraggerTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JobStore(root);
            store.SaveRequest(request);
            using var volume = new StubVolume();
            new JobExecutor(store, _ => volume, resolveDefragger: _ => defragger).Run(request, default);
            return Assert.IsType<JobSnapshot>(store.ReadReport(request.Id));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class StubDefragger(bool supports, Func<DefragContext, DefragResult> run) : IFileSystemDefragger
    {
        public int Calls { get; private set; }
        public bool Supports(FileSystemSupport fileSystem, Operation operation) => supports;
        public DefragResult Defragment(DefragContext context, CancellationToken token)
        {
            Calls++;
            return run(context);
        }
    }

    private sealed class StubVolume : IJobVolume
    {
        public VolumeInfo Info { get; } = new("stub", @"V:\", "stub", "NTFS", 64 * 4096, 40 * 4096, 4096, true, true, [], "stub");
        public bool IsDirty() => false;
        public VolumeLayout Scan(JobRequest request, Action<double, long, string> progress, Action checkpoint, CancellationToken token, Action<WorkProgress>? diagnostics = null, Action<ScanMapUpdate>? mapProgress = null)
        {
            FileLayout file = new(32, @"V:\data.bin", "", StreamFlags.None, 8192, 0, 0, [new(0, 0, 1), new(1, 2, 1)]);
            byte[] bitmap = new byte[8];
            bitmap[0] = 0b0000_0101;
            return new(Info, 64, bitmap, [file], DateTimeOffset.UtcNow, 1, 0, true, []);
        }
        public byte[] ReadBitmap(JobRequest request, Action checkpoint, CancellationToken token) => new byte[8];
        public void ExecuteMove(FileLayout file, PlannedMove move, PathRules rules, bool verifyResult) { }
        public void Dispose() { }
    }
}
