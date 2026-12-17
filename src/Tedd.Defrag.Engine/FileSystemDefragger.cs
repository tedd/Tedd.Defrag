using Tedd.Defrag.Core.FileSystems;
using Tedd.Defrag.Engine.FileSystems;

namespace Tedd.Defrag.Engine;

public static class FileSystemDefragger
{
    private static readonly IFileSystemDefragger Ntfs = new NtfsDefragger();

    public static IFileSystemDefragger? Find(FileSystemSupport fileSystem) => fileSystem switch
    {
        NtfsFileSystem => Ntfs,
        _ => null
    };

    public static IFileSystemDefragger Get(FileSystemSupport fileSystem) => Find(fileSystem)
        ?? throw new NotSupportedException($"No custom defragmentation implementation is registered for {fileSystem.Name}.");
}
