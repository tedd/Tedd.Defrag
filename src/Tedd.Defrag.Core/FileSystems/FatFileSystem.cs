namespace Tedd.Defrag.Core.FileSystems;

public sealed class FatFileSystem : FileSystemSupport
{
    public override string Name => "FAT";
    public override bool Matches(string fileSystem) => fileSystem.Equals("FAT", StringComparison.OrdinalIgnoreCase) ||
        fileSystem.Equals("FAT12", StringComparison.OrdinalIgnoreCase) || fileSystem.Equals("FAT16", StringComparison.OrdinalIgnoreCase) ||
        fileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase);
    public override bool Supports(Operation operation) => operation is
        Operation.Analyze or
        Operation.MinimumWrite or
        Operation.FilesOnly or
        Operation.Pack or
        Operation.PackAndDefrag or
        Operation.Alphabetical or
        Operation.Size or
        Operation.Created or
        Operation.Modified or
        Operation.Extension or
        Operation.DirectoryLocality or
        Operation.PrepareShrink or
        Operation.ReTrim or
        Operation.WindowsDefrag or
        Operation.Automatic;
    public override bool UsesDirectoryScan => true;
    public override bool SupportsCustomRelocation => true;
    public override bool RequiresMoveVerification => true;
    public override string CoverageDescription => "FAT file coverage includes accessible file data. Directory allocation and filesystem metadata are not enumerated; fragmentation totals describe observed files only.";
}
