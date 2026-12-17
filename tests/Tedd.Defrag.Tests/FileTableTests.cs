using System.Text;
using Tedd.Defrag.Core;
using Xunit;

namespace Tedd.Defrag.Tests;

public class FileTableTests
{
    [Fact]
    public void EmptyTableHasZeroCountAndNoTimestampArrays()
    {
        var table = new FileTable(@"C:\");
        Assert.Equal(0, table.Count);
        Assert.False(table.HasTimestamps);
        Assert.Equal("C:", table.Paths.FormatDirectoryPath(table.Paths.RootDir));
    }

    [Fact]
    public void InvalidInitialCapacityAndOutOfRangeIndexThrow()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileTable("C:", initialFileCapacity: 0));
        var table = new FileTable("C:", initialFileCapacity: 2);
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = table[0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => table.GetCreatedUtcTicks(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.GetModifiedUtcTicks(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.UpdateExtents(0, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.ApplyMove(0, 0, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.SetFlags(0, StreamFlags.Excluded));
    }

    [Fact]
    public void ColdTimestampArraysAllocateLazilyOnlyWhenNonZeroTimestampAdded()
    {
        var table = new FileTable("C:", initialFileCapacity: 2);
        PathHandle p0 = table.Paths.AddFile(table.Paths.RootDir, "a.bin");
        PathHandle p1 = table.Paths.AddFile(table.Paths.RootDir, "b.bin");
        PathHandle p2 = table.Paths.AddFile(table.Paths.RootDir, "c.bin");

        int i0 = table.Add(1, p0, StringHandle.Empty, StreamFlags.None, 100, [new Extent(0, 10, 1)]);
        Assert.False(table.HasTimestamps);
        Assert.Equal(0, table.GetCreatedUtcTicks(i0));
        Assert.Equal(0, table.GetModifiedUtcTicks(i0));

        // Adding a non-zero timestamp allocates the cold arrays and backfills earlier entries with 0.
        int i1 = table.Add(2, p1, StringHandle.Empty, StreamFlags.None, 200, [new Extent(0, 20, 1)], createdUtcTicks: 12345, modifiedUtcTicks: 67890);
        Assert.True(table.HasTimestamps);
        Assert.Equal(0, table.GetCreatedUtcTicks(i0));
        Assert.Equal(12345, table.GetCreatedUtcTicks(i1));
        Assert.Equal(67890, table.GetModifiedUtcTicks(i1));

        // Growth preserves timestamp arrays.
        int i2 = table.Add(3, p2, StringHandle.Empty, StreamFlags.None, 300, [new Extent(0, 30, 1)], createdUtcTicks: 111, modifiedUtcTicks: 222);
        Assert.Equal(12345, table.GetCreatedUtcTicks(i1));
        Assert.Equal(111, table.GetCreatedUtcTicks(i2));
        Assert.Equal(222, table.GetModifiedUtcTicks(i2));
    }

    [Fact]
    public void EntryArrayGrowsCleanlyFromTinyInitialCapacity()
    {
        var table = new FileTable("C:", initialFileCapacity: 1, initialDirectoryCapacity: 1);
        int dir = table.Paths.AddDirectory(table.Paths.RootDir, "Sub");

        for (int i = 0; i < 200; i++)
        {
            PathHandle p = table.Paths.AddFile(dir, $"file_{i}.dat");
            int idx = table.Add((ulong)(i + 1), p, StringHandle.Empty, StreamFlags.None, i * 4096L, [new Extent(0, i * 10L, 1)]);
            Assert.Equal(i, idx);
        }

        Assert.Equal(200, table.Count);
        Assert.Equal(@"C:\Sub\file_199.dat", table.FormatPath(199));
        Assert.Equal(1990L, table.GetExtents(199)[0].Lcn);
    }

    [Fact]
    public void ApplyMoveUpdateExtentsAndSetFlagsMutateTargetEntryOnly()
    {
        var table = new FileTable("C:");
        PathHandle p0 = table.Paths.AddFile(table.Paths.RootDir, "frag.bin");
        PathHandle p1 = table.Paths.AddFile(table.Paths.RootDir, "other.bin");

        int i0 = table.Add(10, p0, StringHandle.Empty, StreamFlags.None, 40960, [new Extent(0, 100, 5), new Extent(5, 200, 5)]);
        int i1 = table.Add(11, p1, StringHandle.Empty, StreamFlags.None, 4096, [new Extent(0, 300, 1)]);

        Assert.True(table[i0].Fragmented);
        table.ApplyMove(i0, vcn: 0, destinationLcn: 195, clusters: 5);
        Assert.False(table[i0].Fragmented);
        Assert.Equal([new Extent(0, 195, 10)], table.GetExtents(i0).ToArray());
        Assert.Equal([new Extent(0, 300, 1)], table.GetExtents(i1).ToArray());

        table.SetFlags(i1, StreamFlags.Excluded);
        Assert.False(table[i1].Movable);
        Assert.True(table[i0].Movable);

        table.UpdateExtents(i1, [new Extent(0, 999, 1)]);
        Assert.Equal(999, table.GetExtents(i1)[0].Lcn);
    }

    [Fact]
    public void CloneForSnapshotSharesImmutablePathsAndIsolatesMutableState()
    {
        var table = new FileTable("C:");
        int dir = table.Paths.AddDirectory(table.Paths.RootDir, "Data");
        PathHandle p = table.Paths.AddFile(dir, "db.mdf");
        int idx = table.Add(7, p, StringHandle.Empty, StreamFlags.None, 8192, [new Extent(0, 10, 1), new Extent(1, 50, 1)], 100, 200);

        FileTable snapshot = table.CloneForSnapshot();

        // Immutable arenas are shared by reference (zero copy of path data!).
        Assert.Same(table.Paths, snapshot.Paths);
        Assert.Same(table.Strings, snapshot.Strings);
        Assert.NotSame(table.Extents, snapshot.Extents);

        // Mutating original does not affect snapshot.
        table.ApplyMove(idx, vcn: 0, destinationLcn: 49, clusters: 1);
        table.SetFlags(idx, StreamFlags.Excluded);

        Assert.Equal([new Extent(0, 49, 2)], table.GetExtents(idx).ToArray());
        Assert.Equal([new Extent(0, 10, 1), new Extent(1, 50, 1)], snapshot.GetExtents(idx).ToArray());
        Assert.Equal(StreamFlags.Excluded, table[idx].Flags);
        Assert.Equal(StreamFlags.None, snapshot[idx].Flags);
        Assert.Equal(100, snapshot.GetCreatedUtcTicks(idx));
        Assert.Equal(200, snapshot.GetModifiedUtcTicks(idx));
    }

    [Fact]
    public void FromFileLayoutsAndMaterializeFileLayoutRoundTripExactly()
    {
        FileLayout[] source =
        [
            new(1, @"C:\Windows\System32\kernel32.dll", "", StreamFlags.None, 100_000, 10, 20, [new Extent(0, 100, 25)]),
            new(2, @"C:\Windows\System32\ntdll.dll", "", StreamFlags.None, 200_000, 11, 21, [new Extent(0, 200, 10), new Extent(10, 300, 40)]),
            new(3, @"C:\Windows\System32", ":$I30:$INDEX_ALLOCATION", StreamFlags.Directory, 4096, 12, 22, [new Extent(0, 400, 1)]),
            new(4, @"C:\Users\tedd\æøå\note.txt", ":Zone.Identifier:$DATA", StreamFlags.Resident, 42, 13, 23, []),
            new(5, @"C:\$MFT", "", StreamFlags.Metadata, 1024 * 1024, 14, 24, [new Extent(0, 786432, 256)]),
            new(6, "orphan_no_slash.bin", "", StreamFlags.Incomplete, 512, 0, 0, [new Extent(0, 900, 1)])
        ];

        FileTable table = FileTable.FromFileLayouts(@"C:\", source);
        Assert.Equal(source.Length, table.Count);

        // Windows\System32 is deduplicated into a single DirNode shared by files 1, 2, and 3!
        Assert.True(table.Paths.DirectoryCount <= 6);

        for (int i = 0; i < source.Length; i++)
        {
            FileLayout materialized = table.MaterializeFileLayout(i);
            Assert.Equal(source[i].FileId, materialized.FileId);
            Assert.Equal(source[i].Path, materialized.Path);
            Assert.Equal(source[i].StreamName, materialized.StreamName);
            Assert.Equal(source[i].Flags, materialized.Flags);
            Assert.Equal(source[i].Size, materialized.Size);
            Assert.Equal(source[i].CreatedUtcTicks, materialized.CreatedUtcTicks);
            Assert.Equal(source[i].ModifiedUtcTicks, materialized.ModifiedUtcTicks);
            Assert.Equal(source[i].Extents, materialized.Extents);
        }
    }

    [Fact]
    public void ZeroAllocAccessorsMatchFormattedStrings()
    {
        var table = new FileTable(@"C:\");
        int dir = table.Paths.AddDirectory(table.Paths.RootDir, "Logs");
        PathHandle p = table.Paths.AddFile(dir, "app.log");
        StringHandle stream = table.Strings.Add(":$I30:$BITMAP");
        int idx = table.Add(99, p, stream, StreamFlags.Directory, 4096, [new Extent(0, 12, 1)]);

        Assert.Equal("app.log", Encoding.UTF8.GetString(table.GetLeafNameUtf8(idx)));
        Assert.Equal(".log", Encoding.UTF8.GetString(table.GetExtensionUtf8(idx)));
        Assert.Equal(":$I30:$BITMAP", Encoding.UTF8.GetString(table.GetStreamNameUtf8(idx)));
        Assert.Equal(":$I30:$BITMAP", table.FormatStreamName(idx));

        Span<char> cbuf = stackalloc char[64];
        Assert.True(table.TryFormatPath(idx, cbuf, out int cw));
        Assert.Equal(@"C:\Logs\app.log", cbuf[..cw].ToString());

        Span<byte> bbuf = stackalloc byte[64];
        Assert.True(table.TryFormatPathUtf8(idx, bbuf, out int bw));
        Assert.Equal(@"C:\Logs\app.log", Encoding.UTF8.GetString(bbuf[..bw]));
    }

    [Fact]
    public void FromFileLayoutsHandlesForwardSlashesAndCaseInsensitiveDirDedup()
    {
        FileLayout[] source =
        [
            new(1, "C:/Users/Tedd/a.txt", "", StreamFlags.None, 10, 0, 0, [new Extent(0, 1, 1)]),
            new(2, @"C:\users\tedd\b.txt", "", StreamFlags.None, 20, 0, 0, [new Extent(0, 2, 1)])
        ];

        FileTable table = FileTable.FromFileLayouts(@"C:\", source);
        Assert.Equal(table[0].Path.ParentDir, table[1].Path.ParentDir);
        Assert.Equal(@"C:\Users\Tedd\a.txt", table.FormatPath(0));
        Assert.Equal(@"C:\Users\Tedd\b.txt", table.FormatPath(1));
    }
}
