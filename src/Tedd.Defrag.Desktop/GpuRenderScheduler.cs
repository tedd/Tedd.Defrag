using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Tedd.Defrag.Desktop;

/// <summary>
/// Demand-driven VSync render scheduler that subscribes to <see cref="CompositionTarget.Rendering"/>
/// ONLY while the window is visible, not minimized, the map surface is active, and an animation or
/// redraw is pending. Drops to 0% GPU and 0% CPU when minimized, hidden, or at rest.
/// </summary>
public sealed class GpuRenderScheduler : IDisposable
{
    private readonly Func<float, bool> _onTick;
    private readonly Action _invalidateCanvases;
    private Microsoft.UI.Xaml.Window? _winUiWindow;
    private AppWindow? _appWindow;

    private bool _subscribed;
    private bool _disposed;
    private bool _windowVisible = true;
    private bool _windowMinimized;
    private bool _surfaceVisible = true;
    private bool _dirty = true;
    private long _lastTimestamp;

    public bool IsWindowVisible => _windowVisible;
    public bool IsWindowMinimized => _windowMinimized;
    public bool IsSurfaceVisible => _surfaceVisible;
    public bool IsPaused => !_windowVisible || _windowMinimized || !_surfaceVisible;
    public bool IsRunning => _subscribed;

    public GpuRenderScheduler(Func<float, bool> onTick, Action invalidateCanvases)
    {
        _onTick = onTick;
        _invalidateCanvases = invalidateCanvases;
    }

    /// <summary>Hooks native WinUI 3 Window visibility and AppWindow minimized-state notifications.</summary>
    public void AttachWindow(Microsoft.UI.Xaml.Window? winUiWindow)
    {
        DetachWindow();
        if (winUiWindow == null || _disposed) return;

        _winUiWindow = winUiWindow;
        _windowVisible = winUiWindow.Visible;
        _winUiWindow.VisibilityChanged += OnWindowVisibilityChanged;

        try
        {
            _appWindow = winUiWindow.AppWindow;
            if (_appWindow != null)
            {
                _windowMinimized = IsMinimized(_appWindow);
                _appWindow.Changed += OnAppWindowChanged;
            }
        }
        catch
        {
            _appWindow = null;
        }

        UpdateSubscription();
    }

    public void SetSurfaceVisible(bool visible)
    {
        if (_surfaceVisible == visible) return;
        _surfaceVisible = visible;
        if (visible && _dirty)
            Wake();
        else
            UpdateSubscription();
    }

    /// <summary>Wakes the render loop (or marks dirty if currently hidden/minimized).</summary>
    public void Wake()
    {
        if (_disposed) return;
        _dirty = true;
        if (IsPaused)
        {
            StopLoop();
            return;
        }
        StartLoop();
    }

    private void OnWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        _windowVisible = args.Visible;
        if (!IsPaused && _dirty)
            StartLoop();
        else
            UpdateSubscription();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPresenterChange && !args.DidVisibilityChange) return;
        _windowMinimized = IsMinimized(sender);
        if (!IsPaused && _dirty)
            StartLoop();
        else
            UpdateSubscription();
    }

    private static bool IsMinimized(AppWindow appWindow)
        => appWindow.Presenter is OverlappedPresenter overlapped &&
           overlapped.State == OverlappedPresenterState.Minimized;

    private void UpdateSubscription()
    {
        if (IsPaused)
            StopLoop();
        else if (_dirty)
            StartLoop();
    }

    private void StartLoop()
    {
        if (_subscribed || _disposed || IsPaused) return;
        _lastTimestamp = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRendering;
        _subscribed = true;
    }

    private void StopLoop()
    {
        if (!_subscribed) return;
        CompositionTarget.Rendering -= OnRendering;
        _subscribed = false;
    }

    private void OnRendering(object? sender, object e)
    {
        if (_disposed || IsPaused)
        {
            StopLoop();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        float dt = (float)(now - _lastTimestamp) / Stopwatch.Frequency;
        _lastTimestamp = now;
        dt = Math.Clamp(dt, 0f, 0.05f);

        bool needsMoreFrames = _onTick(dt);
        _invalidateCanvases();
        _dirty = needsMoreFrames;

        if (!needsMoreFrames)
            StopLoop();
    }

    private void DetachWindow()
    {
        if (_winUiWindow != null)
        {
            _winUiWindow.VisibilityChanged -= OnWindowVisibilityChanged;
            _winUiWindow = null;
        }
        if (_appWindow != null)
        {
            _appWindow.Changed -= OnAppWindowChanged;
            _appWindow = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopLoop();
        DetachWindow();
    }
}
