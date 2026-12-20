using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Tedd.Defrag.Core;
using Tedd.Defrag.Visualization;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using WinColor = Windows.UI.Color;
using WinRect = Windows.Foundation.Rect;

namespace Tedd.Defrag.Desktop;

/// <summary>
/// GPU-accelerated Win2D (Direct2D/Direct3D 11) disk map renderer featuring Linear, Hilbert, and Radial Platter
/// modes, micro-beveled tile shaders, real Gaussian GPU bloom, animated Bézier relocation arcs with comet sparks,
/// extent-link connectors, and a glassmorphic floating HUD tooltip.
/// </summary>
public sealed class GpuDiskMapRenderer : IDisposable
{
    private const float MapPadding = 8f;
    private const float OverlayBloomMargin = 140f;
    private const float VisibleEdgeTolerance = 4f;

    public MapPalette Palette { get; set; } = MapPalette.Dark;
    public bool IsDark { get; set; } = true;
    public MapViewMode ViewMode { get; set; } = MapViewMode.Linear;
    public MapCell[] Cells { get; private set; } = [];
    public string EmptyMessage { get; set; } = "Select a volume to begin.";
    public long StartCluster { get; private set; }
    public long ClusterCount { get; private set; }
    public long TotalClusters { get; private set; }
    public int BytesPerCluster { get; set; }
    public bool IsSampled { get; private set; }
    public MapAnimationState Animation { get; } = new();

    private readonly List<int> _highlightedCells = [];
    private readonly HashSet<int> _highlightedSet = [];
    private readonly RadialPlatterLayout _radial = new();
    private HilbertCurve.Layout _hilbertLayout;

    private float _width, _height;
    private int _columns, _rows;
    private int _selectionStart = -1, _selectionEnd = -1;
    private int _hoveredCell = -1;
    private float _hoverPointerX, _hoverPointerY;

    // Reusable CPU staging buffers (zero per-frame allocations)
    private uint[] _cellBgra = [];
    private uint[] _gridBgra = [];
    private byte[] _uploadBytes = [];

    // GPU resources (owned and released cleanly)
    private CanvasBitmap? _cellTexture;
    private int _texCols, _texRows;
    private CanvasRenderTarget? _bloomTarget;
    private int _bloomWidth, _bloomHeight;
    private CanvasRenderTarget? _overlayBloomTarget;
    private int _overlayBloomWidth, _overlayBloomHeight;
    private CanvasRenderTarget? _bevelTile;
    private bool _bevelTileDark;
    private CanvasTextFormat? _hudTitleFormat;
    private CanvasTextFormat? _hudBodyFormat;
    private CanvasTextFormat? _modeLabelFormat;

    public bool HasOverlayEffects =>
        ActiveCellCount() > 0 &&
        (Animation.Arcs.Count > 0 || Animation.Ripples.Count > 0 || _highlightedCells.Count > 1);

    public void SetRegion(long start, long count, long total, MapCell[] cells, bool sampled = false, bool snap = false)
    {
        bool volumeChanged = TotalClusters != Math.Max(0, total);
        TotalClusters = Math.Max(0, total);
        Cells = cells;
        IsSampled = sampled;
        if (TotalClusters == 0)
        {
            StartCluster = ClusterCount = 0;
            Animation.Reset();
            _highlightedCells.Clear();
            _highlightedSet.Clear();
            ClearSelection();
            return;
        }
        StartCluster = Math.Clamp(start, 0, TotalClusters - 1);
        ClusterCount = Math.Clamp(count, 1, TotalClusters - StartCluster);
        if (volumeChanged)
        {
            _highlightedCells.Clear();
            _highlightedSet.Clear();
            ClearSelection();
        }
        Animation.SyncCells(Cells, Palette, snap: snap || volumeChanged);
    }

    public void Reset(MapCell[] cells, long total, bool snap = false)
        => SetRegion(0, Math.Max(1, total), total, cells, sampled: false, snap: snap);

    public void SetPalette(MapPalette palette, bool isDark)
    {
        Palette = palette;
        IsDark = isDark;
        if (Cells.Length > 0)
            Animation.SyncCells(Cells, Palette, snap: false);
    }

    public void SetHighlight(IEnumerable<ClusterRange> ranges)
    {
        _highlightedCells.Clear();
        _highlightedSet.Clear();
        if (Cells.Length == 0 || ClusterCount == 0) return;
        long step = Math.Max(1, (ClusterCount + Cells.Length - 1) / Cells.Length);
        long end = StartCluster + ClusterCount;
        foreach (var range in ranges)
        {
            long a = Math.Max(StartCluster, range.Start);
            long b = Math.Min(end, range.End);
            if (a >= b) continue;
            int first = (int)((a - StartCluster) / step);
            int last = (int)((b - 1 - StartCluster) / step);
            for (int i = first; i <= last && i < Cells.Length; i++)
            {
                if (_highlightedSet.Add(i))
                    _highlightedCells.Add(i);
            }
        }
        _highlightedCells.Sort();
    }

    public void SetSelection(int start, int end) { _selectionStart = start; _selectionEnd = end; }
    public void ClearSelection() { _selectionStart = _selectionEnd = -1; }

    public void SetHover(int cellIndex, float x, float y)
    {
        _hoveredCell = cellIndex;
        _hoverPointerX = x;
        _hoverPointerY = y;
        Animation.SetHover(cellIndex >= 0, x, y);
    }

    public void ClearHover()
    {
        _hoveredCell = -1;
        Animation.SetHover(false, _hoverPointerX, _hoverPointerY);
    }

    public void SetViewport(float width, float height)
    {
        _width = width;
        _height = height;
        UpdateGeometry();
    }

