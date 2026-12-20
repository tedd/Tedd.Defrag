using Tedd.Defrag.Core;

namespace Tedd.Defrag.Tests.FakeDrive;

/// <summary>
/// Procedural and fluent builder for constructing realistic fragmented <see cref="FakeDrive"/> instances
/// covering NTFS, FAT32, ReFS, Swiss-cheese free space, nearly-full volumes, large multi-chunk files,
/// system/metadata barriers, and locked/failing files.
/// </summary>
public sealed class FakeDriveBuilder
{
    private static readonly string[] DefaultFolders = ["Projects", "Media", "Documents", "Games", "Archives", "Logs", "Build"];
    private static readonly string[] DefaultExtensions = [".bin", ".dat", ".pak", ".log", ".mp4", ".dll", ".iso", ".txt"];

    private readonly FakeDrive _drive;
    private readonly bool[] _used;
    private ulong _nextFileId = 32;

    public FakeDriveBuilder(
        long totalClusters,
        int bytesPerCluster = 4096,
        string fileSystem = "NTFS",
        string root = @"V:\",
        ClusterRange mftZone = default,
        bool? seekPenalty = true,
        bool? trimEnabled = false,
        bool? completeScan = null,
        long payloadSeed = 0x5EED_CAFE)
    {
        _drive = new FakeDrive(totalClusters, bytesPerCluster, fileSystem, root, mftZone, seekPenalty, trimEnabled, completeScan, payloadSeed);
        _used = new bool[totalClusters];
        if (mftZone.Length > 0)
            MarkReserved(mftZone.Start, mftZone.Length);
    }

    public FakeDrive Drive => _drive;

    public FakeDriveBuilder WithMft(Extent[] extents)
    {
        MarkExtentsUsed(extents);
        _drive.AddFile(0, $"{_drive.Info.Root}$MFT", extents, StreamFlags.Metadata);
        return this;
    }

    public FakeDriveBuilder WithDirectoryIndex(string folderPath, Extent[] extents)
    {
        MarkExtentsUsed(extents);
        _drive.AddFile(_nextFileId++, folderPath, extents, StreamFlags.Directory, streamName: ":$I30:$INDEX_ALLOCATION");
        return this;
    }

    public FakeDriveBuilder WithBarrier(long startLcn, long length)
    {
        MarkReserved(startLcn, length);
        _drive.AddUnownedBarrier(startLcn, length);
        return this;
    }

    public FakeDriveBuilder WithRandomBarriers(int seed, double density, long minLcn = 0, long maxLcn = -1)
    {
        var random = new Random(seed);
        long limit = maxLcn < 0 ? _drive.TotalClusters : Math.Min(_drive.TotalClusters, maxLcn);
        for (long lcn = Math.Max(0, minLcn); lcn < limit; lcn++)
        {
            if (_used[lcn]) continue;
            if (random.NextDouble() < density)
            {
                _used[lcn] = true;
                _drive.AddUnownedBarrier(lcn, 1);
            }
        }
        return this;
    }

    public FakeDriveBuilder WithFile(
        string relativePath,
        Extent[] extents,
        StreamFlags flags = StreamFlags.None,
        string streamName = "",
        long? sizeBytes = null,
        long createdUtcTicks = 0,
        long modifiedUtcTicks = 0,
        uint hardLinkCount = 1,
        uint win32Attributes = 0,
        bool sharedExtents = false,
        FakeFileFailurePolicy failurePolicy = FakeFileFailurePolicy.None,
        int succeedMovesBeforeFailure = 0,
        ulong? explicitFileId = null)
    {
        MarkExtentsUsed(extents);
        string fullPath = relativePath.StartsWith(_drive.Info.Root, StringComparison.OrdinalIgnoreCase)
            ? relativePath
            : _drive.Info.Root + relativePath.TrimStart('\\');
        ulong id = explicitFileId ?? _nextFileId++;
        _drive.AddFile(id, fullPath, extents, flags, streamName, sizeBytes, createdUtcTicks, modifiedUtcTicks,
            hardLinkCount, win32Attributes, sharedExtents, failurePolicy, succeedMovesBeforeFailure);
        return this;
    }

