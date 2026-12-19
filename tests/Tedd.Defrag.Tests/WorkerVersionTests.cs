using System.Text.Json;
using Tedd.Defrag.Client;
using Tedd.Defrag.Core;
using Tedd.Defrag.Persistence;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class WorkerVersionTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("0.1.0+old-commit")]
    public async Task OldIdleBrokerIsReplacedBeforeSubmittingWork(string? oldBuild)
    {
        var broker = new BrokerFixture(oldBuild);
        var request = new JobRequest { Volume = "V:" };

        await broker.Client.Send(new("submit", Job: request), startBroker: true);

        Assert.Equal(["ping", "prepare", "stop", "ping", "start", "ping", "submit"], broker.Events);
        Assert.Equal(request.Id, Assert.Single(broker.Submissions).Job!.Id);
        Assert.Equal(BrokerProtocol.BuildVersion, broker.Submissions[0].ClientBuild);
    }

    [Fact]
    public async Task CurrentBrokerIsReusedWithoutInterruption()
    {
        var broker = new BrokerFixture(BrokerProtocol.BuildVersion);

        await broker.Client.Send(new("submit", Job: new() { Volume = "V:" }), startBroker: true);

        Assert.Equal(["ping", "submit"], broker.Events);
        Assert.Single(broker.Submissions);
    }

    [Fact]
    public async Task BusyOldBrokerDoesNotAcceptNewWorkOrGetReplaced()
    {
        var broker = new BrokerFixture("old") { Busy = true };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => broker.Client.Send(new("submit", Job: new() { Volume = "V:" }), startBroker: true));

        Assert.Contains("Finish active jobs", error.Message);
        Assert.Equal(["ping", "prepare", "stop"], broker.Events);
        Assert.Empty(broker.Submissions);
        Assert.True(broker.Running);
    }

    [Fact]
    public async Task MissingReplacementDoesNotStopExistingWorker()
    {
        var broker = new BrokerFixture("old") { ReplacementAvailable = false };

        await Assert.ThrowsAsync<FileNotFoundException>(() => broker.Client.Send(new("submit", Job: new() { Volume = "V:" }), startBroker: true));

        Assert.Equal(["ping", "prepare"], broker.Events);
        Assert.True(broker.Running);
        Assert.Empty(broker.Submissions);
    }

    [Fact]
    public async Task ReadOnlyStatusAndCancellationRemainAvailableOnOldWorkers()
    {
        var broker = new BrokerFixture(null);

        await broker.Client.Send(new("get", Id: Guid.NewGuid()));
        await broker.Client.Send(new("cancel", Id: Guid.NewGuid()));

        Assert.Equal(["get", "cancel"], broker.Events);
    }

    [Fact]
    public async Task SettingsAreSavedDirectlyWhenBrokerIsNotRunning()
    {
        string root = Path.Combine(Path.GetTempPath(), "Tedd.Defrag.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JobStore(root);
            var client = new DefragClient((_, _) => throw new TimeoutException(),
                () => throw new InvalidOperationException("The worker must not be started."),
                (_, _) => Task.CompletedTask, () => store);
            var settings = new ConcurrencySettings { MaxConcurrentVolumes = 7, MaxConcurrentJobsPerSharedResource = 3 };

            var reply = await client.Send(new("settings", Settings: settings));

            Assert.Equal(7, reply.Settings!.MaxConcurrentVolumes);
            Assert.Equal(3, new JobStore(root).Settings.MaxConcurrentJobsPerSharedResource);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ActiveJobsAreRehydratedWithTheirAllocationMaps()
    {
        var broker = new BrokerFixture(BrokerProtocol.BuildVersion);
        var activeId = Guid.NewGuid();
        var completedId = Guid.NewGuid();
        broker.Jobs =
        [
            new(activeId, "V:\\", Operation.Pack, JobState.Running, "Relocating", .5, 4096, 100, 3, 20,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, [new(128, 64, 8, 2, 0, 4, 4)],
                CompressedFiles: [new(@"V:\compressed.bin", "LZX", 8192, 4096)], CompressedFileCount: 1),
            new(completedId, "W:\\", Operation.Analyze, JobState.Completed, "Complete", 1, 0, 100, 0, 20,
                DateTimeOffset.UtcNow)
        ];

        var jobs = await broker.Client.GetActiveJobs();

        var job = Assert.Single(jobs);
        Assert.Equal(activeId, job.Id);
        Assert.NotNull(job.Map);
        Assert.Equal(128, Assert.Single(job.Map!).Clusters);
        Assert.Equal("LZX", Assert.Single(job.CompressedFiles!).CompressionType);
        Assert.Equal(["ping", "list", "get"], broker.Events);
    }

    [Fact]
    public async Task SubmissionWithoutStartupPermissionRejectsStaleWorker()
    {
        var broker = new BrokerFixture(null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.Client.Send(new("submit", Job: new() { Volume = "V:" })));

        Assert.Equal(["ping"], broker.Events);
        Assert.Empty(broker.Submissions);
    }

    [Fact]
    public async Task WrongWorkerAfterLaunchCannotReceiveTheJob()
    {
        var broker = new BrokerFixture(null) { StartedBuild = "wrong" };

        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.Client.Send(new("submit", Job: new() { Volume = "V:" }), startBroker: true));

        Assert.Empty(broker.Submissions);
    }

    [Fact]
    public async Task SubmissionFailureIsNotAutomaticallyRetried()
    {
        var broker = new BrokerFixture(BrokerProtocol.BuildVersion) { FailSubmission = true };

        await Assert.ThrowsAsync<TimeoutException>(() => broker.Client.Send(new("submit", Job: new() { Volume = "V:" }), startBroker: true));

        Assert.Single(broker.Submissions);
        Assert.Equal(["ping", "submit"], broker.Events);
    }

    [Fact]
    public async Task WorkerStartPerformsVersionReplacementWithoutSubmittingADiskJob()
    {
        var broker = new BrokerFixture(null);

        var reply = await broker.Client.Send(new("ping"), startBroker: true);

        Assert.Equal(BrokerProtocol.BuildVersion, reply.Worker!.Build);
        Assert.Empty(broker.Submissions);
        Assert.Contains("start", broker.Events);
    }

    [Fact]
    public async Task ApplicationShutdownStopsTheWorkerAndWaitsForItToExit()
    {
        var broker = new BrokerFixture(BrokerProtocol.BuildVersion);

        await broker.Client.ShutdownWorker();

        Assert.False(broker.Running);
        Assert.Equal(["shutdown", "ping"], broker.Events);
    }

    [Fact]
    public async Task StopIdleWorkerStopsAnIdleBrokerAndWaitsForItToExit()
    {
        var broker = new BrokerFixture(BrokerProtocol.BuildVersion);

        bool stopped = await broker.Client.StopIdleWorker();

        Assert.True(stopped);
        Assert.False(broker.Running);
        Assert.Equal(["stop", "ping"], broker.Events);
    }

    [Fact]
    public async Task StopIdleWorkerLeavesABusyBrokerRunningAndReturnsFalse()
    {
        var broker = new BrokerFixture(BrokerProtocol.BuildVersion) { Busy = true };

        bool stopped = await broker.Client.StopIdleWorker();

        Assert.False(stopped);
        Assert.True(broker.Running);
        Assert.Equal(["stop"], broker.Events);
    }

    [Fact]
    public async Task StopIdleWorkerReturnsTrueWhenNoBrokerIsRunning()
    {
        var broker = new BrokerFixture(BrokerProtocol.BuildVersion);
        await broker.Client.ShutdownWorker();
        broker.Events.Clear();

        bool stopped = await broker.Client.StopIdleWorker();

        Assert.True(stopped);
        Assert.Equal(["stop"], broker.Events);
    }

    [Fact]
    public async Task GetActiveJobSummariesReturnsOnlyNonTerminalJobsWithoutHydratingMaps()
    {
        var broker = new BrokerFixture(BrokerProtocol.BuildVersion);
        var activeId = Guid.NewGuid();
        broker.Jobs =
        [
            new(activeId, "V:\\", Operation.Pack, JobState.Running, "Relocating", .5, 4096, 100, 3, 20,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, [new(128, 64, 8, 2, 0, 4, 4)]),
            new(Guid.NewGuid(), "W:\\", Operation.Analyze, JobState.Completed, "Complete", 1, 0, 100, 0, 20,
                DateTimeOffset.UtcNow)
        ];

        var active = await broker.Client.GetActiveJobSummaries();

        var job = Assert.Single(active);
        Assert.Equal(activeId, job.Id);
        Assert.Null(job.Map);
        Assert.Equal(["ping", "list"], broker.Events);
    }

    [Fact]
    public async Task GetActiveJobSummariesReturnsEmptyWhenNoBrokerIsRunning()
    {
        var broker = new BrokerFixture(BrokerProtocol.BuildVersion);
        await broker.Client.ShutdownWorker();
        broker.Events.Clear();

        var active = await broker.Client.GetActiveJobSummaries();

        Assert.Empty(active);
        Assert.Equal(["ping"], broker.Events);
    }

    [Fact]
    public void DevelopmentLookupRejectsNewerTimestampFromAnOlderBuild()
    {
        string old = @"D:\repo\src\worker\bin\Debug\worker.exe", current = @"D:\repo\src\worker\bin\Release\worker.exe";

        var selected = DefragClient.SelectDevelopmentWorker([old, current], "Release",
            path => path == current ? BrokerProtocol.BuildVersion : "old", path => path == old ? DateTime.MaxValue : DateTime.MinValue);

        Assert.Equal(current, selected);
        Assert.Null(DefragClient.SelectDevelopmentWorker([old], "Release", _ => "old", _ => DateTime.MaxValue));
    }

    [Fact]
    public void DevelopmentLookupPrefersTheClientsConfigurationAmongMatchingBuilds()
    {
        string debug = @"D:\repo\src\worker\bin\Debug\worker.exe", release = @"D:\repo\src\worker\bin\Release\worker.exe";

        var selected = DefragClient.SelectDevelopmentWorker([debug, release], "Release",
            _ => BrokerProtocol.BuildVersion, path => path == debug ? DateTime.MaxValue : DateTime.MinValue);

        Assert.Equal(release, selected);
    }

    [Fact]
    public void PackagedLookupUsesPhysicalExecutableDirectoryWhenBundleBaseDiffers()
    {
        string root = Path.Combine(Path.GetTempPath(), "Tedd.Defrag.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            string extracted = Path.Combine(root, "single-file-extraction");
            string installed = Path.Combine(root, "installed");
            Directory.CreateDirectory(extracted); Directory.CreateDirectory(installed);
            string worker = Path.Combine(installed, "Tedd.Defrag.Worker.exe");
            File.WriteAllText(Path.Combine(installed, "release-manifest.json"), "{}");
            File.WriteAllText(worker, "published worker");

            string? selected = DefragClient.LocateWorker([extracted, installed], null,
                path => path == worker ? BrokerProtocol.BuildVersion : "old", _ => DateTime.UtcNow);

            Assert.Equal(worker, selected);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void WorkerBuildIsReadFromTheCoreAssemblyThatDefinesTheProtocol()
    {
        string root = Path.Combine(Path.GetTempPath(), "Tedd.Defrag.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            string worker = Path.Combine(root, "Tedd.Defrag.Worker.exe");
            File.WriteAllText(worker, "worker executable stamped by an older incremental build");
            File.Copy(typeof(BrokerProtocol).Assembly.Location, Path.Combine(root, "Tedd.Defrag.Core.dll"));

            Assert.Equal(BrokerProtocol.BuildVersion, DefragClient.ReadWorkerBuild(worker));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void LegacyPingReplyIsRecognizedAsMissingBuildInformation()
    {
        var reply = JsonSerializer.Deserialize<BrokerReply>("""{"Success":true}""", JobStore.Json);

        Assert.NotNull(reply);
        Assert.Null(reply.Worker);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void CheckoutUsesCompleteWorkerOutputWhilePackagesUseBundledWorker(bool packaged, bool matchingBuild)
    {
        string root = Path.Combine(Path.GetTempPath(), "Tedd.Defrag.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            string desktop = Path.Combine(root, "src", "Tedd.Defrag.Desktop", "bin", "Release", "win-x64");
            string worker = Path.Combine(root, "src", "Tedd.Defrag.Worker", "bin", "Release", "Tedd.Defrag.Worker.exe");
            Directory.CreateDirectory(desktop); Directory.CreateDirectory(Path.GetDirectoryName(worker)!);
            string adjacent = Path.Combine(desktop, "Tedd.Defrag.Worker.exe");
            File.WriteAllText(adjacent, "incomplete project-reference copy");
            File.WriteAllText(worker, "complete worker output");
            if (packaged) File.WriteAllText(Path.Combine(desktop, "release-manifest.json"), "{}");

            string? selected = DefragClient.LocateWorker(desktop, null,
                path => path == adjacent || matchingBuild ? BrokerProtocol.BuildVersion : "old", _ => DateTime.UtcNow);

            Assert.Equal(packaged ? adjacent : matchingBuild ? worker : null, selected);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class BrokerFixture
    {
        private string? _build;
        public bool Running { get; private set; } = true;
        public bool Busy { get; init; }
        public bool ReplacementAvailable { get; init; } = true;
        public bool FailSubmission { get; init; }
        public string StartedBuild { get; init; } = BrokerProtocol.BuildVersion;
        public JobSnapshot[] Jobs { get; set; } = [];
        public List<string> Events { get; } = [];
        public List<BrokerCommand> Submissions { get; } = [];
        public DefragClient Client { get; }
        public BrokerFixture(string? build)
        {
            _build = build;
            Client = new(Connect, Prepare, (_, token) => { token.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        }
        private Task<BrokerReply> Connect(BrokerCommand command, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Events.Add(command.Action);
            if (!Running) throw new TimeoutException();
            switch (command.Action)
            {
                case "ping": return Task.FromResult(new BrokerReply(true, Worker: _build == null ? null : new(_build, 123, "worker.exe")));
                case "list": return Task.FromResult(new BrokerReply(true, Jobs: Jobs.Select(job => job with { Map = null, Files = null, CompressedFiles = null }).ToArray()));
                case "get": return Task.FromResult(new BrokerReply(true, Snapshot: Jobs.FirstOrDefault(job => job.Id == command.Id)));
                case "stop":
                    if (Busy) throw new InvalidOperationException("Finish active jobs before stopping the worker.");
                    Running = false; break;
                case "shutdown": Running = false; break;
                case "submit":
                    Submissions.Add(command);
                    if (FailSubmission) throw new TimeoutException("Submission response unavailable");
                    break;
            }
            return Task.FromResult(new BrokerReply(true));
        }
        private Action Prepare()
        {
            Events.Add("prepare");
            if (!ReplacementAvailable) throw new FileNotFoundException("No matching worker");
            return () => { Events.Add("start"); Running = true; _build = StartedBuild; };
        }
    }
}
