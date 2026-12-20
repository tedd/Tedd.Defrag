using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Tedd.Defrag.Core;
using Tedd.Defrag.Visualization;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using WinColor = Windows.UI.Color;
using WinRect = Windows.Foundation.Rect;

namespace Tedd.Defrag.Desktop;

/// <summary>
/// GPU-accelerated Win2D linear whole-volume navigator with spring-eased viewport lens,
/// glass sheen, glowing extent pins, and live scan progress indicator.
/// </summary>
public sealed class GpuOverviewRenderer : IDisposable
{
    public MapPalette Palette { get; set; } = MapPalette.Dark;
    public bool IsDark { get; set; } = true;
    public MapCell[] Cells { get; set; } = [];
    public long TotalClusters { get; set; }
    public long StartCluster { get; set; }
    public long ClusterCount { get; set; }
    public IReadOnlyList<ClusterRange> HighlightedRanges { get; set; } = [];

    private float _width;
    private MapCell[]? _packedSource;
    private MapPalette? _packedPalette;
    private uint[] _packedBgra = [];
    private byte[] _uploadBytes = [];
    private CanvasBitmap? _stripTexture;
    private int _stripWidth;

    public void SetViewport(float width) => _width = width;

    public long ClusterAt(float x)
    {
        if (TotalClusters <= 0 || _width <= 0) return 0;
        return Math.Clamp((long)(x / _width * TotalClusters), 0, TotalClusters - 1);
    }

    public void CreateResources(CanvasControl sender) => DisposeGpuResources();

    public void Draw(CanvasControl sender, CanvasDrawingSession ds, MapAnimationState animation)
    {
        float width = (float)sender.ActualWidth;
        float height = (float)sender.ActualHeight;
        _width = width;
        if (!(width > 1f && height > 1f)) return;

        var bg = ArgbToColor(Palette.Canvas);
        ds.FillRoundedRectangle(0, 0, width, height, 6f, 6f, bg);

        if (Cells.Length == 0 || TotalClusters <= 0)
        {
            _packedSource = null;
            return;
        }

        // Rebuild 1D GPU strip texture only when cells, palette, or GPU device change
        bool deviceMismatch = _stripTexture != null && !Equals(_stripTexture.Device, sender.Device);
        if (!ReferenceEquals(_packedSource, Cells) || _packedPalette != Palette || _stripTexture == null || _stripWidth != Cells.Length || deviceMismatch)
        {
            _packedSource = Cells;
            _packedPalette = Palette;
            int count = Cells.Length;
            if (_packedBgra.Length < count) _packedBgra = new uint[count];
            for (int i = 0; i < count; i++)
                _packedBgra[i] = MapAnimationState.ComputeEnhancedColor(Cells[i], Palette);

            int byteCount = count * sizeof(uint);
            if (_uploadBytes.Length < byteCount) _uploadBytes = new byte[byteCount];
            MemoryMarshal.AsBytes(_packedBgra.AsSpan(0, count)).CopyTo(_uploadBytes);

            if (_stripTexture == null || _stripWidth != count || deviceMismatch)
            {
                _stripTexture?.Dispose();
                _stripTexture = CanvasBitmap.CreateFromBytes(sender, _uploadBytes.AsSpan(0, byteCount).ToArray(),
                    count, 1, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f, CanvasAlphaMode.Premultiplied);
                _stripWidth = count;
            }
            else
            {
                _stripTexture.SetPixelBytes(_uploadBytes, 0, 0, count, 1);
            }
        }

        var fullRect = new WinRect(0, 0, width, height);
        ds.DrawImage(_stripTexture, fullRect, _stripTexture.Bounds, 1f, CanvasImageInterpolation.Linear);

        // Subtle glass sheen across top half
        using (var sheen = new CanvasLinearGradientBrush(ds,
            WinColor.FromArgb(IsDark ? (byte)42 : (byte)65, 255, 255, 255),
            WinColor.FromArgb(0, 255, 255, 255))
        {
            StartPoint = new Vector2(0, 0),
            EndPoint = new Vector2(0, height * 0.55f)
        })
        {
            ds.FillRectangle(0, 0, width, height * 0.55f, sheen);
        }

        // Spring-animated viewport lens bounds
        float left = Math.Clamp(animation.OverviewStart * width, 0f, width);
        float right = Math.Clamp(animation.OverviewEnd * width, MathF.Min(width, left + 4f), width);

        // Dim regions outside the active zoom viewport
        var shade = IsDark ? WinColor.FromArgb(158, 10, 18, 26) : WinColor.FromArgb(138, 224, 232, 238);
        if (left > 0.5f) ds.FillRectangle(0, 0, left, height, shade);
        if (right < width - 0.5f) ds.FillRectangle(right, 0, width - right, height, shade);

        // Glowing extent markers for highlighted file
        var accent = ArgbToColor(Palette.Selection);
        var accentGlow = WinColor.FromArgb(110, accent.R, accent.G, accent.B);
        foreach (var range in HighlightedRanges)
        {
            long start = Math.Clamp(range.Start, 0, TotalClusters);
            long end = Math.Clamp(range.End, 0, TotalClusters);
            if (end <= start) continue;
            float x0 = (float)((double)start / TotalClusters * width);
            float x1 = MathF.Max(x0 + 3f, (float)((double)end / TotalClusters * width));
            ds.FillRoundedRectangle(x0 - 1f, height * 0.5f - 4f, x1 - x0 + 2f, 8f, 3f, 3f, accentGlow);
            ds.FillRoundedRectangle(x0, height * 0.5f - 2.5f, x1 - x0, 5f, 2f, 2f, accent);
        }

        // Crisp glowing viewport bracket & top pointer triangle
        ds.DrawRoundedRectangle(left + 1f, 1f, MathF.Max(3f, right - left - 2f), height - 2f, 3f, 3f, accent, 2f);
        float center = (left + right) * 0.5f;
        using var tri = new Microsoft.Graphics.Canvas.Geometry.CanvasPathBuilder(ds);
        tri.BeginFigure(center - 6f, 0f);
        tri.AddLine(center + 6f, 0f);
        tri.AddLine(center, 7f);
        tri.EndFigure(Microsoft.Graphics.Canvas.Geometry.CanvasFigureLoop.Closed);
        using var geom = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreatePath(tri);
        ds.FillGeometry(geom, accent);
    }

    private static WinColor ArgbToColor(uint argb)
        => WinColor.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private void DisposeGpuResources()
    {
        _stripTexture?.Dispose();
        _stripTexture = null;
        _stripWidth = 0;
    }

    public void Dispose() => DisposeGpuResources();
}
