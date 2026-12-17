namespace Tedd.Defrag.Core.FileSystems;

public abstract class FileSystemSupport
{
    public abstract string Name { get; }
    public abstract bool Matches(string fileSystem);
    public abstract bool Supports(Operation operation);
    public abstract bool UsesDirectoryScan { get; }
    public virtual bool SupportsCustomRelocation => !UsesDirectoryScan;
    public virtual bool SupportsCompression => false;
    public virtual bool SupportsDeduplication => false;
    public virtual bool SupportsDirtyCheck => SupportsCustomRelocation;
    public virtual bool RequiresMoveVerification => false;
    public abstract string CoverageDescription { get; }
    public Operation DefaultDefrag => SupportsCustomRelocation ? Operation.MinimumWrite : Operation.WindowsDefrag;
    public Operation DefaultOptimization => SupportsCustomRelocation ? Operation.MinimumWrite : Operation.Automatic;
}
