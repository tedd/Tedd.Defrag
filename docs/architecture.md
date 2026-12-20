# Architecture and execution contract

| Project | Responsibility |
|---|---|
| Core | Immutable requests/results, extent model, path policies, bitmap primitives |
| Ntfs | Bounds-checked read-only MFT FILE-record, attribute-list and mapping-pairs parsing |
| Windows | CsWin32-generated native APIs, handles, volume geometry/capabilities, raw scanner, retrieval pointers, moves, resource limits and activity gates |
| Planning | Augmented address-indexed free intervals, pooled scratch storage, bounded placement plans |
| Visualization | SIMD bitmap kernel, layered aggregation into caller-owned cells and shared palette |
| Maintenance | OS-managed maintenance and filesystem-owned virtual-disk preparation |
| Persistence | Durable requests, atomic status replacement with reader/writer retries, append-only flushed move records |
| Engine | Scan/plan/execute/reconcile state machine, cooperative control, budgets and verification |
| Worker | Per-user broker with desktop-exit shutdown; separately capped execution processes |
| Client | Framed current-user named-pipe protocol and worker discovery/launch |
| Update | GitHub release discovery, SHA-256 verification, safe extraction, atomic directory replacement and rollback |
| Desktop | Native MAUI controls and one map drawing surface; no filesystem mutation in the UI process |
| Cli | Tedd.TUI NuGet terminal host, command parsing, structured outputs and stable exit codes |
| Archive | Frozen scalar/linear baselines and the first planner/index implementation |
| Tests | Randomized invariants, parser validation, resource arbitration and persistence concurrency; synthetic fixtures shared with benchmarks |
| Benchmarks | BenchmarkDotNet comparisons; separate from application startup and production binaries |

The GUI and terminal submit the same `JobRequest`. The broker records intent and acquires the volume's resource set, then launches one worker per job. The process installs its memory/CPU limits before scanning. Closing the desktop application cancels its jobs, terminates execution processes that do not stop cooperatively, and then stops the broker. Terminal clients may detach while work continues.

The client performs a build handshake before submitting jobs. A broker with a different build is retired only after a matching executable has been located and the broker confirms it has no queued or active work. The client waits for the pipe to disappear and verifies the replacement build before submitting the command once. A stopping broker rejects new work. Submission commands also carry the client build, so a broker replacement between handshake and submission cannot silently run a different build. Read-only status and job controls remain available without replacing a busy broker. Ping replies identify the running build, PID, and executable; terminal reports record the executing worker build.

Development clients locate the matching worker in its own build output, while packaged distributions use their adjacent published worker. The read-only worker startup probe exercises volume discovery from the actual executable, including runtime dependency loading. Terminal job reports include state, timestamps, and error details.

Application startup discovers real volumes without starting analysis or optimization. Synthetic layouts are linked only into tests and benchmarks from `tests/Fixtures`. Requests are validated before storage access.

## Compression

Optional compression rules execute before the first NTFS MFT read. Exact file and directory rules traverse only their scope; wildcard, glob, or regular-expression rules make one volume traversal. Directory reparse points are not followed, patterns are matched against full paths, duplicate paths are processed once, excluded extension suffixes are ignored, and the last matching rule determines the target state. Jobs on non-NTFS volumes report and skip configured compression rules while continuing any analysis or maintenance operation supported by that filesystem.

The WOF file provider supplies XPRESS 4K, XPRESS 8K, XPRESS 16K and LZX. The worker queries current backing with `WofIsExternalFile`, applies a selected algorithm with `WofSetFileDataLocation`, and removes file-provider backing with `FSCTL_DELETE_EXTERNAL_BACKING` through `DeviceIoControl`. NONE also clears classic NTFS compression with `FSCTL_SET_COMPRESSION`. `GetCompressedFileSizeW` and `GetDiskFreeSpace` provide cluster-rounded allocation measurements; `GetShortPathName` is a compatibility fallback for path-based queries. `SetThreadExecutionState` prevents idle sleep only while an executing compression pass is active.

Try-all starts only from an uncompressed file. Each file tests XPRESS 4K, XPRESS 8K, XPRESS 16K and then LZX sequentially, removing intermediate backing between trials. If LZX is smallest, its final trial is retained directly; otherwise it is removed and the earlier winner is reapplied. An already compressed file is intentionally left unchanged. Different files use the resource policy's bounded compression-worker count, while progress publication and control checkpoints remain serialized. Preview performs scope enumeration without native mutation. Per-file failures are bounded in the warnings and produce a partial result while remaining targets continue. Compression rewrites are not governed by the relocation-byte pacer because each WOF operation is a synchronous, opaque filesystem request.

