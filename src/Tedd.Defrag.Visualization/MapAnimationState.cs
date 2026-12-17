using Tedd.Defrag.Core;

namespace Tedd.Defrag.Visualization;

/// <summary>
/// Critically-damped / smooth spring scalar used for viewport pan/zoom,
/// hover spotlight, and radial actuator arm motion.
/// </summary>
public struct SpringValue
{
    public float Value;
    public float Target;
    public float Velocity;

    public SpringValue(float initial)
    {
        Value = Target = initial;
        Velocity = 0f;
    }

    public void Snap(float value)
    {
        Value = Target = value;
        Velocity = 0f;
    }

    /// <summary>Advances the spring by <paramref name="dt"/> seconds. Returns true if still in motion.</summary>
    public bool Step(float dt, float stiffness = 180f, float damping = 26f, float epsilon = 0.0005f)
    {
        if (dt <= 0f) return MathF.Abs(Target - Value) > epsilon || MathF.Abs(Velocity) > epsilon;
        dt = MathF.Min(dt, 0.05f);
        float force = (Target - Value) * stiffness;
        Velocity = (Velocity + force * dt) * MathF.Exp(-damping * dt);
        Value += Velocity * dt;
        if (MathF.Abs(Target - Value) <= epsilon && MathF.Abs(Velocity) <= epsilon * 10f)
        {
            Value = Target;
            Velocity = 0f;
            return false;
        }
        return true;
    }
}

public enum CellHeatKind : byte
{
    None = 0,
    ScanResolve = 1,
    Moving = 2,
    Verified = 3
}

/// <summary>An animated Bézier energy arc representing a cluster relocation.</summary>
public struct RelocationArc
{
    public int SourceCell;
    public int DestCell;
    public float Progress;   // 0..1
    public float Duration;   // seconds
    public float Curvature;  // signed perpendicular arch height multiplier
    public bool IsVerified;
}

/// <summary>An expanding ripple ring triggered when a move lands or a cell is verified.</summary>
public struct ArrivalRipple
{
    public int CellIndex;
    public float Progress; // 0..1
    public float Duration;
    public bool IsVerified;
}

/// <summary>
/// Tracks smooth color transitions, per-cell heat-decay afterglow, animated move arcs,
/// arrival ripples, scan-head sweep, and spring-eased UI elements.
/// Reports <see cref="IsAnimating"/> = false once everything settles so the GPU can sleep at 0%.
/// </summary>
public sealed class MapAnimationState
{
    private const int MaxActiveArcs = 36;
    private const int MaxActiveRipples = 40;

    private float[] _curR = [], _curG = [], _curB = [];
    private float[] _tgtR = [], _tgtG = [], _tgtB = [];
    private float[] _heat = [];
    private CellHeatKind[] _heatKind = [];
    private byte[] _prevMoving = [];
    private byte[] _prevVerified = [];
    private byte[] _prevUnknown = [];

    private readonly List<RelocationArc> _arcs = new(MaxActiveArcs);
    private readonly List<ArrivalRipple> _ripples = new(MaxActiveRipples);

    private SpringValue _overviewStart = new(0f);
    private SpringValue _overviewEnd = new(1f);
    private SpringValue _hoverAlpha = new(0f);
    private SpringValue _hoverX = new(0f);
    private SpringValue _hoverY = new(0f);
    private SpringValue _actuatorRadius = new(0.5f);
    private SpringValue _actuatorAngle = new(-MathF.PI * 0.5f);
    private SpringValue _scanFrontier = new(0f);

    private int _cellCount;
    private bool _colorAnimating;
    private bool _heatAnimating;
    private bool _isScanning;
    private bool _hasActiveJob;
    private float _elapsed;
    private uint _rng = 0x5EED1234u;

    public int CellCount => _cellCount;
    public float Elapsed => _elapsed;
    public bool IsScanning => _isScanning;
    public bool HasActiveJob => _hasActiveJob;
    public float ScanFrontier => _scanFrontier.Value;
    public float OverviewStart => _overviewStart.Value;
    public float OverviewEnd => _overviewEnd.Value;
    public float HoverAlpha => _hoverAlpha.Value;
    public float HoverX => _hoverX.Value;
    public float HoverY => _hoverY.Value;
    public float ActuatorRadiusRatio => _actuatorRadius.Value;
    public float ActuatorAngle => _actuatorAngle.Value;

    public IReadOnlyList<RelocationArc> Arcs => _arcs;
    public IReadOnlyList<ArrivalRipple> Ripples => _ripples;