    public ClusterRange CellRange(int index)
    {
        if (index < 0 || index >= Cells.Length || ClusterCount <= 0) return default;
        long step = Math.Max(1, (ClusterCount + Cells.Length - 1) / Cells.Length);
        long start = StartCluster + index * step;
        return start >= StartCluster + ClusterCount ? default : new(start, Math.Min(step, StartCluster + ClusterCount - start));
    }

    public long ClusterAt(float x, float y)
    {
        int index = Hit(x, y);
        var range = CellRange(index);
        return range.Length == 0 ? -1 : range.Start + range.Length / 2;
    }

    private int ActiveCellCount()
    {
        int count = Cells.Length;
        while (count > 0 && Cells[count - 1].Clusters == 0) count--;
        return count;
    }

    private WinRect MapRect()
    {
        float w = MathF.Max(1f, _width - MapPadding * 2f);
        float h = MathF.Max(1f, _height - MapPadding * 2f);
        return new WinRect(MapPadding, MapPadding, w, h);
    }

    private void UpdateGeometry()
    {
        int count = ActiveCellCount();
        var rect = MapRect();
        if (count == 0 || rect.Width <= 1 || rect.Height <= 1)
        {
            _columns = _rows = 0;
            return;
        }

        (_columns, _rows) = MapRasterizer.Grid(count, (int)rect.Width, (int)rect.Height);
        _hilbertLayout = HilbertCurve.ComputeLayout(count, (float)rect.Width, (float)rect.Height);
        _radial.Update(count, _width, _height);
    }

    public int Hit(float x, float y)
    {
        int count = ActiveCellCount();
        if (count == 0 || _width <= 0 || _height <= 0) return -1;
        UpdateGeometry();

        if (ViewMode == MapViewMode.Radial)
            return _radial.HitTest(x, y);

        var rect = MapRect();
        if (x < rect.Left || y < rect.Top || x >= rect.Right || y >= rect.Bottom) return -1;
        float nx = (float)((x - rect.Left) / rect.Width);
        float ny = (float)((y - rect.Top) / rect.Height);

        if (ViewMode == MapViewMode.Hilbert)
        {
            int hx = Math.Clamp((int)(nx * _hilbertLayout.Columns), 0, _hilbertLayout.Columns - 1);
            int hy = Math.Clamp((int)(ny * _hilbertLayout.Rows), 0, _hilbertLayout.Rows - 1);
            int idx = HilbertCurve.PointToIndex(_hilbertLayout, hx, hy);
            return idx >= 0 && idx < count ? idx : -1;
        }

        if (_columns == 0 || _rows == 0) return -1;
        int col = Math.Clamp((int)(nx * _columns), 0, _columns - 1);
        int row = Math.Clamp((int)(ny * _rows), 0, _rows - 1);
        int display = row * _columns + col;
        return display < count ? display : -1;
    }

    public Vector2 CellCenter(int index)
    {
        int count = ActiveCellCount();
        if (index < 0 || index >= count) return new(_width * 0.5f, _height * 0.5f);

        if (ViewMode == MapViewMode.Radial)
        {
            var (px, py, _, _) = _radial.CellCenter(index);
            return new(px, py);
        }

        var rect = MapRect();
        if (ViewMode == MapViewMode.Hilbert)
        {
            var (hx, hy) = HilbertCurve.IndexToPoint(_hilbertLayout, index);
            float cw = (float)rect.Width / Math.Max(1, _hilbertLayout.Columns);
            float ch = (float)rect.Height / Math.Max(1, _hilbertLayout.Rows);
            return new((float)rect.Left + (hx + 0.5f) * cw, (float)rect.Top + (hy + 0.5f) * ch);
        }

        if (_columns == 0 || _rows == 0) return new(_width * 0.5f, _height * 0.5f);
        int col = index % _columns;
        int row = index / _columns;
        float w = (float)rect.Width / _columns;
        float h = (float)rect.Height / _rows;
        return new((float)rect.Left + (col + 0.5f) * w, (float)rect.Top + (row + 0.5f) * h);
    }

    private WinRect CellRect(int index)
    {
        var rect = MapRect();
        if (ViewMode == MapViewMode.Hilbert)
        {
            var (hx, hy) = HilbertCurve.IndexToPoint(_hilbertLayout, index);
            float cw = (float)rect.Width / Math.Max(1, _hilbertLayout.Columns);
            float ch = (float)rect.Height / Math.Max(1, _hilbertLayout.Rows);
            return new WinRect(rect.Left + hx * cw, rect.Top + hy * ch, cw, ch);
        }

        int col = index % Math.Max(1, _columns);
        int row = index / Math.Max(1, _columns);
        float w = (float)rect.Width / Math.Max(1, _columns);
        float h = (float)rect.Height / Math.Max(1, _rows);
        return new WinRect(rect.Left + col * w, rect.Top + row * h, w, h);
    }