NTFS analysis and jobs with configured compression targets inventory compressed or reparse-backed streams through `WofIsExternalFile` and `GetCompressedFileSizeW` after their initial scan. Relocation and final reconciliation do not repeat this inventory. The snapshot records its observation time, totals for all identified compressed files, and the 500 entries with the largest byte savings. The dashboard retains the latest inspected inventory with its timestamp. Ordinary NTFS compression, WOF file-provider algorithms and WIM backing are reported distinctly. Non-filesystem reparse points and inaccessible candidates remain outside the inventory.

The current broker is an elevated desktop-user agent. It is not hardened for arbitrary users submitting work to a SYSTEM identity. Current-user pipe restrictions, bounded frames, request validation and worker-side volume/path checks reduce exposure, but a formal threat model and adversarial local IPC/storage testing are still release requirements. Persistent files inherit the profile directory's access controls. Never change the service account to SYSTEM or share the job directory.

## Scanner

Filesystem implementations reside in `FileSystems` directories: Core contains separate NTFS, ReFS and FAT capability classes; Engine contains their `IJobVolume` adapters and an explicit factory; Windows contains the filesystem-specific scanners and NTFS geometry/volume access. The shared `DirectoryScanner`, `FileSystemQueries` and `VolumeBitmap` helpers have no dependency on the NTFS volume class. Capabilities determine CLI defaults, UI methods, scan requirements and recommendation behavior. Unsupported filesystems never fall back to NTFS.

`FSCTL_GET_VOLUME_BITMAP` provides allocation independently of ownership. NTFS volume geometry is decoded through CsWin32's `NTFS_VOLUME_DATA_BUFFER`; extent bounds use `TotalClusters`, including allocated clusters. The NTFS scanner bootstraps the MFT through `FSCTL_GET_NTFS_FILE_RECORD`, resolves resident or nonresident MFT attribute-list references, validates complete MFT data runs, and reads mapped records in 1 MiB batches. Filesystem-returned records have already had their update-sequence trailers restored and use a separate read-only parser entry point. Raw records validate all trailers before restoring any bytes, using NTFS's fixed 512-byte stride regardless of the volume sector size. Failed raw validation never falls back to filesystem-record parsing. Invalid/torn records and unresolved stream extensions remain unavailable for custom movement.

ReFS and FAT use directory enumeration and `FSCTL_GET_RETRIEVAL_POINTERS` for accessible file data. Their allocation bitmap headers define their cluster address ranges; neither parses raw filesystem structures or queries NTFS geometry. File coverage is explicitly partial: directory allocation and filesystem metadata are not enumerated, nor are ReFS named streams and reparse targets. Snapshot-local file keys serve the explorer only; they are never used as native file IDs, which are 128-bit on ReFS. The UI tracks paths across these scans. Every observed ReFS/FAT stream is marked `AnalysisOnly` and cannot enter custom relocation.

The scanner is neither a filesystem driver nor an alternative write implementation. Raw NTFS access is **read only**. Active-volume metadata can change while scanning, so every candidate is treated as provisional.

ReFS and FAT maintenance delegate to `defrag.exe`: `/L` for ReTRIM, `/O` for automatic optimization and `/D` for explicit whole-volume defragmentation. ReFS additionally exposes `/K` for slab consolidation. Windows checks health and operation availability, including filesystem support for ReTRIM. Preview validates scope and constraints before returning the proposed command; execution retains Windows output in `maintenance.log`. Allocation-scan failures do not prevent ReFS/FAT maintenance, and a failed or incomplete post-scan is reported separately from maintenance completion. NTFS custom placement and zeroing never run on these filesystems.

## Planner

Free intervals live in an array-backed randomized treap augmented with the maximum free-run length in each subtree. First-fit and address lookup are expected O(log n); pathological trees are not a worst-case bound. The arrays are pooled per worker. The MFT growth zone is removed from eligible free destinations.