    public ReadOnlySpan<float> Heat => _heat.AsSpan(0, _cellCount);
    public ReadOnlySpan<CellHeatKind> HeatKinds => _heatKind.AsSpan(0, _cellCount);

    /// <summary>True whenever any visual transition, afterglow, arc, ripple, scan sweep, or spring is active.</summary>
    public bool IsAnimating =>
        _colorAnimating ||
        _heatAnimating ||
        _isScanning ||
        _arcs.Count > 0 ||
        _ripples.Count > 0 ||
        MathF.Abs(_overviewStart.Target - _overviewStart.Value) > 0.0005f ||
        MathF.Abs(_overviewEnd.Target - _overviewEnd.Value) > 0.0005f ||
        MathF.Abs(_hoverAlpha.Target - _hoverAlpha.Value) > 0.005f ||
        (_hoverAlpha.Value > 0.01f && (MathF.Abs(_hoverX.Target - _hoverX.Value) > 0.5f || MathF.Abs(_hoverY.Target - _hoverY.Value) > 0.5f)) ||
        MathF.Abs(_actuatorRadius.Target - _actuatorRadius.Value) > 0.001f ||
        MathF.Abs(_actuatorAngle.Target - _actuatorAngle.Value) > 0.001f ||
        MathF.Abs(_scanFrontier.Target - _scanFrontier.Value) > 0.001f;

    public void SetJobActivity(bool isScanning, bool isRunning, float scanProgress)
    {
        _isScanning = isScanning;
        _hasActiveJob = isScanning || isRunning;
        _scanFrontier.Target = Math.Clamp(scanProgress, 0f, 1f);
        if (!isScanning && !isRunning)
            _scanFrontier.Snap(0f);
    }

    public void SetOverviewRange(float startFraction, float endFraction, bool snap = false)
    {
        startFraction = Math.Clamp(startFraction, 0f, 1f);
        endFraction = Math.Clamp(endFraction, startFraction, 1f);
        if (snap)
        {
            _overviewStart.Snap(startFraction);
            _overviewEnd.Snap(endFraction);
        }
        else
        {
            _overviewStart.Target = startFraction;
            _overviewEnd.Target = endFraction;
        }
    }

    public void SetHover(bool active, float x, float y)
    {
        _hoverAlpha.Target = active ? 1f : 0f;
        if (active)
        {
            if (_hoverAlpha.Value < 0.02f)
            {
                _hoverX.Snap(x);
                _hoverY.Snap(y);
            }
            else
            {
                _hoverX.Target = x;
                _hoverY.Target = y;
            }
        }
    }

    public void SetActuatorTarget(float normalizedRadius, float angleRadians)
    {
        _actuatorRadius.Target = Math.Clamp(normalizedRadius, 0f, 1f);
        _actuatorAngle.Target = angleRadians;
    }

    /// <summary>Resets all cell animation buffers (e.g., on volume change).</summary>
    public void Reset()
    {
        _cellCount = 0;
        _arcs.Clear();
        _ripples.Clear();
        _colorAnimating = false;
        _heatAnimating = false;
        _isScanning = false;
        _hasActiveJob = false;
    }