    /// <summary>
    /// Populates the drive with realistic scattered/fragmented files using deterministic pseudo-random placement.
    /// Files are interleaved with free gaps to create genuine multi-extent fragmentation across the disk.
    /// </summary>
    public FakeDriveBuilder PopulateFragmentedFiles(
        int fileCount,
        int seed,
        int minClusters = 2,
        int maxClusters = 24,
        int minFragments = 2,
        int maxFragments = 6,
        double fragmentedFraction = 0.75,
        long startLcn = 0,
        long endLcn = -1,
        int gapMin = 1,
        int gapMax = 8)
    {
        var random = new Random(seed);
        long limit = endLcn < 0 ? _drive.TotalClusters : Math.Min(_drive.TotalClusters, endLcn);

        // Pre-plan file specs so fragments of different files can be interleaved naturally.
        var specs = new List<(string Path, long Created, long Modified, List<long> PieceLengths)>(fileCount);
        var baseTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        for (int i = 0; i < fileCount; i++)
        {
            int totalClusters = random.Next(minClusters, maxClusters + 1);
            bool isFragmented = random.NextDouble() < fragmentedFraction && totalClusters >= 2;
            int pieces = isFragmented ? Math.Min(totalClusters, random.Next(minFragments, maxFragments + 1)) : 1;
            var pieceLengths = SplitClusters(totalClusters, pieces, random);

            string folder = DefaultFolders[random.Next(DefaultFolders.Length)];
            string ext = DefaultExtensions[random.Next(DefaultExtensions.Length)];
            string path = $"{_drive.Info.Root}{folder}\\item-{i:00000}{ext}";
            long created = baseTime + random.Next(0, 365 * 24) * TimeSpan.TicksPerHour;
            long modified = created + random.Next(0, 60 * 24) * TimeSpan.TicksPerHour;
            specs.Add((path, created, modified, pieceLengths));
        }

        // Interleave piece allocations across files so extents are genuinely scattered across LCNs.
        var fileExtents = new List<Extent>[fileCount];
        var fileVcns = new long[fileCount];
        for (int i = 0; i < fileCount; i++) fileExtents[i] = [];

        int maxPieces = specs.Max(s => s.PieceLengths.Count);
        long cursor = Math.Max(0, startLcn);

        for (int round = 0; round < maxPieces; round++)
        {
            var indices = Enumerable.Range(0, fileCount).OrderBy(_ => random.Next()).ToArray();
            foreach (int i in indices)
            {
                if (round >= specs[i].PieceLengths.Count) continue;
                long len = specs[i].PieceLengths[round];
                int gap = gapMax >= gapMin ? random.Next(gapMin, gapMax + 1) : 0;
                cursor += gap;
                long lcn = FindAndClaimFreeRun(ref cursor, len, startLcn, limit);
                if (lcn < 0)
                {
                    // Wrap once from startLcn to find any remaining free hole.
                    cursor = Math.Max(0, startLcn);
                    lcn = FindAndClaimFreeRun(ref cursor, len, startLcn, limit);
                    if (lcn < 0) continue; // Volume is full for this piece.
                }
                fileExtents[i].Add(new Extent(fileVcns[i], lcn, len));
                fileVcns[i] += len;
            }
        }

        for (int i = 0; i < fileCount; i++)
        {
            if (fileExtents[i].Count == 0) continue;
            var merged = CoalesceExtents(fileExtents[i]);
            _drive.AddFile(_nextFileId++, specs[i].Path, merged, StreamFlags.None, "",
                sizeBytes: null, createdUtcTicks: specs[i].Created, modifiedUtcTicks: specs[i].Modified);
        }

        return this;
    }