Defragmentation first preserves the largest feasible anchor whose remaining extents fit directly into free destinations. Otherwise it seeks a wholly free destination within the write budget. When no such range exists, fixed placements preserve feasible anchors and assign destinations to eligible blockers within the selected path and size scope. Supporting files need not meet the target fragmentation threshold. Packing can split ranges into smaller available holes. Pack and defragment uses fixed placements in current physical order: each eligible stream receives the lowest contiguous range that holds it, so smaller streams fill holes that larger ones skip. A stream with no contiguous range stays in place rather than becoming more fragmented. Ordering assigns fixed contiguous targets across free and eligible movable allocation, preserving metadata, exclusions, unknown owners, and other immovable allocation as barriers.

A batch contains at most 1,024 moves per configured queue slot, each at most 16 MiB. Destinations are free before the batch starts; vacated sources become available to subsequent batches. Direct moves to final positions precede scratch moves. Dependency cycles use a bounded scratch range selected from the cycle's smallest overlap. Correct extents require no writes. Targets remain fixed after a file failure or allocation refresh, and the final scan verifies them without restarting placement. These heuristics reduce writes without a global optimality guarantee. Execution stops when placements are satisfied, constrained, or interrupted by a budget or cancellation. Preview describes the first batch only. No exclusion-constrained move is handed to the OS optimizer.

## Drive snapshots (VSS)

Elevated workers detect Volume Shadow Copies through `Win32_ShadowCopy` and `Win32_ShadowStorage` (reporting snapshot count and diff-area usage), falling back to a read-only `IOCTL_VOLSNAP_QUERY_NAMES_OF_SNAPSHOTS` query when WMI is unavailable. Non-elevated discovery reports snapshot status as unknown rather than assuming zero snapshots; the elevated worker verifies and publishes the observed status in `JobSnapshot.Snapshots`.

Jobs carry a `SnapshotPolicy` (configurable in Desktop Settings and CLI):

- **`Protect` (default):** Allows read-only analysis/previews, targeted defragmentation (`MinimumWrite`, `FilesOnly`, `OptimizeMft`, `DirectoryIndexes`), and Windows-managed maintenance (`Automatic`, `WindowsDefrag`, `ReTrim`, `SlabConsolidate`) while active snapshots are present. High-write operations (`Pack`, `PackAndDefrag`, ordering policies, `PrepareShrink`, `ZeroFreeSpace`, NTFS compression rewrites, and ReFS deduplication) are blocked to prevent VolSnap copy-on-write diff-area growth and shadow-copy eviction. During targeted defragmentation, extents at or above the configured threshold (default 64 MiB) are preserved in place (including as anchors) and destination cluster runs are aligned to VolSnap's 16 KiB copy-on-write block boundary when cluster size is below 16 KiB.
- **`Block`:** Refuses all disk-modifying jobs on volumes with active shadow copies while keeping analysis and previews available.
- **`Allow`:** Permits all operations on snapshot-bearing volumes with warnings only.

`ExcludeSystemVolumeInformation` (enabled by default) keeps `<Drive>:\System Volume Information` out of custom relocation, NTFS compression, and ReFS deduplication without preventing Windows-managed maintenance.

Standalone snapshot management (`snapshot-status`, `snapshot-create`, `snapshot-clear`) runs through the elevated broker and refuses mutations while a job is queued or active on the same volume. Creation uses WMI `Win32_ShadowCopy.Create` (`ClientAccessible`); clearing deletes matching per-volume shadow copies via WMI with a `vssadmin.exe delete shadows /for=<drive> /all /quiet` fallback. When `ClearBeforeAndCreateAfter` is enabled on a mutating execution (disallowed in `Block` mode and never executed during `Preview` or pure `Analyze`), `JobExecutor` validates volume readiness first, clears existing shadow copies before scanning/relocation, and creates a fresh shadow copy once optimization completes (reporting `Partial` if post-job snapshot creation fails without losing optimization results). The Desktop Settings card and CLI `snapshots manager` command launch Windows System Protection (`SystemPropertiesProtection.exe`).

## Execution and recovery

For each custom move:

1. Check pause, cancellation, power/idle conditions and time budget.
2. Flush an intent record, including identity, VCN, observed source, destination and count.
3. Open by NTFS file identity; named streams are reopened with their stream suffix. Verify identity, current path, attributes, link count, selection and exclusions.
4. Requery retrieval pointers and verify the intended source range.
5. Submit `FSCTL_MOVE_FILE`. The filesystem arbitrates allocation races.
6. Requery retrieval pointers and verify the destination before recording success.
7. Update the logical model and periodically publish a bounded map snapshot.

