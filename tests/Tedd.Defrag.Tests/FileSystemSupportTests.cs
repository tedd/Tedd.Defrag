using Tedd.Defrag.Core;
using Tedd.Defrag.Core.FileSystems;
using Tedd.Defrag.Engine;
using Tedd.Defrag.Engine.FileSystems;
using Tedd.Defrag.Windows;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class FileSystemSupportTests
{
    [Theory]
    [InlineData("FAT")]
    [InlineData("FAT12")]
    [InlineData("fat16")]
    [InlineData("fat32")]
    public void FatVariantsHaveDedicatedCapabilitiesAndVolumeImplementation(string fileSystem)
    {
        var support = Assert.IsType<FatFileSystem>(FileSystemCapabilities.Get(fileSystem));
        Assert.True(support.UsesDirectoryScan);
        Assert.True(support.SupportsCustomRelocation);
        Assert.True(support.SupportsDirtyCheck);
        Assert.True(support.RequiresMoveVerification);
        Assert.Equal(Operation.MinimumWrite, support.DefaultDefrag);
        Assert.Equal(Operation.MinimumWrite, support.DefaultOptimization);
        foreach (var operation in Enum.GetValues<Operation>())
        {
            bool expected = operation is not (Operation.OptimizeMft or Operation.DirectoryIndexes or Operation.SlabConsolidate or Operation.ZeroFreeSpace);
            Assert.Equal(expected, support.Supports(operation));
        }
        var info = Info(fileSystem);
        using var volume = JobVolume.Open(new() { Volume = info.Root }, info);
        Assert.IsType<FatJobVolume>(volume);
        Assert.Throws<MovePreconditionException>(() => volume.ExecuteMove(
            new(1, @"V:\data.bin", ":ads", StreamFlags.None, 4096, 0, 0, [new(0, 0, 1)]),
            new(1, 0, 0, 0, 1, 1), new([], []), true));
    }

    [Fact]
    public void OtherFilesystemsKeepDistinctImplementations()
    {
        var ntfs = Assert.IsType<NtfsFileSystem>(FileSystemCapabilities.Get("ntfs"));
        Assert.False(ntfs.UsesDirectoryScan);
        Assert.Equal(Operation.MinimumWrite, ntfs.DefaultDefrag);
        Assert.Equal(Operation.MinimumWrite, ntfs.DefaultOptimization);
        foreach (var operation in Enum.GetValues<Operation>()) Assert.True(ntfs.Supports(operation));
        var refs = Assert.IsType<RefsFileSystem>(FileSystemCapabilities.Get("rEfS"));
        Assert.True(refs.UsesDirectoryScan);
        Assert.True(refs.SupportsCustomRelocation);
        Assert.True(refs.SupportsDirtyCheck);
        Assert.True(refs.RequiresMoveVerification);
        Assert.Equal(Operation.MinimumWrite, refs.DefaultDefrag);
        Assert.Equal(Operation.MinimumWrite, refs.DefaultOptimization);
        foreach (var operation in Enum.GetValues<Operation>())
        {
            bool expected = operation is not (Operation.OptimizeMft or Operation.DirectoryIndexes or Operation.ZeroFreeSpace);
            Assert.Equal(expected, refs.Supports(operation));
        }
        using var volume = JobVolume.Open(new() { Volume = @"V:\" }, Info("ReFS"));
        Assert.IsType<RefsJobVolume>(volume);
        Assert.Throws<MovePreconditionException>(() => volume.ExecuteMove(
            new(1, @"V:\data.bin", ":ads", StreamFlags.None, 4096, 0, 0, [new(0, 0, 1)]),
            new(1, 0, 0, 0, 1, 1), new([], []), true));
        Assert.False(ntfs.Supports((Operation)999));
        Assert.False(refs.Supports((Operation)999));
        Assert.False(FileSystemCapabilities.Supports("FAT", (Operation)999));
    }

    [Theory]
    [InlineData("exFAT")]
    [InlineData("FAT64")]
    [InlineData("UDF")]
    [InlineData("")]
    public void UnsupportedFilesystemsNeverFallBackToNtfs(string fileSystem)
    {
        Assert.False(FileSystemCapabilities.IsSupported(fileSystem));
        Assert.Throws<NotSupportedException>(() => JobVolume.Open(new() { Volume = @"V:\" }, Info(fileSystem)));
    }

    [Fact]
    public void ScannersRejectTheWrongFilesystemBeforeOpeningAVolume()
    {
        Assert.Throws<NotSupportedException>(() => new FatScanner().Scan(Info("NTFS"), new(), (_, _, _) => { }, () => { }, default));
        Assert.Throws<NotSupportedException>(() => new RefsScanner().Scan(Info("FAT32"), new(), (_, _, _) => { }, () => { }, default));
    }

    private static VolumeInfo Info(string fileSystem) => new("fixture", @"V:\", "fixture", fileSystem, 409600, 40960, 4096, true, true, [], "fixture");
}
