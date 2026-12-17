using Tedd.Defrag.Core;
using Tedd.Defrag.Core.FileSystems;

namespace Tedd.Defrag.Engine.FileSystems;

public sealed class FatDefragger : ClusterRelocationDefragger
{
    public override bool Supports(FileSystemSupport fileSystem, Operation operation) =>
        fileSystem is FatFileSystem &&
        operation is not (Operation.Analyze or Operation.ZeroFreeSpace) &&
        !FileSystemCapabilities.IsWindowsMaintenance(operation) &&
        fileSystem.Supports(operation);
}
