using System.Runtime.CompilerServices;
using System.Text;
using Tedd.Defrag.Core;
using Xunit;

namespace Tedd.Defrag.Tests;

public class PathTreeTests
{
    [Fact]
    public void StructSizesAreCompactAndZeroReference()
    {
        Assert.Equal(8, Unsafe.SizeOf<PathHandle>());
        Assert.Equal(16, Unsafe.SizeOf<DirNode>());
    }

    [Theory]
    [InlineData(@"C:\", "C:")]
    [InlineData(@"C:\\\", "C:")]
    [InlineData("C:", "C:")]
    [InlineData(@"\\?\Volume{1234}\", @"\\?\Volume{1234}")]
    public void RootPathIsNormalizedAndTrimmed(string inputRoot, string expectedRoot)
    {
        var tree = new PathTree(inputRoot);
        Assert.Equal(0, tree.RootDir);
        Assert.Equal(1, tree.DirectoryCount);
        Assert.Equal(expectedRoot, tree.FormatDirectoryPath(tree.RootDir));
        Assert.Equal(expectedRoot, Encoding.UTF8.GetString(tree.GetDirectoryNameUtf8(tree.RootDir)));
    }

    [Fact]
    public void InvalidInitialDirectoryCapacityThrows()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PathTree("C:", initialDirectoryCapacity: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PathTree("C:", initialDirectoryCapacity: -5));
    }

    [Fact]
    public void FormatsNestedDirectoriesRootFilesAndOrphanFiles()
    {
        var tree = new PathTree(@"C:\", initialDirectoryCapacity: 2, slab: new StringSlab(slabShift: 12));
        int users = tree.AddDirectory(tree.RootDir, "Users");
        int tedd = tree.AddDirectory(users, "tedd");
        int docs = tree.AddDirectoryUtf16(tedd, Encoding.Unicode.GetBytes("Dokumenter_æøå"));

        PathHandle file = tree.AddFileUtf16(docs, Encoding.Unicode.GetBytes("Rapport.PDF"));
        PathHandle rootFile = tree.AddFile(tree.RootDir, "pagefile.sys");
        PathHandle orphanFile = tree.AddFile(-1, "orphan.dat");

        Assert.Equal(@"C:\Users\tedd\Dokumenter_æøå", tree.FormatDirectoryPath(docs));
        Assert.Equal(@"C:\Users\tedd\Dokumenter_æøå\Rapport.PDF", tree.FormatPath(file));
        Assert.Equal(@"C:\pagefile.sys", tree.FormatPath(rootFile));
        Assert.Equal("orphan.dat", tree.FormatPath(orphanFile));
        Assert.Equal("Rapport.PDF", Encoding.UTF8.GetString(tree.GetLeafNameUtf8(file)));
    }

    [Fact]
    public void TryFormatPathAndUtf8HandleExactFitAndShortBuffers()
    {
        var tree = new PathTree("C:");
        int dir = tree.AddDirectory(tree.RootDir, "æøå");
        PathHandle file = tree.AddFile(dir, "🚀.txt");
        const string expected = @"C:\æøå\🚀.txt";

        int expectedChars = expected.Length;
        int expectedUtf8 = Encoding.UTF8.GetByteCount(expected);
        Assert.Equal(expectedChars, tree.GetPathCharCount(file));
        Assert.Equal(expectedUtf8, tree.GetPathUtf8ByteCount(file));

        Span<char> exactChars = stackalloc char[expectedChars];
        Assert.True(tree.TryFormatPath(file, exactChars, out int cw));
        Assert.Equal(expectedChars, cw);
        Assert.Equal(expected, exactChars.ToString());

        Span<char> shortChars = stackalloc char[expectedChars - 1];
        Assert.False(tree.TryFormatPath(file, shortChars, out cw));
        Assert.Equal(0, cw);

        Span<byte> exactUtf8 = stackalloc byte[expectedUtf8];
        Assert.True(tree.TryFormatPathUtf8(file, exactUtf8, out int bw));
        Assert.Equal(expectedUtf8, bw);
        Assert.Equal(expected, Encoding.UTF8.GetString(exactUtf8));

        Span<byte> shortUtf8 = stackalloc byte[expectedUtf8 - 1];
        Assert.False(tree.TryFormatPathUtf8(file, shortUtf8, out bw));
        Assert.Equal(0, bw);
    }

    [Fact]
    public void LcrsChildEnumerationHandlesZeroOneAndManyChildren()
    {
        var tree = new PathTree("C:", initialDirectoryCapacity: 2);
        Assert.Empty(CollectChildren(tree, tree.RootDir));

        int c1 = tree.AddDirectory(tree.RootDir, "A");
        Assert.Equal([c1], CollectChildren(tree, tree.RootDir));

        int c2 = tree.AddDirectory(tree.RootDir, "B");
        int c3 = tree.AddDirectory(tree.RootDir, "C");
        int sub = tree.AddDirectory(c2, "Sub");

        var rootChildren = CollectChildren(tree, tree.RootDir);
        Assert.Equal(3, rootChildren.Count);
        Assert.Contains(c1, rootChildren);
        Assert.Contains(c2, rootChildren);
        Assert.Contains(c3, rootChildren);
        Assert.Empty(CollectChildren(tree, c1));
        Assert.Equal([sub], CollectChildren(tree, c2));
    }

    [Fact]
    public void OutOfOrderUnlinkedDirectoriesResolveCorrectlyOnceLinked()
    {
        var tree = new PathTree("D:");
        int leaf = tree.AddUnlinkedDirectory("leaf");
        int mid = tree.AddUnlinkedDirectoryUtf16(Encoding.Unicode.GetBytes("mid_æøå"));
        int top = tree.AddUnlinkedDirectory("top");

        tree.LinkDirectory(leaf, mid);
        tree.LinkDirectory(mid, top);
        tree.LinkDirectory(top, tree.RootDir);

        PathHandle f = tree.AddFile(leaf, "data.bin");
        Assert.Equal(@"D:\top\mid_æøå\leaf\data.bin", tree.FormatPath(f));
        Assert.Equal([top], CollectChildren(tree, tree.RootDir));
        Assert.Equal([mid], CollectChildren(tree, top));
        Assert.Equal([leaf], CollectChildren(tree, mid));
    }

    [Fact]
    public void InvalidDirectoryOperationsThrow()
    {
        var tree = new PathTree("C:");
        int a = tree.AddUnlinkedDirectory("a");
        int b = tree.AddUnlinkedDirectory("b");

        Assert.Throws<ArgumentOutOfRangeException>(() => tree.LinkDirectory(tree.RootDir, a));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.LinkDirectory(-1, tree.RootDir));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.LinkDirectory(999, tree.RootDir));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.LinkDirectory(a, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.LinkDirectory(a, 999));
        Assert.Throws<InvalidOperationException>(() => tree.LinkDirectory(a, a));

        tree.LinkDirectory(a, tree.RootDir);
        Assert.Throws<InvalidOperationException>(() => tree.LinkDirectory(a, b));

        Assert.Throws<ArgumentOutOfRangeException>(() => tree.AddFile(999, "x.txt"));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.AddFileUtf16(999, Encoding.Unicode.GetBytes("x.txt")));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.GetDirectory(999));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.EnumerateChildDirectories(999));
    }

    [Fact]
    public void DeepNestingAtMaxDepthSucceedsAndBeyondMaxDepthThrows()
    {
        var tree = new PathTree("C:", initialDirectoryCapacity: 16);
        int cur = tree.RootDir;
        // Root + 255 child dirs = 256 ancestors total (exactly MaxDepth) for a file inside cur.
        for (int i = 0; i < PathTree.MaxDepth - 1; i++)
            cur = tree.AddDirectory(cur, "d");

        PathHandle atLimit = tree.AddFile(cur, "ok.txt");
        string formatted = tree.FormatPath(atLimit);
        Assert.StartsWith(@"C:\d\", formatted);
        Assert.EndsWith(@"\ok.txt", formatted);

        // One more level -> 257 ancestors -> exceeds MaxDepth.
        int beyond = tree.AddDirectory(cur, "d");
        PathHandle tooDeep = tree.AddFile(beyond, "fail.txt");
        Assert.Throws<InvalidOperationException>(() => tree.FormatPath(tooDeep));
        Assert.Throws<InvalidOperationException>(() => tree.GetPathUtf8ByteCount(tooDeep));
    }

    [Fact]
    public void CycleInUnlinkedDirectoriesIsStoppedByMaxDepthGuard()
    {
        var tree = new PathTree("C:");
        int a = tree.AddUnlinkedDirectory("a");
        int b = tree.AddUnlinkedDirectory("b");
        tree.LinkDirectory(a, b);
        tree.LinkDirectory(b, a);

        PathHandle f = tree.AddFile(a, "loop.txt");
        Assert.Throws<InvalidOperationException>(() => tree.FormatPath(f));
        Assert.Throws<InvalidOperationException>(() => tree.FormatDirectoryPath(a));
    }

    [Theory]
    [InlineData("Program.cs", ".cs")]
    [InlineData("archive.tar.gz", ".gz")]
    [InlineData(".gitignore", ".gitignore")]
    [InlineData("trailing.", "")]
    [InlineData("LICENSE", "")]
    [InlineData("UPPER.TXT", ".TXT")]
    public void GetExtensionUtf8HandlesEdgeCases(string fileName, string expectedExt)
    {
        var tree = new PathTree("D:");
        PathHandle h = tree.AddFile(tree.RootDir, fileName);
        Assert.Equal(expectedExt, Encoding.UTF8.GetString(tree.GetExtensionUtf8(h)));
    }

    [Fact]
    public void CompareExtensionUtf8IgnoreCaseOrdersConsistently()
    {
        var tree = new PathTree("D:");
        PathHandle none = tree.AddFile(tree.RootDir, "README");
        PathHandle cs = tree.AddFile(tree.RootDir, "a.cs");
        PathHandle csUpper = tree.AddFile(tree.RootDir, "B.CS");
        PathHandle csproj = tree.AddFile(tree.RootDir, "app.csproj");
        PathHandle txt = tree.AddFile(tree.RootDir, "notes.txt");

        Assert.Equal(0, tree.CompareExtensionUtf8IgnoreCase(cs, csUpper));
        Assert.True(tree.CompareExtensionUtf8IgnoreCase(none, cs) < 0);
        Assert.True(tree.CompareExtensionUtf8IgnoreCase(cs, csproj) < 0);
        Assert.True(tree.CompareExtensionUtf8IgnoreCase(csproj, txt) < 0);
        Assert.True(tree.CompareExtensionUtf8IgnoreCase(txt, cs) > 0);
    }

    [Fact]
    public void DirectoryArrayGrowthFromTinyCapacityPreservesAllNodes()
    {
        var tree = new PathTree("C:", initialDirectoryCapacity: 1);
        int prev = tree.RootDir;
        for (int i = 0; i < 100; i++)
            prev = tree.AddDirectory(tree.RootDir, $"dir_{i}");

        Assert.Equal(101, tree.DirectoryCount);
        Assert.Equal(100, CollectChildren(tree, tree.RootDir).Count);
        Assert.Equal(@"C:\dir_99", tree.FormatDirectoryPath(prev));
    }

    [Fact]
    public void RandomizedDifferentialTestAgainstReferenceStringTree()
    {
        var rng = new Random(2026);
        var tree = new PathTree(@"E:\", initialDirectoryCapacity: 4, slab: new StringSlab(slabShift: 12));
        var expectedDirPaths = new Dictionary<int, string> { [tree.RootDir] = "E:" };
        var expectedChildren = new Dictionary<int, HashSet<int>> { [tree.RootDir] = [] };
        var dirMeta = new Dictionary<int, (int ParentId, string Name)> { [tree.RootDir] = (-1, "E:") };
        var unlinked = new List<(int DirId, int ParentId)>();

        for (int i = 0; i < 400; i++)
        {
            int parent = rng.Next(0, tree.DirectoryCount);
            string name = i % 7 == 0 ? $"dir_{i}_æøå" : $"dir_{i}";
            if (i % 2 == 0)
            {
                int id = tree.AddDirectory(parent, name);
                dirMeta[id] = (parent, name);
                expectedChildren[parent].Add(id);
                expectedChildren[id] = [];
            }
            else
            {
                int id = tree.AddUnlinkedDirectory(name);
                dirMeta[id] = (parent, name);
                unlinked.Add((id, parent));
                expectedChildren[id] = [];
            }
        }

        foreach (var (dirId, parentId) in unlinked)
        {
            tree.LinkDirectory(dirId, parentId);
            expectedChildren[parentId].Add(dirId);
        }

        string ResolveExpected(int id)
        {
            if (expectedDirPaths.TryGetValue(id, out string? p)) return p;
            var (parentId, name) = dirMeta[id];
            p = ResolveExpected(parentId) + "\\" + name;
            expectedDirPaths[id] = p;
            return p;
        }
        for (int d = 0; d < tree.DirectoryCount; d++) _ = ResolveExpected(d);

        for (int d = 0; d < tree.DirectoryCount; d++)
        {
            Assert.Equal(expectedDirPaths[d], tree.FormatDirectoryPath(d));
            Assert.Equal(expectedChildren[d], [.. CollectChildren(tree, d)]);
        }

        Span<char> charBuf = stackalloc char[1024];
        Span<byte> utf8Buf = stackalloc byte[2048];
        for (int f = 0; f < 2000; f++)
        {
            int parent = rng.Next(0, tree.DirectoryCount);
            string leaf = f % 5 == 0 ? $"file_{f}_🚀.bin" : $"file_{f}.dat";
            PathHandle h = f % 2 == 0
                ? tree.AddFile(parent, leaf)
                : tree.AddFileUtf16(parent, Encoding.Unicode.GetBytes(leaf));

            string expected = expectedDirPaths[parent] + "\\" + leaf;
            Assert.Equal(expected, tree.FormatPath(h));
            Assert.Equal(expected.Length, tree.GetPathCharCount(h));
            Assert.Equal(Encoding.UTF8.GetByteCount(expected), tree.GetPathUtf8ByteCount(h));

            Assert.True(tree.TryFormatPath(h, charBuf, out int cw));
            Assert.Equal(expected, charBuf[..cw].ToString());

            Assert.True(tree.TryFormatPathUtf8(h, utf8Buf, out int bw));
            Assert.Equal(expected, Encoding.UTF8.GetString(utf8Buf[..bw]));
        }
    }

    private static List<int> CollectChildren(PathTree tree, int dirIndex)
    {
        var list = new List<int>();
        foreach (int child in tree.EnumerateChildDirectories(dirIndex)) list.Add(child);
        return list;
    }
}
