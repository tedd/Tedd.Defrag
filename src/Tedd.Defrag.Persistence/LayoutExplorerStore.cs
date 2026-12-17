using System.Text;
using Tedd.Defrag.Core;

namespace Tedd.Defrag.Persistence;

/// <summary>Holds a worker's detailed layout in memory and returns bounded region queries.</summary>
public sealed class LayoutExplorerStore(JobStore store)
{
    private const int MaximumFiles = 500;
    private readonly object _sync = new();
    private readonly Queue<ClusterRange> _activity = new();
    private VolumeLayout? _layout;

    public void Save(Guid id, VolumeLayout layout)
    {
        var target = store.Layouts.GetOrAdd(id, _ => new LayoutExplorerStore(store));
        lock (target._sync)
        {
            // PathTree and StringSlab are immutable; CloneForSnapshot shares them and clones only mutable entries/extents.
            target._layout = layout with { Bitmap = (byte[])layout.Bitmap.Clone(), Table = layout.Table.CloneForSnapshot() };
            target._activity.Clear();
        }
    }

    public void Clear(Guid id) => store.Layouts.TryRemove(id, out _);

    public MapRegion Explore(Guid id, long start, long length, int cellCount, bool includeFiles,
        string? selectedPath = null, ulong? selectedFileId = null, string? selectedStream = null)
    {
        if (id == Guid.Empty || cellCount is < 0 or > 65536 || selectedPath?.Length > 32760)
            throw new ArgumentException("Invalid layout query.");
        if (!store.Layouts.TryGetValue(id, out var target))
            throw new InvalidOperationException(BrokerProtocol.LayoutUnavailableMessage);
        lock (target._sync)
            return Query(target._layout!, target._activity, start, length, cellCount, includeFiles, selectedPath, selectedFileId, selectedStream);
    }

    private static MapRegion Query(VolumeLayout layout, IEnumerable<ClusterRange> activity, long start, long length, int cellCount, bool includeFiles,
        string? selectedPath, ulong? selectedFileId, string? selectedStream)
    {
        long totalClusters = layout.TotalClusters;
        if (totalClusters <= 0 || totalClusters > (long)layout.Bitmap.Length * 8)
            throw new InvalidDataException("The detailed layout geometry is invalid.");
        start = Math.Clamp(start, 0, totalClusters - 1);
        length = length <= 0 ? totalClusters - start : Math.Clamp(length, 1, totalClusters - start);
        long end = start + length;
        var cells = new MapCell[cellCount];
        long step = cellCount == 0 ? 1 : Math.Max(1, (length + cellCount - 1) / cellCount);
        for (int i = 0; i < cells.Length; i++)
        {
            long position = start + i * step, count = Math.Clamp(end - position, 0, step);
            if (count > 0) cells[i] = new(count, BitmapOperations.CountRange(layout.Bitmap, position, count), 0, 0, 0, 0, 0);
        }
        var files = new List<ClusterFile>();
        int matchingFiles = 0, returnedTextBytes = 0;
        MapFileSelection? selection = null;
        var table = layout.Table;
        Span<char> pathBuf = stackalloc char[512];
        for (int index = 0; index < table.Count; index++)
        {
            ref readonly FileEntry file = ref table[index];
            ReadOnlySpan<Extent> extents = table.GetExtents(index);
            long clusters = 0, overlap = 0;
            foreach (var extent in extents)
            {
                if (extent.IsSparse) continue;
                clusters += extent.Length;
                overlap += Math.Max(0, Math.Min(extent.End, end) - Math.Max(extent.Lcn, start));
                AddSemantic(cells, start, length, extent, file.Fragmented, file.Flags);
            }
            if (includeFiles && overlap > 0)
            {
                matchingFiles++;
                int textBytes = table.Paths.GetPathUtf8ByteCount(file.Path) + table.Strings.GetUtf8ByteCount(file.StreamName);
                if (files.Count < MaximumFiles && returnedTextBytes + textBytes <= 1_000_000)
                {
                    files.Add(new(file.FileId, table.FormatPath(index), table.FormatStreamName(index), file.Size, clusters, overlap, extents.Length, Status(in file)));
                    returnedTextBytes += textBytes;
                }
            }
            bool identityMatch = selectedFileId == file.FileId && string.Equals(table.FormatStreamName(index), selectedStream ?? "", StringComparison.Ordinal);
            bool pathMatch = false;
            if (selectedPath != null)
            {
                if (table.TryFormatPath(index, pathBuf, out int written))
                    pathMatch = pathBuf.Slice(0, written).Equals(selectedPath.AsSpan(), StringComparison.OrdinalIgnoreCase);
                else
                    pathMatch = string.Equals(table.FormatPath(index), selectedPath, StringComparison.OrdinalIgnoreCase);
            }
            if (identityMatch || pathMatch)
            {
                var rangeList = new List<ClusterRange>(Math.Min(extents.Length, 65536));
                foreach (var e in extents)
                {
                    if (!e.IsSparse)
                    {
                        rangeList.Add(new ClusterRange(e.Lcn, e.Length));
                        if (rangeList.Count == 65536) break;
                    }
                }
                string streamName = table.FormatStreamName(index);
                var candidate = new MapFileSelection(file.FileId, table.FormatPath(index), streamName, file.Size, clusters,
                    extents.Length, Status(in file), rangeList.ToArray());
                if (identityMatch || selection == null || selection.Stream.Length > 0 && streamName.Length == 0) selection = candidate;
            }
        }
        foreach (var range in activity)
        {
            if (cellCount == 0) break;
            long a = Math.Max(start, range.Start), b = Math.Min(end, range.End);
            if (a >= b) continue;
            for (int i = (int)((a - start) / step); i < cellCount && start + i * step < b; i++)
                cells[i] = cells[i] with { Verified = Math.Min(b, start + (i + 1) * step) - Math.Max(a, start + i * step) };
        }
        return new(start, length, totalClusters, cells, files.ToArray(), matchingFiles, selection);
    }