    /// <summary>
    /// Updates target colors and detects cell transitions (newly scanned, moving, verified)
    /// to trigger afterglow trails, Bézier relocation arcs, and arrival ripples.
    /// </summary>
    public void SyncCells(ReadOnlySpan<MapCell> cells, MapPalette palette, bool snap)
    {
        int count = cells.Length;
        while (count > 0 && cells[count - 1].Clusters == 0) count--;

        bool resized = count != _cellCount;
        if (resized)
        {
            _cellCount = count;
            if (_curR.Length < count)
            {
                _curR = new float[count]; _curG = new float[count]; _curB = new float[count];
                _tgtR = new float[count]; _tgtG = new float[count]; _tgtB = new float[count];
                _heat = new float[count];
                _heatKind = new CellHeatKind[count];
                _prevMoving = new byte[count];
                _prevVerified = new byte[count];
                _prevUnknown = new byte[count];
            }
            Array.Clear(_heat, 0, count);
            Array.Clear(_heatKind, 0, count);
            Array.Clear(_prevMoving, 0, count);
            Array.Clear(_prevVerified, 0, count);
            Array.Clear(_prevUnknown, 0, count);
            _arcs.Clear();
            _ripples.Clear();
            snap = true;
        }

        if (count == 0)
        {
            _colorAnimating = false;
            _heatAnimating = false;
            return;
        }

        // Collect newly active moving & verified cells so we can synthesize relocation arcs.
        Span<int> movingCells = stackalloc int[16];
        Span<int> verifiedCells = stackalloc int[16];
        int movingCount = 0, verifiedCount = 0;
        int knownCells = 0;
        int lastActiveCell = -1;

        for (int i = 0; i < count; i++)
        {
            ref readonly var c = ref cells[i];
            uint argb = ComputeEnhancedColor(c, palette);
            float tr = ((argb >> 16) & 255) / 255f;
            float tg = ((argb >> 8) & 255) / 255f;
            float tb = (argb & 255) / 255f;

            _tgtR[i] = tr;
            _tgtG[i] = tg;
            _tgtB[i] = tb;

            if (snap)
            {
                _curR[i] = tr;
                _curG[i] = tg;
                _curB[i] = tb;
            }
            else if (MathF.Abs(_curR[i] - tr) > 0.004f || MathF.Abs(_curG[i] - tg) > 0.004f || MathF.Abs(_curB[i] - tb) > 0.004f)
            {
                _colorAnimating = true;
            }

            byte isMoving = c.Moving > 0 ? (byte)1 : (byte)0;
            byte isVerified = c.Verified > 0 ? (byte)1 : (byte)0;
            byte isUnknown = c.Unknown > 0 ? (byte)1 : (byte)0;
            if (isUnknown == 0) knownCells++;

            if (!snap)
            {
                if (isMoving == 1)
                {
                    _heat[i] = 1.0f;
                    _heatKind[i] = CellHeatKind.Moving;
                    _heatAnimating = true;
                    lastActiveCell = i;
                    if (_prevMoving[i] == 0 && movingCount < movingCells.Length)
                        movingCells[movingCount++] = i;
                }
                else if (isVerified == 1 && _prevVerified[i] == 0)
                {
                    _heat[i] = 0.95f;
                    _heatKind[i] = CellHeatKind.Verified;
                    _heatAnimating = true;
                    lastActiveCell = i;
                    if (verifiedCount < verifiedCells.Length)
                        verifiedCells[verifiedCount++] = i;
                    SpawnRipple(i, isVerified: true);
                }
                else if (isUnknown == 0 && _prevUnknown[i] == 1)
                {
                    _heat[i] = 0.7f;
                    _heatKind[i] = CellHeatKind.ScanResolve;
                    _heatAnimating = true;
                    lastActiveCell = i;
                }
            }
            else if (isMoving == 1)
            {
                _heat[i] = 1.0f;
                _heatKind[i] = CellHeatKind.Moving;
                _heatAnimating = true;
                lastActiveCell = i;
            }

            _prevMoving[i] = isMoving;
            _prevVerified[i] = isVerified;
            _prevUnknown[i] = isUnknown;
        }

        if (_isScanning && count > 0)
        {
            float knownRatio = (float)knownCells / count;
            if (knownRatio > 0f && knownRatio < 1f)
                _scanFrontier.Target = knownRatio;
        }

        // Pair newly moving / verified cells into graceful Bézier arcs.
        if (!snap && (movingCount > 0 || verifiedCount > 0))
        {
            int pairs = Math.Max(movingCount, verifiedCount);
            for (int p = 0; p < pairs && _arcs.Count < MaxActiveArcs; p++)
            {
                int src = movingCount > 0 ? movingCells[p % movingCount] : FindNearbyFragmented(cells, count, verifiedCells[p % verifiedCount]);
                int dst = verifiedCount > 0 ? verifiedCells[p % verifiedCount] : FindNearbyFree(cells, count, src);
                if (src >= 0 && dst >= 0 && src != dst)
                {
                    SpawnArc(src, dst, isVerified: verifiedCount > 0);
                }
            }
        }

        // Update radial actuator arm target to follow the latest active cell.
        if (lastActiveCell >= 0 && count > 0)
        {
            float ratio = (float)lastActiveCell / count;
            _actuatorRadius.Target = ratio;
            _actuatorAngle.Target = -MathF.PI * 0.5f + ((lastActiveCell * 0.6180339f) % 1f) * MathF.Tau;
        }
    }

    public void SpawnArc(int sourceCell, int destCell, bool isVerified)
    {
        if (sourceCell < 0 || destCell < 0 || sourceCell >= _cellCount || destCell >= _cellCount || sourceCell == destCell)
            return;
        if (_arcs.Count >= MaxActiveArcs)
            _arcs.RemoveAt(0);

        float sign = (NextRandom() & 1) == 0 ? 1f : -1f;
        float curve = sign * (0.18f + (NextRandom() % 100) / 350f);
        _arcs.Add(new RelocationArc
        {
            SourceCell = sourceCell,
            DestCell = destCell,
            Progress = 0f,
            Duration = 0.65f + (NextRandom() % 100) / 280f,
            Curvature = curve,
            IsVerified = isVerified
        });
    }

