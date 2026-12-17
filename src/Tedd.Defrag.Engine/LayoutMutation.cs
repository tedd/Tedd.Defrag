using Tedd.Defrag.Core;
using Tedd.Defrag.Windows;

namespace Tedd.Defrag.Engine;

public static class LayoutMutation
{
    public static bool Matches(ReadOnlySpan<Extent> extents, long vcn, long lcn, long count)
    {
        foreach (var e in extents)
            if (e.Vcn <= vcn && count > 0 && vcn - e.Vcn <= e.Length - count && e.Lcn >= 0 && e.Lcn + vcn - e.Vcn == lcn) return true;
        return false;
    }
    public static void Apply(VolumeLayout layout, PlannedMove move)
    {
        ReadOnlySpan<Extent> extents = layout.Table.GetExtents(move.FileIndex);
        if (!Matches(extents, move.Vcn, move.SourceLcn, move.Clusters) || BitmapOperations.CountRange(layout.Bitmap, move.DestinationLcn, move.Clusters) != 0)
            throw new InvalidOperationException("Layout update precondition failed.");
        layout.Table.ApplyMove(move.FileIndex, move.Vcn, move.DestinationLcn, move.Clusters);
        BitmapOperations.SetRange(layout.Bitmap, move.SourceLcn, move.Clusters, false);
        BitmapOperations.SetRange(layout.Bitmap, move.DestinationLcn, move.Clusters, true);
    }
}