Native failures can be ambiguous. The job records `reconcile-required`, prevents repeated attempts for every stream of the failed file identity, refreshes the allocation bitmap after the batch, and continues planning for other files. A failed bitmap refresh terminates execution rather than reusing uncertain free space. A final fresh scan reconciles the complete display model where possible. Failed moves remain visible in the final partial result; one inaccessible or changing file does not end the volume's optimization. Journals are diagnostic evidence, not an executable redo log. The broker marks interrupted jobs for reanalysis; it never replays saved LCN addresses. Cross-process volume locks and default resource locks prevent competing workers after broker failure. The optional shared-storage override depends on broker-managed per-resource counts; preserving that limit across broker crashes needs additional recovery testing.

The job object always enforces the configured CPU rate and applies committed-memory limits only when a nonzero cap is configured. With a cap, the worker refreshes the CLR memory limit after joining the job and assigns at most 60% of the process cap to its heap. Raw scanning stops at 25% of the configured cap, reserving space for path resolution and the final layout. Zero leaves memory under normal operating-system and runtime management. The worker can also use native background mode. A hard memory cap can still terminate or fail an operation; scans mark their coverage when interrupted by the memory threshold.

ReTRIM/automatic/slab operations call Windows' installed `defrag.exe` with fixed validated switches via `ProcessStartInfo.ArgumentList`. Localized output is displayed as text; success is determined from process exit and subsequent analysis. It is not converted to per-cluster activity. These operations have no exact app-controlled I/O pacing or resumable internal moves.

Virtual-disk pre-zeroing creates a uniquely named, uncompressed, non-sparse, delete-on-close temporary file through the filesystem, retaining allocations during the write phase. It retains guest free-space headroom and honors a write budget. Cancellation removes the file through handle cleanup. ReTRIM is attempted after deletion when capability is reported. Host-side reclaimed capacity remains unknown.

## Boundaries requiring further work

* Native MinimumWrite and Pack relocation have passed disposable NTFS VHD fixtures through broker dispatch, with SHA-256 and filesystem verification. Concurrent mutation, interruption, and broader storage configurations still require validation. Elevated read-only C: analysis and its memory-limited partial result have also been verified.
* BootExecute is an NT-native execution environment, not ordinary .NET. No early-boot helper is included.
* A startup task is online operation. There is no bundled WinPE environment or offline registry replacement.
* Hard-linked (more than one non-DOS name; a separate 8.3 short name is not a link), sparse/compressed/encrypted, reparse-point and ordinary extension-attribute streams are conservative non-movement cases.
* Storage Spaces, SAN, RAID and VHD backing relationships are not completely resolved. Unknown resources serialize by default; manual groups can add constraints, not establish hardware truth.
* There is no foreground-load classifier, wake trigger, multi-session activity agent, disk-latency feedback controller, or dynamic adjustment of running job limits.
* Affinity supports one processor group. CPU Sets and cache/SMT-aware core selection need hardware-specific validation.

## Native API references

* [Defragmenting files and supported streams](https://learn.microsoft.com/en-us/windows/win32/fileio/defragmenting-files)
* [FSCTL_MOVE_FILE and allocation races](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_move_file)
* [Volume allocation bitmap](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_get_volume_bitmap)
* [MFT structure](https://learn.microsoft.com/en-us/windows/win32/fileio/master-file-table)
* [WOF file-provider compression](https://learn.microsoft.com/en-us/windows/win32/api/wofapi/nf-wofapi-wofsetfiledatalocation)
* [WOF compression algorithms](https://learn.microsoft.com/en-us/windows/win32/api/wofapi/ns-wofapi-wof_file_compression_info_v1)
* [Removing external backing](https://learn.microsoft.com/en-us/windows-hardware/drivers/ifs/fsctl-delete-external-backing)
* [Typed NTFS volume geometry](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-ntfs_volume_data_buffer)
* [Update-sequence restoration and its fixed stride](https://learn.microsoft.com/en-us/windows/win32/devnotes/multi-sector-header)
* [Refreshing managed heap limits after applying a worker cap](https://learn.microsoft.com/en-us/dotnet/api/system.gc.refreshmemorylimit)
* [Job-object CPU rate controls](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_cpu_rate_control_information)
* [Job-object committed-memory limits](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_extended_limit_information)