    public void SpawnRipple(int cellIndex, bool isVerified)
    {
        if (cellIndex < 0 || cellIndex >= _cellCount) return;
        if (_ripples.Count >= MaxActiveRipples)
            _ripples.RemoveAt(0);
        _ripples.Add(new ArrivalRipple
        {
            CellIndex = cellIndex,
            Progress = 0f,
            Duration = 0.75f,
            IsVerified = isVerified
        });
    }

    /// <summary>
    /// Advances all animations by <paramref name="dt"/> seconds.
    /// Returns true if another frame is needed; false means the renderer can go to sleep (0% GPU/CPU).
    /// </summary>
    public bool Step(float dt)
    {
        dt = Math.Clamp(dt, 0f, 0.05f);
        _elapsed += dt;

        // 1. Color interpolation
        if (_colorAnimating && _cellCount > 0)
        {
            float factor = 1f - MathF.Exp(-dt * 11f);
            bool anyColor = false;
            for (int i = 0; i < _cellCount; i++)
            {
                float dr = _tgtR[i] - _curR[i];
                float dg = _tgtG[i] - _curG[i];
                float db = _tgtB[i] - _curB[i];
                if (MathF.Abs(dr) > 0.003f || MathF.Abs(dg) > 0.003f || MathF.Abs(db) > 0.003f)
                {
                    _curR[i] += dr * factor;
                    _curG[i] += dg * factor;
                    _curB[i] += db * factor;
                    anyColor = true;
                }
                else
                {
                    _curR[i] = _tgtR[i];
                    _curG[i] = _tgtG[i];
                    _curB[i] = _tgtB[i];
                }
            }
            _colorAnimating = anyColor;
        }

        // 2. Per-cell heat-decay afterglow
        if (_heatAnimating && _cellCount > 0)
        {
            bool anyHeat = false;
            for (int i = 0; i < _cellCount; i++)
            {
                float h = _heat[i];
                if (h <= 0f) continue;

                // Keep actively moving cells warm while they remain marked moving.
                if (_prevMoving[i] == 1)
                {
                    _heat[i] = 1.0f;
                    anyHeat = true;
                    continue;
                }

                float decayRate = _heatKind[i] switch
                {
                    CellHeatKind.ScanResolve => 1.6f,
                    CellHeatKind.Moving => 0.75f,
                    CellHeatKind.Verified => 0.55f,
                    _ => 1.2f
                };
                h -= dt * decayRate;
                if (h <= 0.005f)
                {
                    _heat[i] = 0f;
                    _heatKind[i] = CellHeatKind.None;
                }
                else
                {
                    _heat[i] = h;
                    anyHeat = true;
                }
            }
            _heatAnimating = anyHeat;
        }

        // 3. Relocation arcs
        for (int i = _arcs.Count - 1; i >= 0; i--)
        {
            var arc = _arcs[i];
            arc.Progress += dt / MathF.Max(0.1f, arc.Duration);
            if (arc.Progress >= 1f)
            {
                SpawnRipple(arc.DestCell, arc.IsVerified);
                _arcs.RemoveAt(i);
            }
            else
            {
                _arcs[i] = arc;
            }
        }

        // 4. Arrival ripples
        for (int i = _ripples.Count - 1; i >= 0; i--)
        {
            var ripple = _ripples[i];
            ripple.Progress += dt / MathF.Max(0.1f, ripple.Duration);
            if (ripple.Progress >= 1f)
                _ripples.RemoveAt(i);
            else
                _ripples[i] = ripple;
        }

        // 5. Springs
        _overviewStart.Step(dt, stiffness: 220f, damping: 28f);
        _overviewEnd.Step(dt, stiffness: 220f, damping: 28f);
        _hoverAlpha.Step(dt, stiffness: 260f, damping: 28f, epsilon: 0.005f);
        _hoverX.Step(dt, stiffness: 320f, damping: 32f, epsilon: 0.5f);
        _hoverY.Step(dt, stiffness: 320f, damping: 32f, epsilon: 0.5f);
        _actuatorRadius.Step(dt, stiffness: 90f, damping: 16f, epsilon: 0.001f);
        _actuatorAngle.Step(dt, stiffness: 90f, damping: 16f, epsilon: 0.001f);
        _scanFrontier.Step(dt, stiffness: 70f, damping: 16f, epsilon: 0.001f);

        return IsAnimating;
    }