    public void CreateResources(CanvasControl sender)
    {
        DisposeGpuResources();
        _hudTitleFormat = new CanvasTextFormat
        {
            FontFamily = "Segoe UI",
            FontSize = 11.5f,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        _hudBodyFormat = new CanvasTextFormat
        {
            FontFamily = "Segoe UI",
            FontSize = 10.5f
        };
        _modeLabelFormat = new CanvasTextFormat
        {
            FontFamily = "Segoe UI",
            FontSize = 9.5f,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
    }

    public void CreateOverlayResources(CanvasControl sender) => DisposeOverlayResources();

    /// <summary>
    /// Draws unclipped jump visuals (relocation arcs, comet sparks, arrival ripples, and extent-link
    /// connectors) with their GPU bloom onto a full-window overlay above the workspace chrome.
    /// Returns true if anything was rendered.
    /// </summary>
    public bool DrawOverlay(CanvasControl sender, CanvasDrawingSession ds, Vector2 mapOffset, float mapWidth, float mapHeight, WinRect? visibleClipInOverlay)
    {
        float overlayWidth = (float)sender.ActualWidth;
        float overlayHeight = (float)sender.ActualHeight;
        if (!(overlayWidth > 1f && overlayHeight > 1f && mapWidth > 1f && mapHeight > 1f))
            return false;

        if (!HasOverlayEffects)
            return false;

        if (MathF.Abs(_width - mapWidth) > 0.5f || MathF.Abs(_height - mapHeight) > 0.5f)
        {
            _width = mapWidth;
            _height = mapHeight;
        }
        UpdateGeometry();

        WinRect? localVisibleRect = null;
        if (visibleClipInOverlay is { } clip)
        {
            float left = (float)clip.Left - mapOffset.X - VisibleEdgeTolerance;
            float top = (float)clip.Top - mapOffset.Y - VisibleEdgeTolerance;
            float right = (float)clip.Right - mapOffset.X + VisibleEdgeTolerance;
            float bottom = (float)clip.Bottom - mapOffset.Y + VisibleEdgeTolerance;
            if (right <= 0f || bottom <= 0f || left >= _width || top >= _height)
                return false;
            localVisibleRect = new WinRect(left, top, MathF.Max(0f, right - left), MathF.Max(0f, bottom - top));
        }

        // Render Gaussian bloom into a padded region surrounding the drive map so arcs/ripples
        // can soar above surrounding cards and headers without clipping or full-screen overdraw.
        float regionLeft = MathF.Max(0f, mapOffset.X - OverlayBloomMargin);
        float regionTop = MathF.Max(0f, mapOffset.Y - OverlayBloomMargin);
        float regionRight = MathF.Min(overlayWidth, mapOffset.X + _width + OverlayBloomMargin);
        float regionBottom = MathF.Min(overlayHeight, mapOffset.Y + _height + OverlayBloomMargin);
        float regionW = regionRight - regionLeft;
        float regionH = regionBottom - regionTop;

        if (regionW > 1f && regionH > 1f)
        {
            int bw = Math.Max(64, (int)(regionW * 0.5f));
            int bh = Math.Max(32, (int)(regionH * 0.5f));
            if (_overlayBloomTarget == null || _overlayBloomWidth != bw || _overlayBloomHeight != bh ||
                !Equals(_overlayBloomTarget.Device, sender.Device))
            {
                _overlayBloomTarget?.Dispose();
                _overlayBloomTarget = new CanvasRenderTarget(sender, bw, bh, 96f);
                _overlayBloomWidth = bw;
                _overlayBloomHeight = bh;
            }

            using (var bds = _overlayBloomTarget.CreateDrawingSession())
            {
                bds.Clear(WinColor.FromArgb(0, 0, 0, 0));
                bds.Transform =
                    Matrix3x2.CreateTranslation(mapOffset.X - regionLeft, mapOffset.Y - regionTop) *
                    Matrix3x2.CreateScale(bw / regionW, bh / regionH);

                DrawRelocationArcs(bds, isBloomPass: true, localVisibleRect);
                DrawArrivalRipples(bds, isBloomPass: true, localVisibleRect);
                if (_highlightedCells.Count > 1)
                    DrawExtentLinks(bds, isBloomPass: true, localVisibleRect);
            }

            using var blur = new GaussianBlurEffect
            {
                Source = _overlayBloomTarget,
                BlurAmount = IsDark ? 8.5f : 5.5f,
                Optimization = EffectOptimization.Speed,
                BorderMode = EffectBorderMode.Soft
            };

            var dest = new WinRect(regionLeft, regionTop, regionW, regionH);
            var src = new WinRect(0, 0, bw, bh);
            ds.DrawImage(blur, dest, src, IsDark ? 0.85f : 0.45f, CanvasImageInterpolation.Linear, CanvasComposite.SourceOver);
        }

        // Crisp foreground vectors above everything else
        var prevTransform = ds.Transform;
        ds.Transform = Matrix3x2.CreateTranslation(mapOffset.X, mapOffset.Y);
        if (_highlightedCells.Count > 1)
            DrawExtentLinks(ds, isBloomPass: false, localVisibleRect);
        DrawRelocationArcs(ds, isBloomPass: false, localVisibleRect);
        DrawArrivalRipples(ds, isBloomPass: false, localVisibleRect);
        ds.Transform = prevTransform;
        return true;
    }

    public void Draw(CanvasControl sender, CanvasDrawingSession ds)
    {
        _width = (float)sender.ActualWidth;
        _height = (float)sender.ActualHeight;
        if (!(_width > 1f && _height > 1f)) return;

        UpdateGeometry();
        DrawBackdrop(ds);

        int count = ActiveCellCount();
        if (count == 0) return;

        // Prepare smoothly interpolated cell colors
        if (_cellBgra.Length < count) _cellBgra = new uint[count];
        Animation.FillBgraColors(_cellBgra.AsSpan(0, count), Palette, IsDark);

        // Pass 1: Base hardware-accelerated visualization
        switch (ViewMode)
        {
            case MapViewMode.Linear:
                DrawLinearBase(sender, ds, count);
                break;
            case MapViewMode.Hilbert:
                DrawHilbertBase(sender, ds, count);
                break;
            case MapViewMode.Radial:
                DrawRadialBase(ds, count);
                break;
        }

        // Pass 2: Offscreen GPU Bloom pass (glowing active cells, relocation arcs, extent links, hover halo)
        DrawBloomAndEffects(sender, ds, count);

        // Pass 3: Crisp foreground vectors (selection borders, highlighted extents, HUD tooltip)
        DrawForegroundOverlays(ds, count);
        DrawFloatingHud(ds, count);
    }

    private void DrawBackdrop(CanvasDrawingSession ds)
    {
        var topColor = IsDark ? WinColor.FromArgb(255, 16, 26, 36) : WinColor.FromArgb(255, 224, 232, 238);
        var botColor = IsDark ? WinColor.FromArgb(255, 11, 19, 27) : WinColor.FromArgb(255, 208, 219, 227);
        using var bgBrush = new CanvasLinearGradientBrush(ds, topColor, botColor)
        {
            StartPoint = new Vector2(0, 0),
            EndPoint = new Vector2(0, _height)
        };
        ds.FillRoundedRectangle(0, 0, _width, _height, 8f, 8f, bgBrush);

        // Subtle radial ambient glow behind center
        var glowCenter = IsDark ? WinColor.FromArgb(32, 48, 130, 196) : WinColor.FromArgb(24, 255, 255, 255);
        using var radial = new CanvasRadialGradientBrush(ds, glowCenter, WinColor.FromArgb(0, 0, 0, 0))
        {
            Center = new Vector2(_width * 0.5f, _height * 0.5f),
            RadiusX = _width * 0.55f,
            RadiusY = _height * 0.65f
        };
        ds.FillRoundedRectangle(0, 0, _width, _height, 8f, 8f, radial);
    }

    private void DrawLinearBase(CanvasControl sender, CanvasDrawingSession ds, int count)
    {
        if (_columns <= 0 || _rows <= 0) return;
        int totalSlots = _columns * _rows;
        if (_gridBgra.Length < totalSlots) _gridBgra = new uint[totalSlots];
        _cellBgra.AsSpan(0, count).CopyTo(_gridBgra);
        if (count < totalSlots)
            _gridBgra.AsSpan(count, totalSlots - count).Fill(Palette.Canvas);

        UploadGridTexture(sender, _columns, _rows, _gridBgra.AsSpan(0, totalSlots));
        var rect = MapRect();
        if (_cellTexture != null)
        {
            ds.DrawImage(_cellTexture, rect, _cellTexture.Bounds, 1f, CanvasImageInterpolation.NearestNeighbor);
            DrawBevelOverlay(sender, ds, rect, _columns, _rows);
        }
    }

    private void DrawHilbertBase(CanvasControl sender, CanvasDrawingSession ds, int count)
    {
        int cols = _hilbertLayout.Columns;
        int rows = _hilbertLayout.Rows;
        if (cols <= 0 || rows <= 0) return;

        int totalSlots = cols * rows;
        if (_gridBgra.Length < totalSlots) _gridBgra = new uint[totalSlots];
        _gridBgra.AsSpan(0, totalSlots).Fill(Palette.Canvas);

        for (int i = 0; i < count; i++)
        {
            var (hx, hy) = HilbertCurve.IndexToPoint(_hilbertLayout, i);
            _gridBgra[hy * cols + hx] = _cellBgra[i];
        }

        UploadGridTexture(sender, cols, rows, _gridBgra.AsSpan(0, totalSlots));
        var rect = MapRect();
        if (_cellTexture != null)
        {
            ds.DrawImage(_cellTexture, rect, _cellTexture.Bounds, 1f, CanvasImageInterpolation.NearestNeighbor);
            DrawBevelOverlay(sender, ds, rect, cols, rows);
        }

        // Subtle tile boundary guides for multi-tile Hilbert layouts
        if (_hilbertLayout.TilesX > 1)
        {
            var dividerColor = IsDark ? WinColor.FromArgb(48, 160, 210, 255) : WinColor.FromArgb(55, 40, 70, 95);
            float tileW = (float)rect.Width / _hilbertLayout.TilesX;
            for (int t = 1; t < _hilbertLayout.TilesX; t++)
            {
                float x = (float)rect.Left + t * tileW;
                ds.DrawLine(x, (float)rect.Top, x, (float)rect.Bottom, dividerColor, 1f);
            }
        }
    }

    private void DrawRadialBase(CanvasDrawingSession ds, int count)
    {
        if (_radial.RingCount == 0) return;
        var center = new Vector2(_radial.CenterX, _radial.CenterY);

        // Outer platter bezel & metallic substrate
        var outerDisc = IsDark ? WinColor.FromArgb(255, 22, 34, 46) : WinColor.FromArgb(255, 196, 208, 218);
        var innerDisc = IsDark ? WinColor.FromArgb(255, 13, 21, 30) : WinColor.FromArgb(255, 218, 227, 234);
        using (var platterBrush = new CanvasRadialGradientBrush(ds, innerDisc, outerDisc)
        {
            Center = center,
            RadiusX = _radial.OuterRadius + 6f,
            RadiusY = _radial.OuterRadius + 6f
        })
        {
            ds.FillCircle(center, _radial.OuterRadius + 5f, platterBrush);
        }

        var bezelColor = IsDark ? WinColor.FromArgb(95, 120, 185, 235) : WinColor.FromArgb(110, 70, 96, 118);
        ds.DrawCircle(center, _radial.OuterRadius + 5f, bezelColor, 1.5f);

        // Draw concentric tracks with anti-aliased GPU arcs
        float strokeWidth = MathF.Max(1.5f, _radial.RingThickness - 1.2f);
        using var style = new CanvasStrokeStyle { StartCap = CanvasCapStyle.Flat, EndCap = CanvasCapStyle.Flat };

        for (int r = 0; r < _radial.RingCount; r++)
        {
            int ringStart = _radial.RingStart(r);
            int ringLen = _radial.RingCellCount(r);
            if (ringLen <= 0) continue;

            float radius = _radial.InnerRadius + (r + 0.5f) * _radial.RingThickness;
            float sweep = MathF.Tau / ringLen;
            float gap = MathF.Min(sweep * 0.14f, 0.012f);

            // Coalesce consecutive sectors of the same color into a single GPU arc for blazing speed
            int s = 0;
            while (s < ringLen)
            {
                int idx = ringStart + s;
                if (idx >= count) break;
                uint col = _cellBgra[idx];
                int run = 1;
                while (s + run < ringLen && ringStart + s + run < count && _cellBgra[ringStart + s + run] == col)
                    run++;

                float a0 = -MathF.PI * 0.5f + s * sweep + gap * 0.5f;
                float aSpan = run * sweep - gap;
                if (aSpan > 0.001f)
                {
                    using var pb = new CanvasPathBuilder(ds);
                    var startPt = new Vector2(center.X + MathF.Cos(a0) * radius, center.Y + MathF.Sin(a0) * radius);
                    pb.BeginFigure(startPt);
                    pb.AddArc(center, radius, radius, a0, aSpan);
                    pb.EndFigure(CanvasFigureLoop.Open);
                    using var geom = CanvasGeometry.CreatePath(pb);
                    ds.DrawGeometry(geom, ArgbToColor(col), strokeWidth, style);
                }

                s += run;
            }
        }

        // Subtle metallic center spindle hub
        var hubOuter = IsDark ? WinColor.FromArgb(255, 42, 60, 76) : WinColor.FromArgb(255, 175, 190, 202);
        var hubInner = IsDark ? WinColor.FromArgb(255, 18, 28, 38) : WinColor.FromArgb(255, 226, 234, 240);
        using (var hubBrush = new CanvasRadialGradientBrush(ds, hubOuter, hubInner)
        {
            Center = new Vector2(center.X - _radial.InnerRadius * 0.25f, center.Y - _radial.InnerRadius * 0.25f),
            RadiusX = _radial.InnerRadius,
            RadiusY = _radial.InnerRadius
        })
        {
            ds.FillCircle(center, _radial.InnerRadius - 2f, hubBrush);
        }
        ds.DrawCircle(center, _radial.InnerRadius - 2f, bezelColor, 1.2f);
        ds.DrawCircle(center, _radial.InnerRadius * 0.42f, WinColor.FromArgb(80, 160, 200, 230), 1f);
    }

    private void DrawBevelOverlay(CanvasControl sender, CanvasDrawingSession ds, WinRect rect, int cols, int rows)
    {
        float cellW = (float)rect.Width / Math.Max(1, cols);
        float cellH = (float)rect.Height / Math.Max(1, rows);
        // Only apply micro-bevel when cells are large enough to resolve individual edges cleanly
        if (cellW < 3.2f || cellH < 3.2f) return;

        EnsureBevelTile(sender);
        if (_bevelTile == null) return;

        using var brush = new CanvasImageBrush(sender, _bevelTile)
        {
            ExtendX = CanvasEdgeBehavior.Wrap,
            ExtendY = CanvasEdgeBehavior.Wrap,
            Interpolation = CanvasImageInterpolation.Linear,
            Transform = Matrix3x2.CreateScale(cellW / 32f, cellH / 32f) *
                        Matrix3x2.CreateTranslation((float)rect.Left, (float)rect.Top)
        };
        ds.FillRectangle(rect, brush);
    }

    private void EnsureBevelTile(CanvasControl sender)
    {
        if (_bevelTile != null && _bevelTileDark == IsDark && Equals(_bevelTile.Device, sender.Device)) return;
        _bevelTile?.Dispose();
        _bevelTileDark = IsDark;
        _bevelTile = new CanvasRenderTarget(sender, 32f, 32f, 96f);

        using var ds = _bevelTile.CreateDrawingSession();
        ds.Clear(WinColor.FromArgb(0, 0, 0, 0));

        // Subtle recessed dark gutter around tile edges
        var gutter = IsDark ? WinColor.FromArgb(145, 9, 15, 22) : WinColor.FromArgb(95, 110, 128, 142);
        ds.DrawRectangle(0.5f, 0.5f, 31f, 31f, gutter, 2.2f);

        // Soft specular top-left highlight for tactile lit-glass feel
        var spec = IsDark ? WinColor.FromArgb(52, 255, 255, 255) : WinColor.FromArgb(85, 255, 255, 255);
        ds.DrawLine(2.5f, 2.5f, 29.5f, 2.5f, spec, 1.5f);
        ds.DrawLine(2.5f, 2.5f, 2.5f, 29.5f, WinColor.FromArgb((byte)(spec.A / 2), 255, 255, 255), 1.2f);

        // Subtle bottom-right inner shadow
        var shade = IsDark ? WinColor.FromArgb(65, 0, 0, 0) : WinColor.FromArgb(40, 20, 40, 58);
        ds.DrawLine(2.5f, 29.5f, 29.5f, 29.5f, shade, 1.6f);
        ds.DrawLine(29.5f, 2.5f, 29.5f, 29.5f, shade, 1.4f);
    }

    private void DrawBloomAndEffects(CanvasControl sender, CanvasDrawingSession ds, int count)
    {
        var heat = Animation.Heat;
        bool hasHeat = false;
        for (int i = 0; i < heat.Length; i++)
        {
            if (heat[i] > 0.05f) { hasHeat = true; break; }
        }

        bool hasHover = Animation.HoverAlpha > 0.02f && _hoveredCell >= 0;
        if (!hasHeat && !hasHover) return;

        // Half-resolution offscreen render target for ultra-fast GPU Gaussian bloom
        int bw = Math.Max(64, (int)(_width * 0.5f));
        int bh = Math.Max(32, (int)(_height * 0.5f));
        if (_bloomTarget == null || _bloomWidth != bw || _bloomHeight != bh ||
            !Equals(_bloomTarget.Device, sender.Device))
        {
            _bloomTarget?.Dispose();
            _bloomTarget = new CanvasRenderTarget(sender, bw, bh, 96f);
            _bloomWidth = bw;
            _bloomHeight = bh;
        }

        using (var bds = _bloomTarget.CreateDrawingSession())
        {
            bds.Clear(WinColor.FromArgb(0, 0, 0, 0));
            bds.Transform = Matrix3x2.CreateScale(bw / _width, bh / _height);

            // 1. Hot / moving / verified afterglow cells
            if (hasHeat)
            {
                var kinds = Animation.HeatKinds;
                int step = Math.Max(1, count / 1024); // Cap draw calls at very high counts while staying lush
                for (int i = 0; i < heat.Length; i += step)
                {
                    float h = heat[i];
                    if (h <= 0.06f) continue;
                    var col = HeatColor(kinds[i], (byte)(Math.Clamp(h, 0f, 1f) * 215f));
                    var pt = CellCenter(i);
                    bds.FillCircle(pt, ViewMode == MapViewMode.Radial ? _radial.RingThickness * 0.9f : 6.5f, col);
                }
            }

            // 2. Hover spotlight glow (arcs, ripples, and extent links render unclipped on the top-level overlay)
            if (hasHover)
            {
                var hcol = IsDark
                    ? WinColor.FromArgb((byte)(Animation.HoverAlpha * 110f), 110, 210, 255)
                    : WinColor.FromArgb((byte)(Animation.HoverAlpha * 75f), 24, 145, 220);
                bds.FillCircle(Animation.HoverX, Animation.HoverY, 26f, hcol);
            }
        }

        // Apply GPU GaussianBlurEffect and composite additively (dark) or softly (light)
        using var blur = new GaussianBlurEffect
        {
            Source = _bloomTarget,
            BlurAmount = IsDark ? 8.5f : 5.5f,
            Optimization = EffectOptimization.Speed,
            BorderMode = EffectBorderMode.Soft
        };

        var dest = new WinRect(0, 0, _width, _height);
        var src = new WinRect(0, 0, bw, bh);
        ds.DrawImage(blur, dest, src, IsDark ? 0.85f : 0.45f, CanvasImageInterpolation.Linear,
            IsDark ? CanvasComposite.Add : CanvasComposite.SourceOver);
    }

    private void DrawForegroundOverlays(CanvasDrawingSession ds, int count)
    {
        // Highlighted file cell outlines
        var selColor = ArgbToColor(Palette.Selection);
        foreach (int idx in _highlightedCells)
        {
            if (idx >= count) continue;
            if (ViewMode == MapViewMode.Radial)
            {
                var pt = CellCenter(idx);
                ds.DrawCircle(pt, MathF.Max(3f, _radial.RingThickness * 0.55f), selColor, 1.5f);
            }
            else
            {
                var r = CellRect(idx);
                ds.DrawRectangle(r, selColor, 1.5f);
            }
        }

        // Drag-selection range outline
        if (_selectionStart >= 0 && count > 0)
        {
            int first = Math.Max(0, Math.Min(_selectionStart, _selectionEnd));
            int last = Math.Min(count - 1, Math.Max(_selectionStart, _selectionEnd));
            int step = Math.Max(1, (last - first) / 600);
            for (int i = first; i <= last; i += step)
            {
                if (ViewMode == MapViewMode.Radial)
                {
                    var pt = CellCenter(i);
                    ds.DrawCircle(pt, 3f, selColor, 1.4f);
                }
                else
                {
                    ds.DrawRectangle(CellRect(i), selColor, 1.4f);
                }
            }
        }

        // Crisp hover cell highlight reticle
        if (Animation.HoverAlpha > 0.02f && _hoveredCell >= 0 && _hoveredCell < count)
        {
            var ringCol = IsDark
                ? WinColor.FromArgb((byte)(Animation.HoverAlpha * 230f), 220, 245, 255)
                : WinColor.FromArgb((byte)(Animation.HoverAlpha * 210f), 20, 48, 74);

            if (ViewMode == MapViewMode.Radial)
            {
                var pt = CellCenter(_hoveredCell);
                ds.DrawCircle(pt, MathF.Max(4.5f, _radial.RingThickness * 0.65f), ringCol, 1.8f);
            }
            else
            {
                var r = CellRect(_hoveredCell);
                ds.DrawRoundedRectangle(r, 2f, 2f, ringCol, 1.8f);
            }
        }
    }

    private static bool IsPointVisible(Vector2 pt, WinRect? localVisibleRect)
    {
        if (localVisibleRect is not { } vis) return true;
        return pt.X >= vis.Left && pt.X <= vis.Right && pt.Y >= vis.Top && pt.Y <= vis.Bottom;
    }

    private void DrawRelocationArcs(CanvasDrawingSession ds, bool isBloomPass, WinRect? localVisibleRect)
    {
        var arcs = Animation.Arcs;
        if (arcs.Count == 0) return;

        for (int i = 0; i < arcs.Count; i++)
        {
            var arc = arcs[i];
            var p0 = CellCenter(arc.SourceCell);
            var p2 = CellCenter(arc.DestCell);
            if (!IsPointVisible(p0, localVisibleRect) || !IsPointVisible(p2, localVisibleRect))
                continue;
            var mid = (p0 + p2) * 0.5f;
            var delta = p2 - p0;
            float len = delta.Length();
            if (len < 2f) continue;

            var perp = new Vector2(-delta.Y / len, delta.X / len);
            var p1 = mid + perp * (MathF.Min(110f, len * 0.42f) * arc.Curvature);

            float fade = MathF.Sin(Math.Clamp(arc.Progress, 0f, 1f) * MathF.PI);
            var baseCol = arc.IsVerified ? ArgbToColor(Palette.Verified) : ArgbToColor(Palette.Moving);
            var lineCol = WinColor.FromArgb((byte)(fade * (isBloomPass ? 185f : 165f)), baseCol.R, baseCol.G, baseCol.B);

            using (var pb = new CanvasPathBuilder(ds))
            {
                pb.BeginFigure(p0);
                pb.AddQuadraticBezier(p1, p2);
                pb.EndFigure(CanvasFigureLoop.Open);
                using var geom = CanvasGeometry.CreatePath(pb);
                ds.DrawGeometry(geom, lineCol, isBloomPass ? 3.5f : 1.3f);
            }

            // Traveling glowing comet spark along the quadratic Bézier
            float t = Math.Clamp(arc.Progress, 0f, 1f);
            float u = 1f - t;
            var spark = u * u * p0 + 2f * u * t * p1 + t * t * p2;
            var sparkCol = WinColor.FromArgb((byte)(fade * 255f), 255, 252, 232);
            ds.FillCircle(spark, isBloomPass ? 5.2f : 2.5f, sparkCol);
        }
    }

    private void DrawArrivalRipples(CanvasDrawingSession ds, bool isBloomPass, WinRect? localVisibleRect)
    {
        var ripples = Animation.Ripples;
        if (ripples.Count == 0) return;

        for (int i = 0; i < ripples.Count; i++)
        {
            var r = ripples[i];
            var center = CellCenter(r.CellIndex);
            if (!IsPointVisible(center, localVisibleRect))
                continue;
            float t = Math.Clamp(r.Progress, 0f, 1f);
            float alpha = (1f - t) * (1f - t);
            float radius = 3f + t * 22f;
            var baseCol = r.IsVerified ? ArgbToColor(Palette.Verified) : ArgbToColor(Palette.Moving);
            var col = WinColor.FromArgb((byte)(alpha * (isBloomPass ? 190f : 220f)), baseCol.R, baseCol.G, baseCol.B);
            ds.DrawCircle(center, radius, col, isBloomPass ? 3.2f : 1.4f);
        }
    }

    private void DrawExtentLinks(CanvasDrawingSession ds, bool isBloomPass, WinRect? localVisibleRect)
    {
        // Connect distinct clusters/extents of the highlighted file with graceful luminous curves
        int maxLinks = 24;
        int prev = _highlightedCells[0];
        int drawn = 0;
        var baseCol = ArgbToColor(Palette.Selection);
        var col = WinColor.FromArgb(isBloomPass ? (byte)155 : (byte)190, baseCol.R, baseCol.G, baseCol.B);

        for (int i = 1; i < _highlightedCells.Count && drawn < maxLinks; i++)
        {
            int next = _highlightedCells[i];
            if (next <= prev + 2) { prev = next; continue; } // Skip adjacent cells in same extent

            var p0 = CellCenter(prev);
            var p2 = CellCenter(next);
            if (!IsPointVisible(p0, localVisibleRect) || !IsPointVisible(p2, localVisibleRect))
            {
                prev = next;
                continue;
            }
            var delta = p2 - p0;
            float len = delta.Length();
            if (len > 8f)
            {
                var mid = (p0 + p2) * 0.5f;
                var perp = new Vector2(-delta.Y / len, delta.X / len);
                var p1 = mid + perp * MathF.Min(55f, len * 0.25f) * ((drawn & 1) == 0 ? 1f : -1f);

                using var pb = new CanvasPathBuilder(ds);
                pb.BeginFigure(p0);
                pb.AddQuadraticBezier(p1, p2);
                pb.EndFigure(CanvasFigureLoop.Open);
                using var geom = CanvasGeometry.CreatePath(pb);
                ds.DrawGeometry(geom, col, isBloomPass ? 3.2f : 1.4f);
                drawn++;
            }
            prev = next;
        }
    }

    private void DrawFloatingHud(CanvasDrawingSession ds, int count)
    {
        if (Animation.HoverAlpha <= 0.04f || _hoveredCell < 0 || _hoveredCell >= count || _hudTitleFormat == null || _hudBodyFormat == null)
            return;

        var cell = Cells[_hoveredCell];
        var range = CellRange(_hoveredCell);
        if (range.Length == 0) return;

        float alpha = Math.Clamp(Animation.HoverAlpha, 0f, 1f);
        string header = UiTextFormatter.FormatHoverHeader(range.Start, range.Length, TotalClusters, BytesPerCluster);
        string summary = UiTextFormatter.FormatHoverSummary(cell);
        float hudW = Math.Clamp(MathF.Max(header.Length * 7.2f, summary.Length * 6.4f) + 28f, 224f, 340f);
        const float hudH = 66f;
        const float offset = 16f;

        float x = Animation.HoverX + offset;
        float y = Animation.HoverY - hudH - 10f;
        if (x + hudW > _width - 8f) x = Animation.HoverX - hudW - offset;
        if (x < 8f) x = 8f;
        if (y < 8f) y = Animation.HoverY + 18f;
        if (y + hudH > _height - 8f) y = _height - hudH - 8f;

        // Frosted glass card
        var bg = IsDark
            ? WinColor.FromArgb((byte)(alpha * 224f), 16, 27, 38)
            : WinColor.FromArgb((byte)(alpha * 238f), 248, 251, 253);
        var border = IsDark
            ? WinColor.FromArgb((byte)(alpha * 135f), 112, 185, 238)
            : WinColor.FromArgb((byte)(alpha * 145f), 74, 118, 152);
        var titleCol = IsDark
            ? WinColor.FromArgb((byte)(alpha * 245f), 238, 245, 250)
            : WinColor.FromArgb((byte)(alpha * 245f), 20, 34, 46);
        var subCol = IsDark
            ? WinColor.FromArgb((byte)(alpha * 210f), 165, 186, 202)
            : WinColor.FromArgb((byte)(alpha * 210f), 82, 102, 116);

        ds.FillRoundedRectangle(x + 2f, y + 4f, hudW, hudH, 8f, 8f, WinColor.FromArgb((byte)(alpha * 70f), 0, 0, 0));
        ds.FillRoundedRectangle(x, y, hudW, hudH, 8f, 8f, bg);
        ds.DrawRoundedRectangle(x, y, hudW, hudH, 8f, 8f, border, 1f);

        ds.DrawText(header, x + 10f, y + 7f, titleCol, _hudTitleFormat);

        double n = Math.Max(1, cell.Clusters);
        ds.DrawText(summary, x + 10f, y + 25f, subCol, _hudBodyFormat);

        // Mini stacked composition bar
        float barX = x + 10f;
        float barY = y + 47f;
        float barW = hudW - 20f;
        const float barH = 7f;
        ds.FillRoundedRectangle(barX, barY, barW, barH, 3f, 3f,
            IsDark ? WinColor.FromArgb((byte)(alpha * 120f), 40, 58, 72) : WinColor.FromArgb((byte)(alpha * 120f), 206, 218, 226));

        if (cell.Unknown == 0 && cell.Clusters > 0)
        {
            float cursor = barX;
            DrawBarSegment(ds, ref cursor, barY, barW, barH, (float)(cell.Fragmented / n), ArgbToColor(Palette.Fragmented), alpha);
            DrawBarSegment(ds, ref cursor, barY, barW, barH, (float)(cell.Metadata / n), ArgbToColor(Palette.Metadata), alpha);
            DrawBarSegment(ds, ref cursor, barY, barW, barH, (float)(cell.Excluded / n), ArgbToColor(Palette.Excluded), alpha);
            long normalAlloc = Math.Max(0, cell.Allocated - cell.Fragmented - cell.Metadata - cell.Excluded);
            DrawBarSegment(ds, ref cursor, barY, barW, barH, (float)(normalAlloc / n), ArgbToColor(Palette.Allocated), alpha);
        }
    }

    private static void DrawBarSegment(CanvasDrawingSession ds, ref float cursor, float y, float totalW, float h, float fraction, WinColor color, float alpha)
    {
        if (fraction <= 0.005f) return;
        float w = MathF.Min(totalW, fraction * totalW);
        var c = WinColor.FromArgb((byte)(alpha * 245f), color.R, color.G, color.B);
        ds.FillRectangle(cursor, y, w, h, c);
        cursor += w;
    }

    private void UploadGridTexture(CanvasControl sender, int cols, int rows, ReadOnlySpan<uint> bgra)
    {
        int byteCount = cols * rows * sizeof(uint);
        if (_uploadBytes.Length < byteCount)
            _uploadBytes = new byte[byteCount];

        MemoryMarshal.AsBytes(bgra[..(cols * rows)]).CopyTo(_uploadBytes);

        if (_cellTexture == null || _texCols != cols || _texRows != rows ||
            !Equals(_cellTexture.Device, sender.Device))
        {
            _cellTexture?.Dispose();
            _cellTexture = CanvasBitmap.CreateFromBytes(sender, _uploadBytes.AsSpan(0, byteCount).ToArray(),
                cols, rows, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f, CanvasAlphaMode.Premultiplied);
            _texCols = cols;
            _texRows = rows;
        }
        else
        {
            _cellTexture.SetPixelBytes(_uploadBytes, 0, 0, cols, rows);
        }
    }

    private WinColor HeatColor(CellHeatKind kind, byte alpha)
    {
        uint argb = kind switch
        {
            CellHeatKind.Moving => Palette.Moving,
            CellHeatKind.Verified => Palette.Verified,
            CellHeatKind.ScanResolve => IsDark ? 0xFF4CE8FFu : 0xFF0094D4u,
            _ => Palette.Allocated
        };
        return WinColor.FromArgb(alpha, (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    }

    private static WinColor ArgbToColor(uint argb)
        => WinColor.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private void DisposeGpuResources()
    {
        _cellTexture?.Dispose(); _cellTexture = null;
        _bloomTarget?.Dispose(); _bloomTarget = null;
        _bevelTile?.Dispose(); _bevelTile = null;
        _hudTitleFormat?.Dispose(); _hudTitleFormat = null;
        _hudBodyFormat?.Dispose(); _hudBodyFormat = null;
        _modeLabelFormat?.Dispose(); _modeLabelFormat = null;
        _texCols = _texRows = _bloomWidth = _bloomHeight = 0;
    }

    private void DisposeOverlayResources()
    {
        _overlayBloomTarget?.Dispose(); _overlayBloomTarget = null;
        _overlayBloomWidth = _overlayBloomHeight = 0;
    }

    public void Dispose()
    {
        DisposeGpuResources();
        DisposeOverlayResources();
    }
}
