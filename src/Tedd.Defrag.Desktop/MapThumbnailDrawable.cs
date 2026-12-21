using Tedd.Defrag.Core;
using Tedd.Defrag.Visualization;

namespace Tedd.Defrag.Desktop;

/// <summary>Static whole-volume cluster map thumbnail for reports.</summary>
public sealed class MapThumbnailDrawable : IDrawable
{
    public MapCell[] Cells { get; set; } = [];
    public MapPalette Palette { get; set; } = MapPalette.Dark;

    public void Draw(ICanvas canvas, RectF bounds)
    {
        canvas.Antialias = false;
        canvas.FillColor = ToColor(Palette.Canvas);
        canvas.FillRoundedRectangle(bounds, 6);
        int count = Cells.Length;
        while (count > 0 && Cells[count - 1].Clusters == 0) count--;
        if (count == 0 || bounds.Width <= 4 || bounds.Height <= 4) return;

        RectF area = bounds.Inflate(-3, -3);
        // Choose a near-square cell grid that fills the thumbnail's aspect ratio.
        float side = MathF.Sqrt(area.Width * area.Height / count);
        int columns = Math.Clamp((int)MathF.Ceiling(area.Width / side), 1, count);
        int rows = (count + columns - 1) / columns;
        float cellWidth = area.Width / columns, cellHeight = area.Height / rows;

        for (int row = 0; row < rows; row++)
        {
            int first = row * columns, last = Math.Min(count, first + columns);
            float y = area.Y + row * cellHeight;
            // Merge horizontal runs of equal colour to limit draw calls on large maps.
            for (int i = first; i < last;)
            {
                uint color = MapAggregator.Color(Cells[i], Palette);
                int end = i + 1;
                while (end < last && MapAggregator.Color(Cells[end], Palette) == color) end++;
                canvas.FillColor = ToColor(color);
                canvas.FillRectangle(area.X + (i - first) * cellWidth, y, (end - i) * cellWidth + 0.5f, cellHeight + 0.5f);
                i = end;
            }
        }
    }

    private static Color ToColor(uint argb) => Color.FromRgba((byte)(argb >> 16), (byte)(argb >> 8), (byte)argb, (byte)(argb >> 24));
}
