namespace Tedd.Defrag.Visualization;

/// <summary>Visual layout mode for the volume allocation map.</summary>
public enum MapViewMode
{
    /// <summary>Classic left-to-right, top-to-bottom linear cluster grid.</summary>
    Linear = 0,

    /// <summary>Space-filling Hilbert curve that preserves spatial locality of contiguous files.</summary>
    Hilbert = 1,

    /// <summary>Concentric disk platter rings with an animated read/write actuator arm.</summary>
    Radial = 2
}