    internal void Apply(PlannedMove move)
    {
        lock (_sync)
        {
            if (_layout == null || (uint)move.FileIndex >= (uint)_layout.Table.Count) return;
            if (_layout.Table[move.FileIndex].FileId != move.FileId) return;
            _layout.Table.ApplyMove(move.FileIndex, move.Vcn, move.DestinationLcn, move.Clusters);
            BitmapOperations.SetRange(_layout.Bitmap, move.SourceLcn, move.Clusters, false);
            BitmapOperations.SetRange(_layout.Bitmap, move.DestinationLcn, move.Clusters, true);
            if (_activity.Count == 256) _activity.Dequeue();
            _activity.Enqueue(new(move.DestinationLcn, move.Clusters));
        }
    }

    private static string Status(in FileEntry file) => file.Movable ? "Eligible" : file.Flags.ToString();

    private static void AddSemantic(MapCell[] cells, long start, long length, Extent extent, bool fragmented, StreamFlags flags)
    {
        if (cells.Length == 0 || extent.IsSparse) return;
        long a = Math.Max(start, extent.Lcn), b = Math.Min(start + length, extent.End);
        if (a >= b) return;
        long step = Math.Max(1, (length + cells.Length - 1) / cells.Length);
        int first = (int)((a - start) / step), last = (int)((b - 1 - start) / step);
        bool metadata = (flags & (StreamFlags.Metadata | StreamFlags.Directory)) != 0;
        bool excluded = (flags & (StreamFlags.Sparse | StreamFlags.Compressed | StreamFlags.Encrypted | StreamFlags.ReparsePoint |
            StreamFlags.Incomplete | StreamFlags.HardLinked | StreamFlags.Excluded | StreamFlags.Resident | StreamFlags.AnalysisOnly)) != 0;
        for (int i = first; i <= last && i < cells.Length; i++)
        {
            long overlap = Math.Min(b, start + (i + 1) * step) - Math.Max(a, start + i * step);
            ref var cell = ref cells[i];
            cell = cell with
            {
                Fragmented = Math.Min(cell.Allocated, cell.Fragmented + (fragmented ? overlap : 0)),
                Metadata = Math.Min(cell.Allocated, cell.Metadata + (metadata ? overlap : 0)),
                Excluded = Math.Min(cell.Allocated, cell.Excluded + (excluded ? overlap : 0))
            };
        }
    }
}
