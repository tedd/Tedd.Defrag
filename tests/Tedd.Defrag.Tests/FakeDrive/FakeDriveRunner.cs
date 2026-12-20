using System.Diagnostics;
using System.Text.RegularExpressions;
using Tedd.Defrag.Core;
using Tedd.Defrag.Engine;
using Tedd.Defrag.Persistence;
using Xunit;

namespace Tedd.Defrag.Tests.FakeDrive;

/// <summary>
/// Result of running a real <see cref="JobExecutor"/> defragmentation job against a <see cref="FakeDrive"/>.
/// </summary>
public sealed record FakeDriveRunResult(
    JobSnapshot Report,
    FakeDriveMetrics Before,
    FakeDriveMetrics After,
    FakeDriveTelemetry Telemetry,
    int ReplanCount,
    TimeSpan Elapsed);

/// <summary>
/// Harness that executes real <see cref="JobExecutor"/> jobs against a <see cref="FakeDrive"/>
/// with timeout protection (catching hangs/infinite loops), automatic integrity verification,
/// and structured telemetry collection.
/// </summary>
public static partial class FakeDriveRunner
{
    public static JobRequest CreateRequest(
        Operation operation,
        int queueDepth = 16,
        bool verifyMoves = true,
        bool preview = false,
        int minimumFragments = 2,
        string volumeRoot = @"V:\") => new()
        {
            Volume = volumeRoot,
            Operation = operation,
            Preview = preview,
            MinimumFragments = minimumFragments,
            Resources = new ResourcePolicy
            {
                AcOnly = false,
                IdleOnly = false,
                Background = false,
                CpuPercent = 100,
                MapCells = 256,
                MoveQueueDepth = queueDepth,
                VerifyMoves = verifyMoves
            }
        };

    public static FakeDriveRunResult Run(
        FakeDrive drive,
        JobRequest request,
        TimeSpan? timeout = null,
        bool verifyIntegrityAfterRun = true,
        Action<JobStore, JobRequest>? configureStore = null,
        CancellationToken externalToken = default)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(30);
        string root = Path.Combine(Path.GetTempPath(), "Tedd.Defrag.FakeDriveTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JobStore(root);
            store.SaveRequest(request);
            configureStore?.Invoke(store, request);

            var before = drive.GetMetrics();
            using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, externalToken);
            var watch = Stopwatch.StartNew();

            var task = Task.Run(() =>
            {
                new JobExecutor(store, _ => drive).Run(request, linkedCts.Token);
            });

            if (!task.Wait(effectiveTimeout + TimeSpan.FromSeconds(5)))
            {
                timeoutCts.Cancel();
                Assert.Fail($"Defrag job ({request.Operation}, depth={request.Resources.MoveQueueDepth}) hung and exceeded hard timeout of {effectiveTimeout.TotalSeconds:F1}s. Telemetry: {drive.GetTelemetry()}");
            }

            if (timeoutCts.IsCancellationRequested && !externalToken.IsCancellationRequested)
            {
                Assert.Fail($"Defrag job ({request.Operation}, depth={request.Resources.MoveQueueDepth}) timed out after {effectiveTimeout.TotalSeconds:F1}s (stuck/livelock). Telemetry: {drive.GetTelemetry()}");
            }

            watch.Stop();
            var report = Assert.IsType<JobSnapshot>(store.ReadReport(request.Id));

            if (verifyIntegrityAfterRun)
                drive.VerifyIntegrity();

            var after = drive.GetMetrics();
            var telemetry = drive.GetTelemetry();
            int replanCount = ParseReplanCount(report.Message);

            return new FakeDriveRunResult(report, before, after, telemetry, replanCount, watch.Elapsed);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, true); }
                catch (IOException) { }
            }
        }
    }

    public static int ParseReplanCount(string message)
    {
        var match = ReplanCountRegex().Match(message ?? "");
        return match.Success && int.TryParse(match.Groups[1].Value.Replace(",", ""), out int count) ? count : 0;
    }

    [GeneratedRegex(@"Re-planned\s+([0-9,]+)\s+time", RegexOptions.CultureInvariant)]
    private static partial Regex ReplanCountRegex();
}
