using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.Maui.Handlers;
using Windows.Foundation;

namespace Tedd.Defrag.Desktop;

/// <summary>
/// Hardware-accelerated Win2D GPU canvas hosted as a native MAUI View on Windows.
/// Supports demand-driven rendering (0% GPU/CPU at rest) and direct WinUI pointer input.
/// </summary>
public sealed class GpuCanvasView : View
{
    public event TypedEventHandler<CanvasControl, CanvasDrawEventArgs>? Draw;
    public event TypedEventHandler<CanvasControl, CanvasCreateResourcesEventArgs>? CreateResources;
    public event EventHandler<CanvasControl?>? NativeCanvasChanged;

    public CanvasControl? NativeCanvas { get; private set; }

    public void Invalidate() => NativeCanvas?.Invalidate();

    internal void AttachNative(CanvasControl? control)
    {
        if (ReferenceEquals(NativeCanvas, control)) return;
        NativeCanvas = control;
        NativeCanvasChanged?.Invoke(this, control);
    }

    internal void RaiseCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
        => CreateResources?.Invoke(sender, args);

    internal void RaiseDraw(CanvasControl sender, CanvasDrawEventArgs args)
        => Draw?.Invoke(sender, args);
}

public sealed class GpuCanvasViewHandler : ViewHandler<GpuCanvasView, CanvasControl>
{
    public static readonly IPropertyMapper<GpuCanvasView, GpuCanvasViewHandler> Mapper =
        new PropertyMapper<GpuCanvasView, GpuCanvasViewHandler>(ViewMapper)
        {
            [nameof(View.InputTransparent)] = MapInputTransparent
        };

    public GpuCanvasViewHandler() : base(Mapper) { }

    protected override CanvasControl CreatePlatformView() => new() { IsTabStop = false };

    protected override void ConnectHandler(CanvasControl platformView)
    {
        base.ConnectHandler(platformView);
        platformView.CreateResources += OnCreateResources;
        platformView.Draw += OnDraw;
        if (VirtualView is { } view)
            ApplyInputTransparent(platformView, view);
        VirtualView?.AttachNative(platformView);
    }

    protected override void DisconnectHandler(CanvasControl platformView)
    {
        VirtualView?.AttachNative(null);
        platformView.CreateResources -= OnCreateResources;
        platformView.Draw -= OnDraw;
        platformView.RemoveFromVisualTree();
        base.DisconnectHandler(platformView);
    }

    private static void MapInputTransparent(GpuCanvasViewHandler handler, GpuCanvasView view)
    {
        if (handler.PlatformView is { } control)
            ApplyInputTransparent(control, view);
    }

    private static void ApplyInputTransparent(CanvasControl control, GpuCanvasView view)
    {
        control.IsHitTestVisible = !view.InputTransparent;
        control.IsTabStop = false;
    }

    private void OnCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
        => VirtualView?.RaiseCreateResources(sender, args);

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
        => VirtualView?.RaiseDraw(sender, args);
}
