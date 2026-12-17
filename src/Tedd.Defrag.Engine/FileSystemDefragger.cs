using Tedd.Defrag.Core.FileSystems;
using Tedd.Defrag.Engine.FileSystems;

namespace Tedd.Defrag.Engine;

public static class FileSystemDefragger
{
    private static readonly IFileSystemDefragger Ntfs = new NtfsDefragger();
    private static readonly IFileSystemDefragger Fat = new FatDefragger();
    private static readonly IFileSystemDefragger Refs = new RefsDefragger();

    public static IFileSystemDefragger? Find(FileSystemSupport fileSystem) => fileSystem switch
    {
        NtfsFileSystem => Ntfs,
        FatFileSystem => Fat,
        RefsFileSystem => Refs,
        _ => null
    };

    public static IFileSystemDefragger Get(FileSystemSupport fileSystem) => Find(fileSystem)
        ?? throw new NotSupportedException($"No custom defragmentation implementation is registered for {fileSystem.Name}.");
}
