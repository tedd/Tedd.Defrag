namespace Tedd.Defrag.Visualization;

/// <summary>
/// Concentric disk platter geometry that distributes cells across rings proportionally
/// to each ring's circumference so sectors have near-uniform physical arc length.
/// </summary>
public sealed class RadialPlatterLayout
{
    public float CenterX { get; private set; }
    public float CenterY { get; private set; }
    public float InnerRadius { get; private set; }
    public float OuterRadius { get; private set; }
    public int RingCount { get; private set; }
    public int CellCount { get; private set; }
    public float RingThickness { get; private set; }

    private int[] _ringOffsets = [];
    private int[] _ringCounts = [];

    public void Update(int cellCount, float width, float height)
    {
        CellCount = Math.Max(0, cellCount);
        CenterX = width * 0.5f;
        CenterY = height * 0.5f;
        float maxRadius = Math.Max(12f, Math.Min(width, height) * 0.46f);
        OuterRadius = maxRadius;
        InnerRadius = Math.Max(16f, maxRadius * 0.24f);

        if (CellCount == 0 || OuterRadius <= InnerRadius)
        {
            RingCount = 0;
            RingThickness = 0;
            _ringOffsets = [];
            _ringCounts = [];
            return;
        }

        // Choose ring count so sectors are roughly square-ish in arc length vs radial thickness.
        float span = OuterRadius - InnerRadius;
        float avgRadius = (OuterRadius + InnerRadius) * 0.5f;
        double idealRings = Math.Sqrt(CellCount * span / (2.0 * Math.PI * avgRadius));
        RingCount = Math.Clamp((int)Math.Round(idealRings), 4, Math.Min(48, CellCount));
        RingThickness = span / RingCount;

        if (_ringOffsets.Length != RingCount + 1)
            _ringOffsets = new int[RingCount + 1];
        if (_ringCounts.Length != RingCount)
            _ringCounts = new int[RingCount];

        // Distribute cells proportionally to ring radius (inner tracks -> outer tracks).
        double totalWeight = 0;
        for (int r = 0; r < RingCount; r++)
            totalWeight += InnerRadius + (r + 0.5) * RingThickness;

        int assigned = 0;
        for (int r = 0; r < RingCount; r++)
        {
            _ringOffsets[r] = assigned;
            if (r == RingCount - 1)
            {
                _ringCounts[r] = Math.Max(1, CellCount - assigned);
            }
            else
            {
                double weight = InnerRadius + (r + 0.5) * RingThickness;
                int remainingRings = RingCount - r - 1;
                int count = Math.Clamp((int)Math.Round(CellCount * (weight / totalWeight)), 1, Math.Max(1, CellCount - assigned - remainingRings));
                _ringCounts[r] = count;
            }
            assigned += _ringCounts[r];
        }
        _ringOffsets[RingCount] = assigned;
    }

    public int RingStart(int ring) => ring >= 0 && ring < RingCount ? _ringOffsets[ring] : 0;
    public int RingCellCount(int ring) => ring >= 0 && ring < RingCount ? _ringCounts[ring] : 0;

    /// <summary>Returns the inner/outer radius and start/sweep angles (in radians, 0 = top/-90 deg) for a cell.</summary>
    public bool TryGetSector(int index, out int ring, out float r0, out float r1, out float startAngle, out float sweepAngle)
    {
        if (index < 0 || index >= CellCount || RingCount == 0)
        {
            ring = 0; r0 = r1 = startAngle = sweepAngle = 0;
            return false;
        }

        // Binary search ring offset.
        int lo = 0, hi = RingCount - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_ringOffsets[mid] <= index) lo = mid;
            else hi = mid - 1;
        }

        ring = lo;
        int local = index - _ringOffsets[ring];
        int count = Math.Max(1, _ringCounts[ring]);
        r0 = InnerRadius + ring * RingThickness;
        r1 = r0 + RingThickness;
        sweepAngle = MathF.Tau / count;
        startAngle = -MathF.PI * 0.5f + local * sweepAngle;
        return true;
    }

    /// <summary>Returns the screen-space center (x, y) of a cell on the platter.</summary>
    public (float X, float Y, float Radius, float Angle) CellCenter(int index)
    {
        if (!TryGetSector(index, out _, out float r0, out float r1, out float start, out float sweep))
            return (CenterX, CenterY, InnerRadius, -MathF.PI * 0.5f);

        float r = (r0 + r1) * 0.5f;
        float angle = start + sweep * 0.5f;
        return (CenterX + MathF.Cos(angle) * r, CenterY + MathF.Sin(angle) * r, r, angle);
    }

    /// <summary>Hit-tests a viewport point against the platter rings and returns the cell index or -1.</summary>
    public int HitTest(float x, float y)
    {
        if (CellCount == 0 || RingCount == 0) return -1;
        float dx = x - CenterX;
        float dy = y - CenterY;
        float dist = MathF.Sqrt(dx * dx + dy * dy);
        if (dist < InnerRadius || dist >= OuterRadius) return -1;

        int ring = Math.Clamp((int)((dist - InnerRadius) / RingThickness), 0, RingCount - 1);
        float angle = MathF.Atan2(dy, dx) + MathF.PI * 0.5f;
        if (angle < 0) angle += MathF.Tau;
        int count = _ringCounts[ring];
        int sector = Math.Clamp((int)(angle / MathF.Tau * count), 0, count - 1);
        int index = _ringOffsets[ring] + sector;
        return index < CellCount ? index : -1;
    }
}
