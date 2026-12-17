namespace Tedd.Defrag.Visualization;

/// <summary>
/// Maps 1D cell indices onto a tiled 2D Hilbert space-filling curve so contiguous
/// clusters form compact visual islands while filling wide aspect-ratio viewports.
/// </summary>
public static class HilbertCurve
{
    public readonly record struct Layout(int TilesX, int Order, int TileSide, int Columns, int Rows, int Capacity);

    /// <summary>Computes a tiled Hilbert grid that fits <paramref name="cellCount"/> cells in the given viewport aspect ratio.</summary>
    public static Layout ComputeLayout(int cellCount, float width, float height)
    {
        if (cellCount <= 0 || width <= 0 || height <= 0)
            return new(1, 0, 1, 1, 1, 1);

        int tilesX = Math.Clamp((int)Math.Round(width / Math.Max(1f, height)), 1, 4);
        int perTile = (cellCount + tilesX - 1) / tilesX;

        int order = 1;
        int side = 2;
        while (side * side < perTile && order < 9)
        {
            order++;
            side <<= 1;
        }

        // If a single tile already comfortably holds everything at small counts, collapse unused tiles.
        while (tilesX > 1 && (tilesX - 1) * side * side >= cellCount)
            tilesX--;

        return new(tilesX, order, side, tilesX * side, side, tilesX * side * side);
    }

    /// <summary>Maps a 1D index within a tiled Hilbert layout to 2D grid coordinates (x, y).</summary>
    public static (int X, int Y) IndexToPoint(in Layout layout, int index)
    {
        int tileCap = layout.TileSide * layout.TileSide;
        if (tileCap <= 1 || index < 0) return (0, 0);
        int tile = Math.Clamp(index / tileCap, 0, layout.TilesX - 1);
        int local = index - tile * tileCap;
        var (lx, ly) = D2XY(layout.TileSide, local);
        // Flip every odd tile vertically so the curve connects smoothly across tile boundaries.
        if ((tile & 1) == 1) ly = layout.TileSide - 1 - ly;
        return (tile * layout.TileSide + lx, ly);
    }

    /// <summary>Maps a 2D grid coordinate (x, y) back to its 1D cell index.</summary>
    public static int PointToIndex(in Layout layout, int x, int y)
    {
        if (x < 0 || y < 0 || x >= layout.Columns || y >= layout.Rows) return -1;
        int tile = x / layout.TileSide;
        int lx = x - tile * layout.TileSide;
        int ly = (tile & 1) == 1 ? layout.TileSide - 1 - y : y;
        int local = XY2D(layout.TileSide, lx, ly);
        return tile * layout.TileSide * layout.TileSide + local;
    }

    /// <summary>Standard Hilbert distance-to-(x,y) mapping for a power-of-two side length <paramref name="n"/>.</summary>
    public static (int X, int Y) D2XY(int n, int d)
    {
        int x = 0, y = 0;
        int t = d;
        for (int s = 1; s < n; s <<= 1)
        {
            int rx = 1 & (t >> 1);
            int ry = 1 & (t ^ rx);
            Rotate(s, ref x, ref y, rx, ry);
            x += s * rx;
            y += s * ry;
            t >>= 2;
        }
        return (x, y);
    }

    /// <summary>Standard Hilbert (x,y)-to-distance mapping for a power-of-two side length <paramref name="n"/>.</summary>
    public static int XY2D(int n, int x, int y)
    {
        int d = 0;
        for (int s = n >> 1; s > 0; s >>= 1)
        {
            int rx = (x & s) > 0 ? 1 : 0;
            int ry = (y & s) > 0 ? 1 : 0;
            d += s * s * ((3 * rx) ^ ry);
            Rotate(s, ref x, ref y, rx, ry);
        }
        return d;
    }

    private static void Rotate(int n, ref int x, ref int y, int rx, int ry)
    {
        if (ry != 0) return;
        if (rx == 1)
        {
            x = n - 1 - x;
            y = n - 1 - y;
        }
        (x, y) = (y, x);
    }
}
