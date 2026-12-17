namespace Tedd.Defrag.Core.FileSystems;

public sealed class RefsFileSystem : FileSystemSupport
{
    public override string Name => "ReFS";
    public override bool Matches(string fileSystem) => fileSystem.Equals(Name, StringComparison.OrdinalIgnoreCase);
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
        Operation.SlabConsolidate or
        Operation.WindowsDefrag or
        Operation.Automatic;
    public override bool UsesDirectoryScan => true;
    public override bool SupportsCustomRelocation => true;
    public override bool SupportsDeduplication => true;
    public override bool RequiresMoveVerification => true;
    public override string CoverageDescription => "ReFS file coverage includes accessible unnamed data streams. Filesystem metadata, named streams, reparse targets and block-cloned/shared extents are not relocated; fragmentation totals describe observed streams only.";
}