    /// <summary>
    /// Creates a "Swiss-cheese" volume where free space is broken into tiny gaps smaller than
    /// the fragmented files, forcing MinimumWrite / FilesOnly to relocate contiguous blocker files.
    /// </summary>
    public FakeDriveBuilder PopulateSwissCheeseVolume(
        int fragmentedFileCount,
        int fragmentedFileClusters,
        int fragmentedFilePieces,
        int contiguousBlockerClusters,
        int freeGapClusters,
        int seed)
    {
        var random = new Random(seed);
        var fragExtents = Enumerable.Range(0, fragmentedFileCount).Select(_ => new List<Extent>()).ToArray();
        var fragVcns = new long[fragmentedFileCount];

        long cursor = 0;
        long pieceLen = Math.Max(1, fragmentedFileClusters / fragmentedFilePieces);
        int blockerIndex = 0;

        // Lay out: [frag piece] [contiguous blocker] [small free gap] repeating...
        for (int round = 0; round < fragmentedFilePieces; round++)
        {
            for (int f = 0; f < fragmentedFileCount; f++)
            {
                long len = round == fragmentedFilePieces - 1
                    ? fragmentedFileClusters - fragVcns[f]
                    : pieceLen;
                if (len <= 0) continue;

                long lcn = FindAndClaimFreeRun(ref cursor, len, 0, _drive.TotalClusters);
                if (lcn < 0) throw new InvalidOperationException("Swiss-cheese fixture ran out of space.");
                fragExtents[f].Add(new Extent(fragVcns[f], lcn, len));
                fragVcns[f] += len;

                // Place a contiguous blocker right after the fragment so anchor-extension is blocked too.
                long blockerLcn = FindAndClaimFreeRun(ref cursor, contiguousBlockerClusters, 0, _drive.TotalClusters);
                if (blockerLcn >= 0)
                {
                    _drive.AddFile(_nextFileId++, $"{_drive.Info.Root}Blockers\\blocker-{blockerIndex++:0000}.dat",
                        [new Extent(0, blockerLcn, contiguousBlockerClusters)]);
                }

                // Leave a small free gap (strictly smaller than fragmentedFileClusters!)
                cursor += freeGapClusters;
            }
        }

        // Fill remaining tail with alternating blockers + small free gaps so no whole-file free range exists anywhere.
        while (cursor + contiguousBlockerClusters < _drive.TotalClusters)
        {
            long blockerLcn = FindAndClaimFreeRun(ref cursor, contiguousBlockerClusters, 0, _drive.TotalClusters);
            if (blockerLcn < 0) break;
            _drive.AddFile(_nextFileId++, $"{_drive.Info.Root}Blockers\\tail-{blockerIndex++:0000}.dat",
                [new Extent(0, blockerLcn, contiguousBlockerClusters)]);
            cursor += freeGapClusters;
        }

        for (int f = 0; f < fragmentedFileCount; f++)
        {
            var merged = CoalesceExtents(fragExtents[f]);
            _drive.AddFile(_nextFileId++, $"{_drive.Info.Root}Fragmented\\frag-{f:0000}.bin", merged);
        }

        return this;
    }

    /// <summary>
    /// Creates a tightly packed / nearly-full volume (e.g. 95% full) with barriers and randomly scattered files.
    /// </summary>
    public FakeDriveBuilder PopulateNearlyFullDrive(
        double fillRatio,
        double barrierDensity,
        int minFileClusters,
        int maxFileClusters,
        int seed)
    {
        var random = new Random(seed);
        WithRandomBarriers(seed ^ 0x1234, barrierDensity);

        var open = new List<long>();
        for (long lcn = 0; lcn < _drive.TotalClusters; lcn++)
            if (!_used[lcn]) open.Add(lcn);

        // Shuffle open clusters to maximize fragmentation and out-of-order layout.
        for (int i = open.Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (open[i], open[j]) = (open[j], open[i]);
        }

        int targetAllocated = (int)(open.Count * Math.Clamp(fillRatio, 0.1, 0.99));
        int next = 0;
        int fileNum = 0;
        var baseTime = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        while (next < targetAllocated)
        {
            int size = Math.Min(targetAllocated - next, random.Next(minFileClusters, maxFileClusters + 1));
            if (size <= 0) break;
            var raw = new List<Extent>(size);
            for (int vcn = 0; vcn < size; vcn++)
            {
                long lcn = open[next++];
                _used[lcn] = true;
                raw.Add(new Extent(vcn, lcn, 1));
            }
            var merged = CoalesceExtents(raw);
            string folder = DefaultFolders[fileNum % DefaultFolders.Length];
            string ext = DefaultExtensions[fileNum % DefaultExtensions.Length];
            long created = baseTime + random.Next(0, 10000) * TimeSpan.TicksPerMinute;
            _drive.AddFile(_nextFileId++, $"{_drive.Info.Root}{folder}\\dense-{fileNum:00000}{ext}",
                merged, createdUtcTicks: created, modifiedUtcTicks: created + TimeSpan.TicksPerHour);
            fileNum++;
        }

        return this;
    }

    /// <summary>
    /// Applies a failure policy to <paramref name="count"/> deterministically chosen movable files on the drive.
    /// </summary>
    public FakeDriveBuilder ApplyFailurePolicyToFiles(int count, FakeFileFailurePolicy policy, int seed, int succeedMovesBeforeFailure = 0, bool fragmentedOnly = false)
    {
        var random = new Random(seed);
        var candidates = _drive.Files
            .Where(f => f.IsOrdinaryMovableData && f.FailurePolicy == FakeFileFailurePolicy.None && (!fragmentedOnly || f.Extents.Count > 1))
            .ToList();
        for (int i = candidates.Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (candidates[i], candidates[j]) = (candidates[j], candidates[i]);
        }
        int applied = Math.Min(count, candidates.Count);
        for (int i = 0; i < applied; i++)
        {
            candidates[i].FailurePolicy = policy;
            candidates[i].SucceedMovesBeforeFailure = succeedMovesBeforeFailure;
        }
        return this;
    }