    /// <summary>Writes the current smoothly-interpolated cell colors (BGRA8 premultiplied) into a GPU upload buffer.</summary>
    public void FillBgraColors(Span<uint> bgra, MapPalette palette, bool isDark)
    {
        int count = Math.Min(_cellCount, bgra.Length);
        for (int i = 0; i < count; i++)
        {
            float r = _curR[i];
            float g = _curG[i];
            float b = _curB[i];

            float h = _heat[i];
            if (h > 0.01f)
            {
                uint glowArgb = _heatKind[i] switch
                {
                    CellHeatKind.Moving => palette.Moving,
                    CellHeatKind.Verified => palette.Verified,
                    CellHeatKind.ScanResolve => isDark ? 0xFF64E8FFu : 0xFF0099CCu,
                    _ => palette.Allocated
                };
                float gr = ((glowArgb >> 16) & 255) / 255f;
                float gg = ((glowArgb >> 8) & 255) / 255f;
                float gb = (glowArgb & 255) / 255f;
                float blend = MathF.Min(1f, h * 0.72f);
                r = r + (gr - r) * blend;
                g = g + (gg - g) * blend;
                b = b + (gb - b) * blend;
            }

            byte br = (byte)Math.Clamp((int)(r * 255f + 0.5f), 0, 255);
            byte bg = (byte)Math.Clamp((int)(g * 255f + 0.5f), 0, 255);
            byte bb = (byte)Math.Clamp((int)(b * 255f + 0.5f), 0, 255);
            bgra[i] = 0xFF000000u | ((uint)br << 16) | ((uint)bg << 8) | bb;
        }
    }

    /// <summary>Returns the current interpolated RGB color of a cell.</summary>
    public (byte R, byte G, byte B) CurrentRgb(int index)
    {
        if (index < 0 || index >= _cellCount) return (0, 0, 0);
        return (
            (byte)Math.Clamp((int)(_curR[index] * 255f + 0.5f), 0, 255),
            (byte)Math.Clamp((int)(_curG[index] * 255f + 0.5f), 0, 255),
            (byte)Math.Clamp((int)(_curB[index] * 255f + 0.5f), 0, 255));
    }

    /// <summary>
    /// Computes an enriched visual color for a cell that preserves <see cref="MapAggregator.Color(in MapCell, MapPalette)"/>
    /// semantics while subtly modulating occupancy density so partially-filled cells have organic depth.
    /// </summary>
    public static uint ComputeEnhancedColor(in MapCell c, MapPalette palette)
    {
        uint baseColor = MapAggregator.Color(c, palette);
        if (c.Clusters <= 0 || c.Unknown > 0 || c.Moving > 0 || c.Verified > 0 || c.Allocated == 0)
            return baseColor;

        // Modulate partially-allocated cells softly toward canvas/free so occupancy depth reads naturally.
        float occ = Math.Clamp((float)c.Allocated / c.Clusters, 0f, 1f);
        if (occ >= 0.92f) return baseColor;

        float weight = 0.42f + 0.58f * occ;
        uint bg = palette.Canvas;
        uint r = (uint)Math.Clamp((int)(((bg >> 16) & 255) * (1f - weight) + ((baseColor >> 16) & 255) * weight), 0, 255);
        uint g = (uint)Math.Clamp((int)(((bg >> 8) & 255) * (1f - weight) + ((baseColor >> 8) & 255) * weight), 0, 255);
        uint b = (uint)Math.Clamp((int)((bg & 255) * (1f - weight) + (baseColor & 255) * weight), 0, 255);
        return 0xFF000000u | (r << 16) | (g << 8) | b;
    }

    private int FindNearbyFragmented(ReadOnlySpan<MapCell> cells, int count, int anchor)
    {
        int stride = Math.Max(1, count / 64);
        int start = (int)(NextRandom() % (uint)count);
        for (int step = 0; step < 64; step++)
        {
            int idx = (start + step * stride) % count;
            if (idx != anchor && cells[idx].Fragmented > 0) return idx;
        }
        return (anchor + Math.Max(1, count / 7)) % count;
    }

    private int FindNearbyFree(ReadOnlySpan<MapCell> cells, int count, int anchor)
    {
        int stride = Math.Max(1, count / 64);
        int start = Math.Max(0, anchor - count / 5);
        for (int step = 0; step < 64; step++)
        {
            int idx = (start + step * stride) % count;
            if (idx != anchor && cells[idx].Allocated < cells[idx].Clusters) return idx;
        }
        return Math.Max(0, anchor - Math.Max(1, count / 9));
    }

    private uint NextRandom()
    {
        uint x = _rng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rng = x;
        return x;
    }
}
