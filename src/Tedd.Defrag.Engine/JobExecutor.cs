using System.Diagnostics;
using System.ComponentModel;
using Tedd.Defrag.Core;
using Tedd.Defrag.Core.FileSystems;
using Tedd.Defrag.Maintenance;
using Tedd.Defrag.Persistence;
using Tedd.Defrag.Visualization;
using Tedd.Defrag.Windows;

namespace Tedd.Defrag.Engine;

public sealed class JobExecutor
{
    internal static (int Fragmented, FileSummary[] TopFiles) SummarizeFiles(FileLayout[] files)
        => SummarizeFiles(FileTable.FromFileLayouts("", files));

    internal static (int Fragmented, FileSummary[] TopFiles) SummarizeFiles(FileTable table)
    {
        const int limit = 100;
        var top = new PriorityQueue<int, (int Extents, int NegativeIndex)>();
        int fragmented = 0;
        for (int index = 0; index < table.Count; index++)
        {
            ref readonly FileEntry file = ref table[index];
            if (!file.Fragmented) continue;
            fragmented++;
            var priority = ((int)file.Extents.Count, -index);
            if (top.Count < limit) top.Enqueue(index, priority);
            else if (top.TryPeek(out _, out var lowest) && priority.CompareTo(lowest) > 0)
            {
                top.Dequeue();
                top.Enqueue(index, priority);
            }
        }
        var summaries = top.UnorderedItems
            .Select(item => item.Element)
            .OrderByDescending(index => table[index].Extents.Count)
            .ThenBy(index => index)
            .Select(index =>
            {
                ref readonly FileEntry file = ref table[index];
                return new FileSummary(table.FormatPath(index), table.FormatStreamName(index), file.Extents.Count,
                    file.Size, file.Movable ? "Eligible" : file.Flags.ToString());
            })
            .ToArray();
        return (fragmented, summaries);
    }

    private readonly JobStore store;
    private readonly Func<JobRequest, IJobVolume> openVolume;
    private readonly Action<JobRequest, VolumeInfo, Action<string>, Action, CancellationToken> runMaintenance;
    private readonly Func<JobRequest, VolumeInfo, Action<CompressionProgress>, Action, CancellationToken, CompressionResult> runCompression;
    private readonly Func<JobRequest, VolumeInfo, Action<DeduplicationStatistics>, Action, CancellationToken, DeduplicationResult> runDeduplication;
    private readonly Func<VolumeLayout, Action, CancellationToken, CompressionInventoryResult>? readCompressionInventory;
    private readonly Func<FileSystemSupport, IFileSystemDefragger> resolveDefragger;
    private readonly Func<string, CancellationToken, SnapshotActionResult> clearSnapshots;
    private readonly Func<string, CancellationToken, SnapshotActionResult> createSnapshot;

    public JobExecutor(JobStore store) : this(store, JobVolume.Open) { }
    internal JobExecutor(JobStore store, Func<JobRequest, IJobVolume> openVolume,
        Action<JobRequest, VolumeInfo, Action<string>, Action, CancellationToken>? runMaintenance = null,
        Func<JobRequest, VolumeInfo, Action<CompressionProgress>, Action, CancellationToken, CompressionResult>? runCompression = null,
        Func<VolumeLayout, Action, CancellationToken, CompressionInventoryResult>? readCompressionInventory = null,
        Func<FileSystemSupport, IFileSystemDefragger>? resolveDefragger = null,
        Func<JobRequest, VolumeInfo, Action<DeduplicationStatistics>, Action, CancellationToken, DeduplicationResult>? runDeduplication = null,
        Func<string, CancellationToken, SnapshotActionResult>? clearSnapshots = null,
        Func<string, CancellationToken, SnapshotActionResult>? createSnapshot = null)
    {
        this.store = store;
        this.openVolume = openVolume;
        this.runMaintenance = runMaintenance ?? WindowsMaintenance.Run;
        this.runCompression = runCompression ?? NtfsCompression.Run;
        this.runDeduplication = runDeduplication ?? RefsDeduplication.Run;
        this.readCompressionInventory = readCompressionInventory;
        this.resolveDefragger = resolveDefragger ?? FileSystemDefragger.Get;
        this.clearSnapshots = clearSnapshots ?? VolumeSnapshotManager.Clear;
        this.createSnapshot = createSnapshot ?? VolumeSnapshotManager.Create;
    }