    /// <summary>
    /// Adds a realistic mix of immovable NTFS system/special files (compressed, sparse, encrypted, reparse, hard-linked, ADS).
    /// </summary>
    public FakeDriveBuilder AddMixedImmovableFiles(int seed)
    {
        var random = new Random(seed);
        long cursor = 0;

        void TryAddSpecial(string name, StreamFlags flags, uint attrs = 0, uint links = 1, string stream = "", bool shared = false)
        {
            long lcn = FindAndClaimFreeRun(ref cursor, 4, 0, _drive.TotalClusters);
            if (lcn < 0) return;
            _drive.AddFile(_nextFileId++, $"{_drive.Info.Root}System\\{name}", [new Extent(0, lcn, 4)],
                flags: flags, streamName: stream, hardLinkCount: links, win32Attributes: attrs, sharedExtents: shared);
            cursor += 3;
        }

        TryAddSpecial("compressed.dat", StreamFlags.Compressed, attrs: 0x800);
        TryAddSpecial("encrypted.dat", StreamFlags.Encrypted, attrs: 0x4000);
        TryAddSpecial("reparse.lnk", StreamFlags.ReparsePoint, attrs: 0x400);
        TryAddSpecial("hardlink.dll", StreamFlags.HardLinked, links: 2);
        TryAddSpecial("excluded.sys", StreamFlags.Excluded);

        // Sparse file with a hole
        long s1 = FindAndClaimFreeRun(ref cursor, 2, 0, _drive.TotalClusters);
        long s2 = FindAndClaimFreeRun(ref cursor, 2, 0, _drive.TotalClusters);
        if (s1 >= 0 && s2 >= 0)
        {
            _drive.AddFile(_nextFileId++, $"{_drive.Info.Root}System\\sparse.vhdx",
                [new Extent(0, s1, 2), new Extent(2, -1, 4), new Extent(6, s2, 2)],
                flags: StreamFlags.Sparse, win32Attributes: 0x200);
        }

        if (_drive.FileSystem is Core.FileSystems.RefsFileSystem)
            TryAddSpecial("cloned.vhdx", StreamFlags.None, shared: true);

        return this;
    }

    public FakeDrive Build() => _drive;

    private void MarkReserved(long start, long length)
    {
        for (long lcn = start; lcn < start + length; lcn++)
            _used[lcn] = true;
    }

    private void MarkExtentsUsed(Extent[] extents)
    {
        foreach (var e in extents)
        {
            if (e.IsSparse) continue;
            MarkReserved(e.Lcn, e.Length);
        }
    }

    private long FindAndClaimFreeRun(ref long cursor, long length, long minLcn, long limit)
    {
        long runStart = -1;
        for (long lcn = Math.Max(minLcn, cursor); lcn < limit; lcn++)
        {
            if (!_used[lcn])
            {
                if (runStart < 0) runStart = lcn;
                if (lcn - runStart + 1 == length)
                {
                    for (long k = runStart; k < runStart + length; k++) _used[k] = true;
                    cursor = runStart + length;
                    return runStart;
                }
            }
            else runStart = -1;
        }
        return -1;
    }

    private static List<long> SplitClusters(int total, int pieces, Random random)
    {
        var result = new List<long>(pieces);
        int remaining = total;
        for (int p = 0; p < pieces; p++)
        {
            if (p == pieces - 1)
            {
                result.Add(remaining);
            }
            else
            {
                int maxForPiece = remaining - (pieces - p - 1);
                int avg = Math.Max(1, remaining / (pieces - p));
                int len = Math.Clamp(random.Next(1, Math.Min(maxForPiece, avg * 2) + 1), 1, maxForPiece);
                result.Add(len);
                remaining -= len;
            }
        }
        return result;
    }

    private static Extent[] CoalesceExtents(List<Extent> raw)
    {
        var merged = new List<Extent>(raw.Count);
        foreach (var e in raw)
        {
            if (merged.Count > 0 && !e.IsSparse && !merged[^1].IsSparse &&
                merged[^1].End == e.Lcn && merged[^1].Vcn + merged[^1].Length == e.Vcn)
            {
                merged[^1] = merged[^1] with { Length = merged[^1].Length + e.Length };
            }
            else merged.Add(e);
        }
        return merged.ToArray();
    }
}
