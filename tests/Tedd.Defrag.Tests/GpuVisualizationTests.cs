using Tedd.Defrag.Core;
using Tedd.Defrag.Visualization;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class GpuVisualizationTests
{
    [Theory]
    [InlineData(64, 800, 320)]
    [InlineData(512, 1280, 320)]
    [InlineData(4096, 1200, 320)]
    [InlineData(1000, 400, 400)]
    public void HilbertCurveMappingIsBijective(int cellCount, float width, float height)
    {
        var layout = HilbertCurve.ComputeLayout(cellCount, width, height);
        Assert.True(layout.Capacity >= cellCount);

        var visited = new HashSet<(int, int)>();
        for (int i = 0; i < cellCount; i++)
        {
            var (x, y) = HilbertCurve.IndexToPoint(layout, i);
            Assert.InRange(x, 0, layout.Columns - 1);
            Assert.InRange(y, 0, layout.Rows - 1);
            Assert.True(visited.Add((x, y)), $"Duplicate Hilbert coordinate ({x},{y}) at index {i}");
            Assert.Equal(i, HilbertCurve.PointToIndex(layout, x, y));
        }
    }

    [Fact]
    public void RadialPlatterHitTestMatchesCellCenter()
    {
        var layout = new RadialPlatterLayout();
        layout.Update(600, 900f, 320f);
        Assert.True(layout.RingCount >= 4);

        for (int i = 0; i < 600; i += 17)
        {
            var (x, y, _, _) = layout.CellCenter(i);
            Assert.Equal(i, layout.HitTest(x, y));
        }

        // Spindle center and outside platter should miss
        Assert.Equal(-1, layout.HitTest(layout.CenterX, layout.CenterY));
        Assert.Equal(-1, layout.HitTest(0f, 0f));
    }

    [Fact]
    public void AnimationStateSettlesToRestAfterActivityCompletes()
    {
        var anim = new MapAnimationState();
        var initial = new MapCell[64];
        for (int i = 0; i < initial.Length; i++)
            initial[i] = new MapCell(100, 80, i % 5 == 0 ? 40 : 0, 0, 0, 0, 0);

        anim.SyncCells(initial, MapPalette.Dark, snap: true);
        anim.SetOverviewRange(0f, 1f, snap: true);
        Assert.False(anim.IsAnimating);

        // Trigger live move + verified transition + hover + overview zoom
        var updated = (MapCell[])initial.Clone();
        updated[10] = updated[10] with { Moving = 100 };
        updated[20] = updated[20] with { Verified = 100 };
        anim.SyncCells(updated, MapPalette.Dark, snap: false);
        anim.SetOverviewRange(0.25f, 0.75f, snap: false);
        anim.SetHover(true, 120f, 80f);

        Assert.True(anim.IsAnimating);
        Assert.True(anim.Arcs.Count > 0 || anim.Ripples.Count > 0);

        // Finish moving & release hover; advance time until everything settles
        updated[10] = updated[10] with { Moving = 0, Verified = 100 };
        anim.SyncCells(updated, MapPalette.Dark, snap: false);
        anim.SetHover(false, 120f, 80f);

        bool stillAnimating = true;
        for (int frame = 0; frame < 300; frame++)
        {
            stillAnimating = anim.Step(1f / 60f);
            if (!stillAnimating) break;
        }

        Assert.False(stillAnimating);
        Assert.False(anim.IsAnimating);
        Assert.Empty(anim.Arcs);
        Assert.Empty(anim.Ripples);
    }

    [Fact]
    public void EnhancedColorPreservesSemanticsAndModulatesPartialOccupancy()
    {
        var full = new MapCell(100, 100, 0, 0, 0, 0, 0);
        var partial = new MapCell(100, 25, 0, 0, 0, 0, 0);
        var free = new MapCell(100, 0, 0, 0, 0, 0, 0);

        foreach (var palette in new[] { MapPalette.Dark, MapPalette.Light })
        {
            uint fullColor = MapAnimationState.ComputeEnhancedColor(full, palette);
            uint partialColor = MapAnimationState.ComputeEnhancedColor(partial, palette);
            uint freeColor = MapAnimationState.ComputeEnhancedColor(free, palette);

            Assert.Equal(palette.Allocated, fullColor);
            Assert.Equal(palette.FreeSpace, freeColor);
            Assert.Equal(MapAggregator.Color(partial, palette), partialColor);
            Assert.NotEqual(palette.Allocated, partialColor);
            Assert.NotEqual(palette.FreeSpace, partialColor);
            // Partial occupancy blends toward FreeSpace (brighter), never darker toward Canvas.
            Assert.True(((partialColor >> 16) & 255) > ((fullColor >> 16) & 255));
        }
    }
}
