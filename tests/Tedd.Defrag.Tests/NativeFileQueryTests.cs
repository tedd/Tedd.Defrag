using System.Diagnostics;
using System.Runtime.InteropServices;
using Tedd.Defrag.Core;
using Tedd.Defrag.Windows;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class NativeFileQueryTests
{
    [Fact]
    public void OwnedFileCanBeAnalyzedThroughFilesystemQueries()
    {
        // Exercise the host filesystem (including ReFS when built on a ReFS drive)
        // without opening a privileged volume handle or moving any extents.
        string path = Path.Combine(AppContext.BaseDirectory, $"extent-fixture-{Guid.NewGuid():N}.bin");
        byte[] contents = new byte[256 * 1024]; new Random(42).NextBytes(contents);
        try
        {
            File.WriteAllBytes(path, contents);
            var volume = VolumeDiscovery.Get(Path.GetPathRoot(path)!);
            using var handle = NativeIo.Open(path);
            Assert.Equal(path, FileSystemQueries.FinalPath(handle), ignoreCase: true);
            Assert.Equal(0u, FileSystemQueries.Attributes(handle) & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint));
            var extents = FileSystemQueries.NormalizeExtents(FileSystemQueries.RetrievalPointers(handle), volume.SizeBytes / volume.BytesPerCluster);
            Assert.NotEmpty(extents);
            Assert.Equal(contents.Length, extents.Sum(extent => extent.Length) * volume.BytesPerCluster);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AttributeOnlyHandleSupportsExtentQueries()
    {
        string path = Path.Combine(AppContext.BaseDirectory, $"attr-extent-fixture-{Guid.NewGuid():N}.bin");
        byte[] contents = new byte[128 * 1024];
        new Random(7).NextBytes(contents);
        try
        {
            File.WriteAllBytes(path, contents);
            var volume = VolumeDiscovery.Get(Path.GetPathRoot(path)!);
            long totalClusters = volume.SizeBytes / volume.BytesPerCluster;
            using var handle = NativeIo.OpenForAttributes(path);
            Assert.Equal(0u, FileSystemQueries.Attributes(handle) & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint));
            var extents = FileSystemQueries.NormalizeExtents(FileSystemQueries.RetrievalPointers(handle), totalClusters);
            Assert.NotEmpty(extents);
            Assert.Equal(contents.Length, extents.Sum(extent => extent.Length) * volume.BytesPerCluster);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ParallelNativeDirectoryScannerEnumeratesTreeExtentsAndExclusions()
    {
        string root = Path.Combine(AppContext.BaseDirectory, $"dirscan-fixture-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            byte[] payload = new byte[64 * 1024];
            new Random(99).NextBytes(payload);

            int expectedFiles = 0;
            for (int d = 0; d < 6; d++)
            {
                string sub = Path.Combine(root, $"sub-{d}");
                Directory.CreateDirectory(sub);
                File.WriteAllBytes(Path.Combine(sub, $"data-{d}.bin"), payload);
                File.WriteAllBytes(Path.Combine(sub, $"empty-{d}.txt"), []);
                expectedFiles += 2;
            }
            string excludedDir = Path.Combine(root, "ignored");
            Directory.CreateDirectory(excludedDir);
            File.WriteAllBytes(Path.Combine(excludedDir, "skip.bin"), payload);
            expectedFiles++;

            // Create a hard link to sub-0\data-0.bin; 128-bit FileId deduplication should keep it counted once.
            string hardLinkPath = Path.Combine(root, "hardlink-copy.bin");
            bool hardLinkCreated = CreateHardLinkW(hardLinkPath, Path.Combine(root, "sub-0", "data-0.bin"), IntPtr.Zero);

            var volume = VolumeDiscovery.Get(Path.GetPathRoot(root)!);
            long totalClusters = volume.SizeBytes / volume.BytesPerCluster;
            var request = new JobRequest
            {
                Volume = root,
                Operation = Operation.Analyze,
                Exclusions = [new PathRule(excludedDir, PathRuleKind.Path)],
                Resources = ResourcePolicy.Performance with { ScanWorkers = 4 }
            };
            var warnings = new List<string>();
            WorkProgress? finalDiagnostics = null;
            var scanner = new DirectoryScanner();
            var result = scanner.ScanTree(
                root,
                volume.FileSystem,
                totalClusters,
                isRefs: FileSystemCapabilities.IsRefs(volume.FileSystem),
                supportsCustomRelocation: true,
                request,
                Stopwatch.StartNew(),
                warnings,
                progress: null,
                checkpoint: () => { },
                token: CancellationToken.None,
                diagnostics: d => finalDiagnostics = d);

            Assert.Empty(warnings);
            Assert.Equal(expectedFiles, result.Table.Count);
            Assert.Equal(0, result.Skipped);
            Assert.NotNull(finalDiagnostics);
            Assert.Contains("Worker I/O time:", finalDiagnostics!.Detail);
            if (hardLinkCreated)
                Assert.Contains("1 hard links deduped", finalDiagnostics.Detail);

            int nonEmptyWithExtents = 0;
            int emptyFiles = 0;
            int excludedFiles = 0;
            for (int i = 0; i < result.Table.Count; i++)
            {
                ref readonly var entry = ref result.Table[i];
                string fullPath = result.Table.FormatPath(i);
                var extents = result.Table.GetExtents(i);

                Assert.True(result.Table.GetCreatedUtcTicks(i) > 0);
                Assert.True(result.Table.GetModifiedUtcTicks(i) > 0);

                if (fullPath.Contains("ignored", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.True((entry.Flags & StreamFlags.Excluded) != 0);
                    excludedFiles++;
                }
                if (entry.Size == 0)
                {
                    Assert.True(extents.IsEmpty);
                    emptyFiles++;
                }
                else
                {
                    Assert.False(extents.IsEmpty);
                    nonEmptyWithExtents++;
                }
            }

            Assert.Equal(6, emptyFiles);
            Assert.Equal(7, nonEmptyWithExtents);
            Assert.Equal(1, excludedFiles);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
