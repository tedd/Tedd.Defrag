using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Tedd.Defrag.Core;
using Tedd.Defrag.Ntfs;
using Tedd.Defrag.Persistence;
using Tedd.Defrag.Windows;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class CompressionTests
{
    [Fact]
    public void SupportedModesAreExposedInUiOrder()
    {
        Assert.Equal(
            [CompressionMode.None, CompressionMode.Xpress4K, CompressionMode.Xpress8K,
                CompressionMode.Xpress16K, CompressionMode.Lzx, CompressionMode.Smallest],
            CompressionModes.Supported);
    }

    [Fact]
    public void CompressionTargetsRoundTripThroughJobPersistence()
    {
        var request = new JobRequest
        {
            Volume = "V:\\",
            CompressionTargets = [new(new(@"V:\Data\**\*.dll", PathRuleKind.Glob), CompressionMode.Xpress16K)],
            CompressionExcludedExtensions = [".zip", ".jpg"]
        };

        string json = JsonSerializer.Serialize(request, JobStore.Json);
        var restored = Assert.IsType<JobRequest>(JsonSerializer.Deserialize<JobRequest>(json, JobStore.Json));

        Assert.Equal(request.CompressionTargets, restored.CompressionTargets);
        Assert.Equal(request.CompressionExcludedExtensions, restored.CompressionExcludedExtensions);
        restored.Validate();
    }

    [Fact]
    public void CommonCompressedFileTypesAreExcludedByDefaultAndCustomListsNormalize()
    {
        var request = new JobRequest { Volume = "V:\\" };
        string[] parsed = CompressionFileTypes.ParseList("JPG, *.tar.gz; .jpg");

        Assert.Contains(".zip", request.CompressionExcludedExtensions);
        Assert.Contains(".mp4", request.CompressionExcludedExtensions);
        Assert.Equal([".jpg", ".tar.gz"], parsed);
        Assert.True(NtfsCompression.IsFileTypeExcluded(@"V:\Data\ARCHIVE.TAR.GZ", parsed));
        Assert.False(NtfsCompression.IsFileTypeExcluded(@"V:\Data\archive.tar", parsed));
    }

    [Fact]
    public void CompressionInventoryReportsTypeSizeSavingsAndTotals()
    {
        var info = new VolumeInfo("test", "V:\\", "fixture", "NTFS", 4096, 0, 4096, true, false, [], "fixture");
        var files = new[]
        {
            new FileLayout(32, @"V:\xpress.dll", "", StreamFlags.ReparsePoint, 1000, 0, 0, []),
            new FileLayout(33, @"V:\classic.dat", "", StreamFlags.Compressed, 2000, 0, 0, []),
            new FileLayout(34, @"V:\plain.txt", "", 0, 3000, 0, 0, [])
        };
        var layout = new VolumeLayout(info, 1, [0], files, DateTimeOffset.UtcNow, 3, 0, true, []);
        var states = new Dictionary<string, CompressionFileState>(StringComparer.OrdinalIgnoreCase)
        {
            [files[0].Path] = new(true, NativeCompressionPlatform.WofProviderFile,
                NativeCompressionPlatform.Algorithm(CompressionMode.Xpress8K), false),
            [files[1].Path] = new(false, 0, 0, true)
        };
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            [files[0].Path] = 400,
            [files[1].Path] = 1500
        };

        var result = CompressionInventory.Read(layout, path => states[path], path => sizes[path], () => { }, default);

        Assert.Equal(2, result.TotalFiles);
        Assert.Equal(3000, result.TotalSize);
        Assert.Equal(1100, result.BytesSaved);
        Assert.Equal("XPRESS 8K", result.Files[0].CompressionType);
        Assert.Equal("NTFS", result.Files[1].CompressionType);
        Assert.Equal(600, result.Files[0].BytesSaved);
    }

    [Fact]
    public void CompressionInventoryReadsMftMetadataWithoutTouchingFilesystem()
    {
        var info = new VolumeInfo("test", "V:\\", "fixture", "NTFS", 4096, 0, 4096, true, false, [], "fixture");
        var table = new FileTable(info.Root, initialFileCapacity: 16);
        int dir = table.Paths.AddDirectory(table.Paths.RootDir, "System");
        int unresolvedDir = table.Paths.AddDirectory(table.Paths.RootDir, "<unresolved>");

        int i0 = table.Add(10, table.Paths.AddFile(dir, "xpress4k.dll"), StringHandle.Empty, StreamFlags.ReparsePoint, 16384, []);
        table.SetCompressionMetadata(i0, FileCompressionKind.WofXpress4K, 4096);

        int i1 = table.Add(11, table.Paths.AddFile(dir, "lzx.exe"), StringHandle.Empty, StreamFlags.ReparsePoint, 32768, []);
        table.SetCompressionMetadata(i1, FileCompressionKind.WofLzx, 8192);

        int i2 = table.Add(12, table.Paths.AddFile(dir, "classic.dat"), StringHandle.Empty, StreamFlags.Compressed, 12288, []);
        table.SetCompressionMetadata(i2, FileCompressionKind.Ntfs, 8192);

        // Non-WOF reparse point (e.g. symlink) marked NotCompressed by MFT parser -> skipped with zero syscalls
        int i3 = table.Add(13, table.Paths.AddFile(dir, "symlink.lnk"), StringHandle.Empty, StreamFlags.ReparsePoint, 4096, []);
        table.SetCompressionMetadata(i3, FileCompressionKind.NotCompressed);

        // Unresolved path -> skipped
        int i4 = table.Add(14, table.Paths.AddFile(unresolvedDir, "orphan.dll"), StringHandle.Empty, StreamFlags.ReparsePoint, 65536, []);
        table.SetCompressionMetadata(i4, FileCompressionKind.WofLzx, 4096);

        // Duplicate FileId -> skipped
        int i5 = table.Add(11, table.Paths.AddFile(dir, "lzx_dup.exe"), StringHandle.Empty, StreamFlags.ReparsePoint, 32768, []);
        table.SetCompressionMetadata(i5, FileCompressionKind.WofLzx, 8192);

        var layout = new VolumeLayout(info, 100, new byte[16], table, DateTimeOffset.UtcNow, 6, 0, true, []);
        var reports = new List<WorkProgress>();

        // Uses public Read() against non-existent V:\ paths — succeeds only because MFT metadata avoids Win32 syscalls!
        var result = CompressionInventory.Read(layout, () => { }, default, reports.Add);

        Assert.Equal(3, result.TotalFiles);
        Assert.Equal(16384 + 32768 + 12288, result.TotalSize);
        Assert.Equal((16384 - 4096) + (32768 - 8192) + (12288 - 8192), result.BytesSaved);
        Assert.Empty(result.Warnings);
        Assert.Equal(3, result.Files.Length);
        Assert.Equal("LZX", result.Files[0].CompressionType);
        Assert.Equal("XPRESS 4K", result.Files[1].CompressionType);
        Assert.Equal("NTFS", result.Files[2].CompressionType);
        Assert.Equal("Compression inventory complete", reports[^1].Phase);
    }

    [Fact]
    public void CompressionInventoryTop500HeapMatchesExactOrderingAndTieBreaking()
    {
        var info = new VolumeInfo("test", "V:\\", "fixture", "NTFS", 4096, 0, 4096, true, false, [], "fixture");
        const int count = 1200;
        var table = new FileTable(info.Root, initialFileCapacity: count);
        int dir = table.Paths.AddDirectory(table.Paths.RootDir, "Bulk");
        var expected = new List<CompressedFileSummary>(count);

        for (int i = 0; i < count; i++)
        {
            // Deliberately create many ties on BytesSaved to exercise path tie-breaking in TopCompressedHeap
            long size = 4096L * (10 + (i % 50));
            long allocated = 4096L * 5;
            long saved = size - allocated;
            string name = $"file_{count - i:D4}.bin";
            int idx = table.Add((ulong)(i + 1), table.Paths.AddFile(dir, name), StringHandle.Empty, StreamFlags.ReparsePoint, size, []);
            table.SetCompressionMetadata(idx, FileCompressionKind.WofXpress8K, allocated);
            expected.Add(new CompressedFileSummary($@"V:\Bulk\{name}", "XPRESS 8K", size, saved));
        }

        var layout = new VolumeLayout(info, 100, new byte[16], table, DateTimeOffset.UtcNow, count, 0, true, []);
        var result = CompressionInventory.Read(layout, () => { }, default);

        var expectedTop = expected
            .OrderByDescending(f => f.BytesSaved)
            .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Take(CompressionInventory.MaximumFiles)
            .ToArray();

        Assert.Equal(count, result.TotalFiles);
        Assert.Equal(expectedTop, result.Files);
    }

    [Theory]
    [InlineData(0u, FileCompressionKind.WofXpress4K)]
    [InlineData(1u, FileCompressionKind.WofLzx)]
    [InlineData(2u, FileCompressionKind.WofXpress8K)]
    [InlineData(3u, FileCompressionKind.WofXpress16K)]
    public void NtfsRecordParserExtractsWofReparsePointAndCompressedSize(uint algorithm, FileCompressionKind expectedKind)
    {
        byte[] record = BuildMftRecordWithReparse(0x80000017u, wofProvider: 2, wofAlgorithm: algorithm, wofCompressedSize: 12345);
        Assert.True(NtfsRecordParser.TryParseFileSystemRecord(record, 42, 1000, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(expectedKind, parsed!.CompressionKind);
        Assert.Equal(12345L, parsed.WofCompressedBytes);
    }

    [Fact]
    public void NtfsRecordParserMarksNonWofReparsePointAsNotCompressed()
    {
        byte[] record = BuildMftRecordWithReparse(0xA000000Cu, wofProvider: 0, wofAlgorithm: 0, wofCompressedSize: -1);
        Assert.True(NtfsRecordParser.TryParseFileSystemRecord(record, 43, 1000, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(FileCompressionKind.NotCompressed, parsed!.CompressionKind);
    }

    private static byte[] BuildMftRecordWithReparse(uint reparseTag, uint wofProvider, uint wofAlgorithm, int wofCompressedSize)
    {
        byte[] record = new byte[1024];
        Encoding.ASCII.GetBytes("FILE").CopyTo(record, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4), 48); // USA offset
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(6), 3);  // USA count (1024/512 + 1)
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(16), 1); // Sequence
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(18), 1); // Links
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(20), 56); // First attr offset
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(22), 1); // InUse

        int pos = 56;
        // $STANDARD_INFORMATION (0x10) with FILE_ATTRIBUTE_REPARSE_POINT (0x400)
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(pos), 0x10);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(pos + 4), 72);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(pos + 16), 48); // value len
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(pos + 20), 24); // value offset
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(pos + 24 + 32), 0x400); // ReparsePoint
        pos += 72;

        // $REPARSE_POINT (0xC0) resident
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(pos), 0xC0);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(pos + 4), 56);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(pos + 16), 28); // value len
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(pos + 20), 24); // value offset
        int rv = pos + 24;
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(rv), reparseTag);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(rv + 4), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(rv + 8), 1); // WOF version
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(rv + 12), wofProvider);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(rv + 16), 1); // FILE provider version
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(rv + 20), wofAlgorithm);
        pos += 56;

        // Optional non-resident $DATA named "WofCompressedData"
        if (wofCompressedSize >= 0)
        {
            byte[] nameBytes = Encoding.Unicode.GetBytes("WofCompressedData");
            int attrLen = 112;
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(pos), 0x80);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(pos + 4), (uint)attrLen);
            record[pos + 8] = 1; // non-resident
            record[pos + 9] = (byte)(nameBytes.Length / 2);
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(pos + 10), 64); // name offset
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(pos + 16), 0); // first VCN
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(pos + 24), 3); // last VCN (4 clusters)
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(pos + 32), (ushort)(64 + nameBytes.Length)); // run offset = 98
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(pos + 48), wofCompressedSize); // data size
            nameBytes.CopyTo(record, pos + 64);
            // Runlist: 4 clusters at LCN 100
            record[pos + 98] = 0x11;
            record[pos + 99] = 4;
            record[pos + 100] = 100;
            record[pos + 101] = 0;
            pos += attrLen;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(pos), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(24), (uint)(pos + 4)); // used size
        return record;
    }

    [Fact]
    public void GlobDistinguishesOneDirectoryFromRecursiveMatching()
    {
        var direct = new PathRules([new(@"V:\Data\*.log", PathRuleKind.Glob)], []);
        var recursive = new PathRules([new(@"V:\Data\**\*.log", PathRuleKind.Glob)], []);

        Assert.True(direct.IsSelected(@"V:\Data\one.log"));
        Assert.False(direct.IsSelected(@"V:\Data\nested\two.log"));
        Assert.True(recursive.IsSelected(@"V:\Data\one.log"));
        Assert.True(recursive.IsSelected(@"V:\Data\nested\two.log"));
    }

    [Fact]
    public void MatchingWofAlgorithmIsNotRewritten()
    {
        var platform = new FakePlatform(100, CompressionMode.Xpress8K);

        var result = CompressionFileProcessor.Apply("file", CompressionMode.Xpress8K, platform);

        Assert.False(result.Changed);
        Assert.Empty(platform.Applied);
        Assert.Equal(0, platform.Decompressions);
    }

    [Fact]
    public void DifferentWofAlgorithmIsDecompressedAndReapplied()
    {
        var platform = new FakePlatform(100, CompressionMode.Xpress4K);
        platform.Sizes[CompressionMode.Xpress4K] = 70;
        platform.Sizes[CompressionMode.Lzx] = 50;

        var result = CompressionFileProcessor.Apply("file", CompressionMode.Lzx, platform);

        Assert.True(result.Changed);
        Assert.Equal(20, result.BytesSaved);
        Assert.Equal(1, platform.Decompressions);
        Assert.Equal([CompressionMode.Lzx], platform.Applied);
        Assert.Equal(CompressionMode.Lzx, platform.Current);
    }

    [Fact]
    public void SmallestDoesNotAttemptAnAlreadyCompressedFile()
    {
        var platform = new FakePlatform(100, CompressionMode.Xpress4K);

        var result = CompressionFileProcessor.Apply("file", CompressionMode.Smallest, platform);

        Assert.False(result.Changed);
        Assert.Empty(platform.Applied);
        Assert.Equal(0, platform.Decompressions);
    }

    [Fact]
    public void SmallestTestsEveryAlgorithmAndReappliesTheWinner()
    {
        var platform = new FakePlatform(100);
        var statuses = new List<string>();
        platform.Sizes[CompressionMode.Xpress4K] = 70;
        platform.Sizes[CompressionMode.Xpress8K] = 45;
        platform.Sizes[CompressionMode.Xpress16K] = 55;
        platform.Sizes[CompressionMode.Lzx] = 50;

        var result = CompressionFileProcessor.Apply("file", CompressionMode.Smallest, platform, statuses.Add);

        Assert.True(result.Changed);
        Assert.Equal(55, result.BytesSaved);
        Assert.Equal(
            [CompressionMode.Xpress4K, CompressionMode.Xpress8K, CompressionMode.Xpress16K, CompressionMode.Lzx, CompressionMode.Xpress8K],
            platform.Applied);
        Assert.Equal(4, platform.Decompressions);
        Assert.Equal(CompressionMode.Xpress8K, platform.Current);
        Assert.Equal([
            "Finding best compression · testing XPRESS 4K",
            "Finding best compression · testing XPRESS 8K",
            "Finding best compression · testing XPRESS 16K",
            "Finding best compression · testing LZX",
            "Applying smallest result · XPRESS 8K"
        ], statuses);
    }

    [Fact]
    public void SmallestKeepsLastTestedLzxWhenItWins()
    {
        var platform = new FakePlatform(100);
        platform.Sizes[CompressionMode.Xpress4K] = 70;
        platform.Sizes[CompressionMode.Xpress8K] = 60;
        platform.Sizes[CompressionMode.Xpress16K] = 50;
        platform.Sizes[CompressionMode.Lzx] = 40;

        var result = CompressionFileProcessor.Apply("file", CompressionMode.Smallest, platform);

        Assert.True(result.Changed);
        Assert.Equal(60, result.BytesSaved);
        Assert.Equal([CompressionMode.Xpress4K, CompressionMode.Xpress8K, CompressionMode.Xpress16K, CompressionMode.Lzx], platform.Applied);
        Assert.Equal(3, platform.Decompressions);
        Assert.Equal(CompressionMode.Lzx, platform.Current);
    }

    [Fact]
    public void CompressionUsesDedicatedWorkerLimitAcrossFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), "Tedd.Defrag.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string[] paths = Enumerable.Range(0, 3).Select(i => Path.Combine(root, $"{i}.bin")).ToArray();
        foreach (string path in paths) File.WriteAllBytes(path, new byte[100]);
        using var barrier = new Barrier(paths.Length);
        int active = 0, peak = 0;
        var platforms = paths.ToDictionary(path => path, path => new FakePlatform(100)
        {
            Applying = () =>
            {
                int current = Interlocked.Increment(ref active);
                int observed;
                while (current > (observed = Volatile.Read(ref peak)) &&
                       Interlocked.CompareExchange(ref peak, current, observed) != observed) { }
                try { Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(5))); }
                finally { Interlocked.Decrement(ref active); }
            }
        }, StringComparer.OrdinalIgnoreCase);
        foreach (var platform in platforms.Values) platform.Sizes[CompressionMode.Xpress4K] = 50;
        try
        {
            var request = new JobRequest
            {
                Volume = root,
                Operation = Operation.Analyze,
                Preview = false,
                CompressionTargets = paths.Select(path => new CompressionTarget(new(path), CompressionMode.Xpress4K)).ToArray(),
                Resources = ResourcePolicy.Performance with { CompressionWorkers = paths.Length }
            };
            var volume = new VolumeInfo("test", root, "fixture", "NTFS", 4096, 0, 4096, true, false, [], "fixture");

            var result = NtfsCompression.Run(request, volume, _ => { }, () => { }, default, path => platforms[path]);

            Assert.Equal(paths.Length, result.FilesChanged);
            Assert.Equal(paths.Length, peak);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NoneRemovesClassicNtfsCompression()
    {
        var platform = new FakePlatform(100, ntfsCompressed: true) { NtfsCompressedSize = 60 };

        var result = CompressionFileProcessor.Apply("file", CompressionMode.None, platform);

        Assert.True(result.Changed);
        Assert.Equal(-40, result.BytesSaved);
        Assert.Equal(1, platform.Decompressions);
        Assert.Null(platform.Current);
        Assert.False(platform.NtfsCompressed);
    }

    [Fact]
    [Trait("Category", "Native")]
    public void OwnedNtfsFileCanRoundTripWofCompression()
    {
        string path = Path.Combine(Path.GetTempPath(), $"tedd-compression-{Guid.NewGuid():N}.bin");
        var volume = VolumeDiscovery.Get(Path.GetPathRoot(path)!);
        if (!volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            File.WriteAllBytes(path, new byte[1024 * 1024]);
            CompressionResult Apply(CompressionMode mode) => NtfsCompression.Run(new()
            {
                Volume = volume.Root,
                Operation = Operation.Analyze,
                Preview = false,
                CompressionTargets = [new(new(path), mode)]
            }, volume, _ => { }, () => { }, default);

            var compressed = Apply(CompressionMode.Xpress4K);
            Assert.True(compressed.FilesChanged == 1, string.Join(Environment.NewLine, compressed.Warnings));
            Assert.Equal(0, compressed.FilesFailed);
            Assert.True(compressed.BytesSaved > 0);

            var observedLayout = new VolumeLayout(volume, 1, [0],
                [new(32, path, "", StreamFlags.ReparsePoint, new FileInfo(path).Length, 0, 0, [])],
                DateTimeOffset.UtcNow, 1, 0, true, []);
            var inventory = CompressionInventory.Read(observedLayout, () => { }, default);
            Assert.Equal(1, inventory.TotalFiles);
            Assert.Equal("XPRESS 4K", Assert.Single(inventory.Files).CompressionType);
            Assert.True(inventory.BytesSaved > 0);

            var unchanged = Apply(CompressionMode.Xpress4K);
            Assert.Equal(0, unchanged.FilesChanged);
            Assert.Equal(1, unchanged.FilesSkipped);

            var decompressed = Apply(CompressionMode.None);
            Assert.True(decompressed.FilesChanged == 1, string.Join(Environment.NewLine, decompressed.Warnings));
            Assert.Equal(0, decompressed.FilesFailed);

            var smallest = Apply(CompressionMode.Smallest);
            Assert.True(smallest.FilesChanged == 1, string.Join(Environment.NewLine, smallest.Warnings));
            Assert.Equal(0, smallest.FilesFailed);
            Assert.True(smallest.BytesSaved > 0);

            var smallestAgain = Apply(CompressionMode.Smallest);
            Assert.Equal(0, smallestAgain.FilesChanged);
            Assert.Equal(1, smallestAgain.FilesSkipped);
            Assert.Equal(1, Apply(CompressionMode.None).FilesChanged);
        }
        finally { File.Delete(path); }
    }

    private sealed class FakePlatform : ICompressionPlatform
    {
        private readonly long _uncompressedSize;
        public Dictionary<CompressionMode, long> Sizes { get; } = [];
        public List<CompressionMode> Applied { get; } = [];
        public CompressionMode? Current { get; private set; }
        public bool NtfsCompressed { get; private set; }
        public long NtfsCompressedSize { get; init; }
        public int Decompressions { get; private set; }
        public Action? Applying { get; init; }

        public FakePlatform(long uncompressedSize, CompressionMode? current = null, bool ntfsCompressed = false)
        {
            _uncompressedSize = uncompressedSize;
            Current = current;
            NtfsCompressed = ntfsCompressed;
        }

        public CompressionFileState GetState(string path) => new(Current.HasValue,
            Current.HasValue ? NativeCompressionPlatform.WofProviderFile : 0,
            Current.HasValue ? NativeCompressionPlatform.Algorithm(Current.Value) : 0,
            NtfsCompressed);

        public long GetAllocatedSize(string path) => Current is { } mode ? Sizes.GetValueOrDefault(mode, _uncompressedSize)
            : NtfsCompressed ? NtfsCompressedSize : _uncompressedSize;

        public bool ApplyWof(string path, CompressionMode mode)
        {
            Applying?.Invoke();
            Applied.Add(mode);
            if (Sizes.GetValueOrDefault(mode, _uncompressedSize) >= _uncompressedSize) return false;
            Current = mode;
            return true;
        }

        public void Decompress(string path, CompressionFileState state)
        {
            Decompressions++;
            Current = null;
            NtfsCompressed = false;
        }
    }
}