    public void Run(JobRequest request, CancellationToken token)
    {
        request.Validate();
        var clock = Stopwatch.StartNew(); long moved = 0, plannedBytes = 0, lastPublish = -1000;
        double? totalProgress = null;
        long estimatedMoveBytes = 0;
        long pacedBytes = 0; var pacing = Stopwatch.StartNew();
        VolumeLayout? layout = null; MapCell[] map = new MapCell[request.Resources.MapCells];
        ScanMapBuilder? scanMap = null;
        VolumeInfo? volumeInfo = null;
        var warnings = new List<string>();
        JobState state = JobState.Scanning; double progress = 0; string message = "Preparing analysis";
        int plannedMoves = 0, attemptedMoves = 0, completedMoves = 0, verifiedMoves = 0, failedMoves = 0;
        int filesConsidered = 0, filesBlocked = 0, initialFragmentedFiles = 0;
        int streamsAtThreshold = 0, eligibleStreamsAtThreshold = 0, mftExtents = 0, fragmentedDirectoryIndexes = 0, directoryIndexesAtThreshold = 0;
        CompressionResult compression = CompressionResult.Empty;
        CompressionProgress compressionProgress = new(request.CompressionTargets.Length == 0 ? "Not configured" : "Waiting to start",
            null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        CompressionInventoryResult compressionInventory = CompressionInventoryResult.Empty;
        DateTimeOffset? compressionObservedAt = null;
        DeduplicationResult deduplication = DeduplicationResult.Empty;
        DeduplicationStatistics? deduplicationStats = request.DeduplicateBeforeDefrag
            ? DeduplicationStatistics.NotConfigured with { Status = "Waiting to start", VerifiedByteByByte = request.VerifyDeduplicationMatches }
            : null;
        bool layoutIndexDirty = false;
        bool compressionSupported = false;
        bool deduplicationSupported = false;
        long scannedRecords = 0;
        FileTable? summarizedFiles = null;
        FileSummary[]? fileSummaries = null;
        int fragmentedFileCount = 0;
        long lastFileSummary = -5000;
        WorkProgress? scanWork = null, planningWork = null, executionWork = null;
        bool clearedSnapshotsBeforeRun = false;
        var explorer = new LayoutExplorerStore(store);
        try
        {
            Checkpoint();
            using var volume = openVolume(request);
            volumeInfo = volume.Info;
            compressionSupported = volume.FileSystem.SupportsCompression;
            deduplicationSupported = volume.FileSystem.SupportsDeduplication;
            FileSystemCapabilities.Validate(volume.Info.FileSystem, request.Operation);
            bool external = FileSystemCapabilities.IsWindowsMaintenance(request.Operation);
            string? maintenanceFlag = external ? WindowsMaintenance.Validate(request, volume.Info) : null;
            if (!request.Preview && request.Operation != Operation.Analyze && volume.FileSystem.SupportsDirtyCheck && volume.IsDirty())
                throw new IOException($"The {volume.Info.FileSystem} volume is dirty. Resolve filesystem errors before optimization.");
            if (!request.Preview && request.Operation is not (Operation.Analyze or Operation.ReTrim or Operation.SlabConsolidate or Operation.Automatic or Operation.ZeroFreeSpace)
                && volume!.Info.SeekPenalty != true && !request.AllowSsdRelocation)
                throw new InvalidOperationException("Defragmentation on SSD or unknown media requires explicit opt-in.");

            bool clearAndRecreateSnapshots = request.Snapshots.ClearBeforeAndCreateAfter && SnapshotPolicy.HasMutatingWork(request);
            if (clearAndRecreateSnapshots)
            {
                if (request.Preview)
                {
                    AddWarnings([$"Preview notice: Existing Volume Shadow Copies on {volumeInfo.Root} will be cleared before execution, and a fresh snapshot will be created afterward. No snapshots were modified during preview."]);
                }
                else
                {
                    state = JobState.Running;
                    progress = 0;
                    message = $"Clearing Volume Shadow Copies on {volumeInfo.Root} before optimization";
                    Publish(true);
                    var clearResult = clearSnapshots(volumeInfo.Root, token);
                    volumeInfo = volumeInfo with { Snapshots = clearResult.Snapshots };
                    clearedSnapshotsBeforeRun = true;
                    AddWarnings([clearResult.Message]);
                    state = JobState.Scanning;
                    progress = 0;
                    message = "Preparing analysis after clearing snapshots";
                    Publish(true);
                }
            }

            if (volumeInfo.Snapshots is { HasSnapshots: true } detectedSnapshots)
            {
                AddWarnings([SnapshotPolicy.FormatWarning(volumeInfo.Root, detectedSnapshots)]);
                string? snapshotBlock = SnapshotPolicy.CheckExecutionPolicy(request, volumeInfo);
                if (snapshotBlock != null)
                {
                    if (!request.Preview) throw new InvalidOperationException(snapshotBlock);
                    if (!clearAndRecreateSnapshots) AddWarnings(["Preview notice: " + snapshotBlock]);
                }
                else if (SnapshotPolicy.IsProtectionActive(request, volumeInfo))
                {
                    AddWarnings([SnapshotPolicy.FormatProtectionActiveWarning(request, volumeInfo)]);
                }
            }
            else if (volumeInfo.Snapshots is { State: SnapshotDetectionState.Unknown } unknownSnapshots)
            {
                AddWarnings([SnapshotPolicy.FormatWarning(volumeInfo.Root, unknownSnapshots)]);
            }
            if (request.CompressionTargets.Length > 0 && compressionSupported)
            {
                state = request.Preview ? JobState.Planning : JobState.Running;
                message = request.Preview ? "Inspecting compression targets before analysis" : "Applying compression targets before analysis";
                Publish(true);
                compression = runCompression(request, volume.Info, item =>
                {
                    compressionProgress = item;
                    message = item.Path == null ? item.Status : $"{item.Status} · {item.Path}";
                    Publish(item.Path != null && item.Status != "Finding compression candidates");
                }, Checkpoint, token);
                compressionProgress = compressionProgress with
                {
                    Status = compression.FilesMatched == 0 ? "No matching compression targets" :
                        request.Preview ? "Compression preview complete" : "Compression complete",
                    Path = null,
                    FilesTotal = compression.FilesMatched,
                    FilesProcessed = compression.FilesMatched,
                    FilesWaiting = 0,
                    FilesChanged = compression.FilesChanged,
                    FilesSkipped = compression.FilesSkipped,
                    FilesFailed = compression.FilesFailed,
                    BytesProcessed = compressionProgress.BytesTotal,
                    BytesWaiting = 0,
                    BytesSaved = compression.BytesSaved
                };
                AddWarnings(compression.Warnings);
                string summary = request.Preview
                    ? $"Compression preview matched {compression.FilesMatched:N0} files; no compression changes were made."
                    : $"Compression processed {compression.FilesMatched:N0} files before analysis: {compression.FilesChanged:N0} changed, {compression.FilesSkipped:N0} already compliant or skipped, {compression.FilesFailed:N0} could not be changed (file data is unaffected).";
                AddWarnings([summary]);
                state = JobState.Scanning; progress = 0; message = "Preparing analysis after compression"; Publish(true);
            }
            else if (request.CompressionTargets.Length > 0)
            {
                compressionProgress = compressionProgress with
                {
                    Status = "Skipped · compression requires NTFS",
                    Path = null,
                    FilesWaiting = 0,
                    BytesWaiting = 0
                };
                AddWarnings([$"{volume.Info.Root} uses {volume.Info.FileSystem}. Configured compression targets were skipped; {request.Operation} remains available without compression."]);
                message = $"Compression skipped on {volume.Info.FileSystem}; preparing analysis";
                Publish(true);
            }
            if (request.DeduplicateBeforeDefrag && deduplicationSupported)
            {
                state = request.Preview ? JobState.Planning : JobState.Running;
                progress = 0;
                message = request.Preview ? "Inspecting ReFS clusters for deduplication before analysis" : "Deduplicating ReFS clusters before analysis";
                Publish(true);
                deduplication = runDeduplication(request, volume.Info, stats =>
                {
                    deduplicationStats = stats;
                    progress = stats.Progress;
                    message = FormatDeduplicationProgress(stats);
                    Publish();
                }, Checkpoint, token);
                deduplicationStats = deduplication.Statistics;
                AddWarnings(deduplication.Warnings);
                var s = deduplication.Statistics;
                string dedupeSummary = request.Preview
                    ? $"Deduplication preview scanned {s.ClustersScanned:N0} clusters across {s.FilesProcessed:N0} files: {s.ClustersDeduplicated:N0} clusters ({Format.Bytes(s.BytesSaved)}) would be deduplicated; {s.HashCollisions:N0} hash mismatches."
                    : $"Deduplication scanned {s.ClustersScanned:N0} clusters across {s.FilesProcessed:N0} files: {s.ClustersDeduplicated:N0} clusters deduplicated ({Format.Bytes(s.BytesSaved)} saved) at {Format.Bytes((long)s.BytesPerSecond)}/s, {s.ClustersPerSecond:N0} clusters/s, {s.FilesPerSecond:N1} files/s; {s.HashCollisions:N0} hash mismatches.";
                AddWarnings([dedupeSummary]);
                state = JobState.Scanning; progress = 0; message = "Preparing analysis after deduplication"; Publish(true);
            }
            else if (request.DeduplicateBeforeDefrag)
            {
                deduplicationStats = DeduplicationStatistics.NotConfigured with
                {
                    Status = "Skipped · deduplication requires ReFS",
                    VerifiedByteByByte = request.VerifyDeduplicationMatches
                };
                AddWarnings([$"{volume.Info.Root} uses {volume.Info.FileSystem}. Deduplication pre-step was skipped because block-cloning deduplication requires ReFS; {request.Operation} continues without deduplication."]);
                message = $"Deduplication skipped on {volume.Info.FileSystem}; preparing analysis";
                Publish(true);
            }
            layout = ScanVolume();
            UpdateConditionMetrics();
            layoutIndexDirty = true;
            if (layout != null)
            {
                warnings.AddRange(layout.Warnings);
                int frag = 0;
                for (int i = 0; i < layout.Table.Count; i++)
                    if (layout.Table[i].Fragmented) frag++;
                initialFragmentedFiles = frag;
                SaveLayoutIndex();
            }
            Publish(true);
            if (request.Operation == Operation.Analyze) { state = layout!.Complete && compression.FilesFailed == 0 && (deduplicationStats?.FilesFailed ?? 0) == 0 ? JobState.Completed : JobState.Partial; message = CompressionSummary() + DeduplicationSummary() + (layout.Complete ? "Analysis complete. " : "Analysis complete; file coverage is partial. ") + ScopeSummary(); progress = 1; totalProgress = 1; CreatePostJobSnapshotIfRequested(); return; }
            if (external || request.Operation == Operation.ZeroFreeSpace)
            {
                if (request.Preview) { state = JobState.Completed; progress = 1; message = external
                    ? $"Maintenance preview: defrag.exe {volume.Info.Root[..2]} {maintenanceFlag} /U /V. Whole volume; availability is determined by Windows at execution. No storage changes submitted."
                    : "Maintenance preview ready; no storage changes submitted"; return; }
                state = JobState.Running; progress = 0; message = "Windows maintenance; progress is indeterminate"; Publish(true);
                if (request.Operation == Operation.ZeroFreeSpace)
                    moved = VirtualDiskPreparation.Zero(request, volume!.Info, b => { Pace(b - moved); moved = b; Publish(); }, Checkpoint, token);
                else runMaintenance(request, volume!.Info, line =>
                {
                    store.AppendMaintenanceLog(request.Id, line);
                    message = line; Publish();
                }, ExternalCheckpoint, token);
                state = JobState.Scanning; progress = 0; scanWork = null;
                ReleaseLayoutForRescan();
                layout = ScanVolume();
                UpdateConditionMetrics();
                layoutIndexDirty = true;
                if (layout != null) AddWarnings(layout.Warnings);
                state = layout?.Complete == true && compression.FilesFailed == 0 ? JobState.Completed : JobState.Partial; progress = 1; totalProgress = 1;
                message = CompressionSummary() + (layout == null ? "Windows maintenance completed; allocation map unavailable (see warnings)"
                    : layout.Complete ? "Maintenance completed; allocation map refreshed" : "Windows maintenance completed; allocation map refreshed, file coverage is partial");
                CreatePostJobSnapshotIfRequested();
                return;
            }
            if (layout == null) throw new IOException("The allocation layout is unavailable.");
            var defragger = resolveDefragger(volume.FileSystem);
            if (!defragger.Supports(volume.FileSystem, request.Operation))
                throw new NotSupportedException($"{request.Operation} is not supported by the {volume.Info.FileSystem} defragger.");
            var rules = PathRules.ForJob(request);
            var defragContext = new DefragContext(
                volume,
                request,
                rules,
                () => layout!,
                map,
                ScopeSummary(),
                compression.FilesFailed > 0,
                Checkpoint,
                () => pacing.Restart(),
                Pace,
                (phase, move, detail) => store.Journal(request.Id, new(DateTimeOffset.UtcNow, phase, move, detail)),
                (warning, max) => { if (warnings.Count < max) warnings.Add(warning); },
                AddWarnings,
                (nextState, nextProgress, nextMessage, force) =>
                {
                    state = nextState;
                    progress = nextProgress;
                    if (nextMessage != null) message = nextMessage;
                    Publish(force);
                },
                (nextProgress, nextMessage, force) =>
                {
                    if (nextProgress.HasValue) progress = nextProgress.Value;
                    if (nextMessage != null) message = nextMessage;
                    Publish(force);
                },
                value => totalProgress = value,
                value => estimatedMoveBytes = value,
                work => planningWork = work,
                work => executionWork = work,
                work => scanWork = work,
                (batchPlannedBytes, batchPlannedMoves, considered, blocked) =>
                {
                    plannedBytes += batchPlannedBytes;
                    plannedMoves += batchPlannedMoves;
                    filesConsidered = Math.Max(filesConsidered, considered);
                    filesBlocked = blocked;
                },
                () => attemptedMoves++,
                (moveBytes, verified) =>
                {
                    moved += moveBytes;
                    completedMoves++;
                    if (verified) verifiedMoves++;
                },
                () => failedMoves++,
                () => layoutIndexDirty = true,
                SaveLayoutIndex,
                onlyIfDue => { if (!onlyIfDue || clock.ElapsedMilliseconds - lastPublish >= 1000) MapAggregator.Build(layout!, map); },
                Publish,
                refreshToken =>
                {
                    layout = layout! with { Bitmap = volume.ReadBitmap(request, Checkpoint, refreshToken) };
                    layoutIndexDirty = true;
                    MapAggregator.Build(layout, map);
                    SaveLayoutIndex();
                    return layout;
                },
                _ =>
                {
                    ReleaseLayoutForRescan();
                    layout = BuildMap(ReadScan());
                    UpdateConditionMetrics();
                    layoutIndexDirty = true;
                    AddWarnings(layout.Warnings);
                    return layout;
                });
            var result = defragger.Defragment(defragContext, token);
            state = !request.Preview && result.State == JobState.Completed && compression.FilesFailed > 0 ? JobState.Partial : result.State;
            progress = result.Progress;
            if (result.TotalProgress.HasValue) totalProgress = result.TotalProgress.Value;
            message = (request.Preview ? "" : CompressionSummary()) + result.Message;
            CreatePostJobSnapshotIfRequested();

            void CreatePostJobSnapshotIfRequested()
            {
                if (!clearedSnapshotsBeforeRun || request.Preview || state is not (JobState.Completed or JobState.Partial))
                    return;
                string completionMessage = message;
                JobState completionState = state;
                state = JobState.Running;
                progress = 0.99;
                message = $"Creating a new Volume Shadow Copy on {volumeInfo!.Root}";
                Publish(true);
                try
                {
                    var created = createSnapshot(volumeInfo.Root, token);
                    volumeInfo = volumeInfo with { Snapshots = created.Snapshots };
                    AddWarnings([created.Message]);
                    state = completionState;
                    progress = 1;
                    totalProgress = 1;
                    message = string.IsNullOrWhiteSpace(completionMessage)
                        ? created.Message
                        : completionMessage.TrimEnd() + " " + created.Message;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    AddWarnings([$"Optimization finished, but creating a post-job Volume Shadow Copy failed: {e.Message}"]);
                    state = JobState.Partial;
                    progress = 1;
                    totalProgress = 1;
                    message = string.IsNullOrWhiteSpace(completionMessage)
                        ? $"Post-job snapshot creation failed: {e.Message}"
                        : completionMessage.TrimEnd() + $" Post-job snapshot creation failed: {e.Message}";
                }
            }

            VolumeLayout? ScanVolume()
            {
                try { return InspectCompression(ReadScan()); }
                catch (Exception e) when (external && volume.FileSystem.UsesDirectoryScan &&
                    e is IOException or Win32Exception or UnauthorizedAccessException)
                {
                    compressionInventory = CompressionInventoryResult.Empty;
                    AddWarnings([$"{volume.Info.FileSystem} allocation analysis unavailable: {e.Message}. Windows maintenance can run independently of the allocation scan."]);
                    return null;
                }
            }
            VolumeLayout ReadScan()
            {
                scanMap = null;
                var observed = volume.Scan(request, ScanProgress, Checkpoint, token, p => scanWork = p, update =>
                {
                    bool first = scanMap == null;
                    scanMap ??= new ScanMapBuilder(update.TotalClusters, map);
                    scanMap.Apply(update);
                    Publish(first);
                });
                return volumeInfo != null && !Equals(observed.Volume.Snapshots, volumeInfo.Snapshots)
                    ? observed with { Volume = observed.Volume with { Snapshots = volumeInfo.Snapshots } }
                    : observed;
            }
            VolumeLayout InspectCompression(VolumeLayout observed)
            {
                BuildMap(observed);
                if (compressionObservedAt.HasValue) return observed;
                if (request.CompressionTargets.Length == 0) return observed;
                if (!volume.FileSystem.SupportsCompression)
                {
                    compressionInventory = CompressionInventoryResult.Empty;
                    return observed;
                }
                message = "Inspecting compressed files"; progress = 0;
                scanWork = new(message, 0, 0, "files", ActiveWorkers: 1, PeakWorkers: 1);
                Publish(true);
                compressionInventory = readCompressionInventory != null
                    ? readCompressionInventory(observed, InventoryCheckpoint, token)
                    : CompressionInventory.Read(observed, InventoryCheckpoint, token, p =>
                    {
                        scanWork = p; message = p.Phase;
                        progress = p.Total > 0 ? (double)p.Completed / p.Total : 0;
                        Publish(p.Completed == 0 || p.Completed == p.Total);
                    });
                AddWarnings(compressionInventory.Warnings);
                compressionObservedAt = DateTimeOffset.UtcNow;
                return observed;

                void InventoryCheckpoint() { Checkpoint(); Publish(); }
            }
            VolumeLayout BuildMap(VolumeLayout observed)
            {
                message = "Building allocation map"; progress = 0;
                scanWork = new(message, 0, 0, "streams", ActiveWorkers: 1, PeakWorkers: 1);
                Publish(true);
                MapAggregator.Build(observed, map);
                return observed;
            }
        }
        catch (OperationCanceledException e)
        {
            if (clearedSnapshotsBeforeRun) AddWarnings(["Volume Shadow Copies were cleared before this run, and no replacement snapshot was created because the job was cancelled."]);
            state = JobState.Cancelled; message = string.IsNullOrEmpty(e.Message) ? "Cancelled at a safe boundary" : e.Message;
        }
        catch (TimeoutException)
        {
            if (clearedSnapshotsBeforeRun) AddWarnings(["Volume Shadow Copies were cleared before this run, and no replacement snapshot was created because the time limit was reached."]);
            state = JobState.Partial; message = "Execution time budget reached";
        }
        catch (Exception e)
        {
            if (clearedSnapshotsBeforeRun) AddWarnings(["Volume Shadow Copies were cleared before this run, and no replacement snapshot was created because the job failed."]);
            state = JobState.Failed; message = e.Message;
            try { File.WriteAllText(Path.Combine(store.JobDirectory(request.Id), "error.txt"), e.ToString()); } catch (IOException) { }
        }
        finally
        {
            // Pipelines drain before returning, including cancellation and failure paths.
            if (scanWork != null) scanWork = scanWork with { ActiveWorkers = 0, InFlightIo = 0 };
            if (planningWork != null) planningWork = planningWork with { ActiveWorkers = 0, InFlightIo = 0 };
            if (executionWork != null) executionWork = executionWork with { ActiveWorkers = 0, InFlightIo = 0 };
            SaveLayoutIndex(); Publish(true);
        }

        void ScanProgress(double p, long count, string text) { progress = p; scannedRecords = count; message = $"{text} · {count:N0} records"; Publish(); }
        void Publish(bool force = false)
        {
            if (!force && clock.ElapsedMilliseconds - lastPublish < 1000) return;
            if (state == JobState.Completed) totalProgress = 1;
            else if (totalProgress.HasValue && estimatedMoveBytes > 0)
                totalProgress = Math.Max(totalProgress.Value, Math.Min(.99, (double)moved / estimatedMoveBytes));
            var files = layout?.Table;
            if (files != null && (!ReferenceEquals(files, summarizedFiles) || clock.ElapsedMilliseconds - lastFileSummary >= 5000 || force && state is JobState.Completed or JobState.Partial or JobState.Cancelled or JobState.Failed or JobState.Interrupted))
            {
                (fragmentedFileCount, fileSummaries) = SummarizeFiles(files);
                summarizedFiles = files;
                lastFileSummary = clock.ElapsedMilliseconds;
            }
            using var process = Process.GetCurrentProcess();
            var diagnostics = new JobDiagnostics(scanWork, planningWork, executionWork, Environment.ProcessorCount,
                process.Threads.Count, process.PrivateMemorySize64, process.TotalProcessorTime.TotalMilliseconds,
                System.Runtime.Intrinsics.X86.Avx2.IsSupported ? "AVX2 for aligned map ranges of at least 64 bytes; scalar tails" : "POPCNT / scalar bitmap counting");
            store.Save(new(request.Id, request.Volume, request.Operation, state, message, progress, moved,
                state == JobState.Scanning ? scannedRecords : layout?.RecordsScanned ?? scannedRecords, files == null ? 0 : fragmentedFileCount, files?.Count ?? 0, DateTimeOffset.UtcNow,
                layout?.ObservedAt, layout == null && scanMap == null ? null : map, files == null ? null : fileSummaries,
                warnings.ToArray(), plannedBytes, layout?.Volume.SizeBytes ?? volumeInfo?.SizeBytes ?? 0, layout?.Volume.FreeBytes ?? volumeInfo?.FreeBytes ?? 0,
                request.Resources.CpuPercent, request.Resources.MemoryMiB, request.Resources.IoMiBPerSecond,
                plannedMoves, attemptedMoves, verifiedMoves, failedMoves, filesConsidered, filesBlocked,
                initialFragmentedFiles, clock.ElapsedMilliseconds, BrokerProtocol.BuildVersion, diagnostics,
                request.MinimumFragments, streamsAtThreshold, eligibleStreamsAtThreshold, mftExtents, fragmentedDirectoryIndexes,
                directoryIndexesAtThreshold, layout?.TotalClusters ?? scanMap?.TotalClusters ?? 0, compressionProgress.FilesTotal, compressionProgress.FilesChanged,
                compressionProgress.FilesSkipped, compressionProgress.FilesFailed, compressionProgress.BytesSaved, compressionObservedAt.HasValue ? compressionInventory.Files : null,
                compressionInventory.TotalFiles, compressionInventory.TotalSize, compressionInventory.BytesSaved,
                compressionProgress.FilesProcessed, compressionProgress.FilesWaiting, compressionProgress.BytesTotal,
                compressionProgress.BytesProcessed, compressionProgress.BytesWaiting, compressionProgress.Status,
                compressionProgress.Path, totalProgress, compressionObservedAt, deduplicationStats, completedMoves,
                volumeInfo?.Snapshots));
            lastPublish = clock.ElapsedMilliseconds;
        }
        void UpdateConditionMetrics()
        {
            var table = layout?.Table;
            streamsAtThreshold = 0;
            eligibleStreamsAtThreshold = 0;
            mftExtents = 0;
            fragmentedDirectoryIndexes = 0;
            directoryIndexesAtThreshold = 0;
            if (table == null) return;
            bool supportsMft = FileSystemCapabilities.Supports(volumeInfo?.FileSystem ?? "", Operation.OptimizeMft);
            ReadOnlySpan<byte> indexAllocSuffix = ":$INDEX_ALLOCATION"u8;
            for (int i = 0; i < table.Count; i++)
            {
                ref readonly FileEntry f = ref table[i];
                int extCount = f.Extents.Count;
                if (f.Fragmented && extCount >= request.MinimumFragments)
                {
                    streamsAtThreshold++;
                    if (f.Movable && (f.Flags & (StreamFlags.Metadata | StreamFlags.Directory)) == 0)
                        eligibleStreamsAtThreshold++;
                }
                if (supportsMft && mftExtents == 0 && (f.FileId & 0xFFFFFFFFFFFF) == 0 && f.StreamName.IsEmpty)
                    mftExtents = extCount;
                if (!f.StreamName.IsEmpty && table.GetStreamNameUtf8(i).EndsWith(indexAllocSuffix))
                {
                    if (f.Fragmented) fragmentedDirectoryIndexes++;
                    if (extCount >= request.MinimumFragments) directoryIndexesAtThreshold++;
                }
            }
        }
        void Checkpoint()
        {
            JobState previous = state;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (request.MaxMinutes > 0 && clock.Elapsed.TotalMinutes >= request.MaxMinutes) throw new TimeoutException();
                string? control = store.ReadControl(request.Id);
                if (control == "cancel") throw new OperationCanceledException("Cancelled at a safe operation boundary");
                bool idle = ActivityGate.MayRun(request.Resources, out string gateReason);
                if (control != "pause" && idle)
                {
                    if (state != previous) { state = previous; Publish(true); }
                    return;
                }
                JobState nextState = control == "pause" ? JobState.Paused : JobState.WaitingForIdle;
                bool changed = state != nextState;
                state = nextState;
                message = control == "pause" ? "Paused · resume to continue" : gateReason;
                Publish(changed); Thread.Sleep(250);
            }
        }
        void ExternalCheckpoint()
        {
            token.ThrowIfCancellationRequested();
            if (request.MaxMinutes > 0 && clock.Elapsed.TotalMinutes >= request.MaxMinutes) throw new TimeoutException();
            if (store.ReadControl(request.Id) is "pause" or "cancel") throw new OperationCanceledException("External optimization stopped. Submit a new job to resume after reanalysis.");
        }
        void Pace(long bytes)
        {
            if (request.Resources.IoMiBPerSecond == 0) return;
            pacedBytes += bytes;
            double due = pacedBytes / (request.Resources.IoMiBPerSecond * 1024d * 1024);
            while (pacing.Elapsed.TotalSeconds < due) { Checkpoint(); Thread.Sleep((int)Math.Clamp((due - pacing.Elapsed.TotalSeconds) * 1000, 1, 100)); }
        }
        void ReleaseLayoutForRescan()
        {
            // A full layout may consume most of the configured process budget. It must not
            // remain live while the post-operation scan constructs its replacement.
            layout = null;
            explorer.Clear(request.Id);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        void AddWarnings(IEnumerable<string> additional)
        {
            foreach (string warning in additional)
                if (!warnings.Contains(warning, StringComparer.Ordinal)) warnings.Add(warning);
        }
        string CompressionSummary() => request.CompressionTargets.Length == 0 || request.Preview || !compressionSupported ? ""
            : $"Compression: {compression.FilesChanged:N0} changed, {compression.FilesSkipped:N0} skipped, {compression.FilesFailed:N0} unable to change (data unaffected); {Format.StorageDelta(compression.BytesSaved)}. ";
        string DeduplicationSummary() => !request.DeduplicateBeforeDefrag || !deduplicationSupported || deduplicationStats == null ? ""
            : $"Deduplication: {deduplicationStats.ClustersDeduplicated:N0} clusters ({Format.Bytes(deduplicationStats.BytesSaved)} saved), {Format.Bytes((long)deduplicationStats.BytesPerSecond)}/s, {deduplicationStats.ClustersPerSecond:N0} clusters/s, {deduplicationStats.FilesPerSecond:N1} files/s. ";
        static string FormatDeduplicationProgress(DeduplicationStatistics s) =>
            $"{s.Status} · {s.Progress * 100:0.0}% · {Format.Bytes((long)s.BytesPerSecond)}/s · {s.ClustersPerSecond:N0} clusters/s · {s.FilesPerSecond:N1} files/s · {s.ClustersDeduplicated:N0} deduped ({Format.Bytes(s.BytesSaved)} saved)" +
            (s.CurrentPath != null ? $" · {s.CurrentPath}" : "");
        string ScopeSummary() => request.SelectedPaths.Length == 0
            ? "Optimization scope: entire volume."
            : $"Optimization scope: {request.SelectedPaths.Length:N0} inclusion {(request.SelectedPaths.Length == 1 ? "rule" : "rules")}; other files are outside this job.";
        void SaveLayoutIndex()
        {
            if (!layoutIndexDirty || layout == null) return;
            try { explorer.Save(request.Id, layout); layoutIndexDirty = false; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                string warning = $"Detailed map index unavailable: {e.Message}";
                if (!warnings.Contains(warning, StringComparer.Ordinal)) warnings.Add(warning);
            }
        }
    }
}
