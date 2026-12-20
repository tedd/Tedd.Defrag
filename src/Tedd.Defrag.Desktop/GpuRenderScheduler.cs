using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Tedd.Defrag.Desktop;

/// <summary>
/// Demand-driven VSync render scheduler that subscribes to <see cref="CompositionTarget.Rendering"/>
/// ONLY while the window is visible, not minimized, the map surface is active, and an animation or
/// redraw is pending. Drops to 0% GPU and 0% CPU when minimized, hidden, or at rest, and recovers
/// automatically from missed WinUI visibility/restore events or stalled compositor ticks.
/// </summary>
public sealed class GpuRenderScheduler : IDisposable
{
    private const uint DwmwaCloaked = 14;

    private readonly GpuRenderSchedulerCore _core;
    private Microsoft.UI.Xaml.Window? _winUiWindow;
    private AppWindow? _appWindow;
    private nint _hwnd;
    private DispatcherQueueTimer? _watchdogTimer;
    private bool _disposed;

    public bool IsWindowVisible => _core.IsWindowVisible;
    public bool IsWindowMinimized => _core.IsWindowMinimized;
    public bool IsSurfaceVisible => _core.IsSurfaceVisible;
    public bool IsPaused => _core.IsPaused;
    public bool IsRunning => _core.IsRunning;

    public GpuRenderScheduler(Func<float, bool> onTick, Action invalidateCanvases)
    {
        _core = new GpuRenderSchedulerCore(
            onTick,
            invalidateCanvases,
            QueryWindowState,
            SubscribeRendering,
            UnsubscribeRendering,
            StartWatchdog,
            StopWatchdog,
            Stopwatch.GetTimestamp,
            Stopwatch.Frequency);
    }

    /// <summary>Hooks native WinUI 3 Window and AppWindow visibility/activation/minimize notifications.</summary>
    public void AttachWindow(Microsoft.UI.Xaml.Window? winUiWindow)
    {
        DetachWindow();
        if (winUiWindow == null || _disposed) return;

        _winUiWindow = winUiWindow;
        _winUiWindow.VisibilityChanged += OnWindowVisibilityChanged;
        _winUiWindow.Activated += OnWindowActivated;
        _winUiWindow.SizeChanged += OnWindowSizeChanged;

        try
        {
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(winUiWindow);
        }
        catch
        {
            _hwnd = 0;
        }

        try
        {
            _appWindow = winUiWindow.AppWindow;
            if (_appWindow != null)
                _appWindow.Changed += OnAppWindowChanged;
        }
        catch
        {
            _appWindow = null;
        }

        EnsureWatchdogTimer(winUiWindow.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread());
        _core.OnWindowStateChanged();
    }

    public void SetSurfaceVisible(bool visible) => _core.SetSurfaceVisible(visible);

    /// <summary>Wakes the render loop (or marks dirty if currently hidden/minimized).</summary>
    public void Wake() => _core.Wake();

    private void OnWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
        => _core.OnWindowVisibilityChanged(args.Visible);

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
        => _core.OnWindowActivated(args.WindowActivationState != WindowActivationState.Deactivated);

    private void OnWindowSizeChanged(object sender, WindowSizeChangedEventArgs args)
        => _core.OnWindowStateChanged();

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        // Note: In Windows App SDK 1.7.4+/1.8, restoring a minimized window often fires
        // DidSizeChange/DidPositionChange/DidZOrderChange without DidPresenterChange or
        // DidVisibilityChange, so always reconcile live state on AppWindow.Changed.
        _core.OnWindowStateChanged();
    }

    private WindowRenderState QueryWindowState()
    {
        if (_winUiWindow == null && _appWindow == null && _hwnd == 0)
            return WindowRenderState.VisibleDefault;

        bool appVisible = true;
        bool presenterMinimized = false;
        if (_appWindow != null)
        {
            try
            {
                appVisible = _appWindow.IsVisible;
                presenterMinimized = IsMinimized(_appWindow);
            }
            catch
            {
                // Ignore transient WinRT errors during window teardown.
            }
        }

        bool osVisible = appVisible;
        bool minimized = presenterMinimized;
        bool cloaked = false;
        bool foreground = false;

        if (_hwnd != 0)
        {
            osVisible = appVisible && NativeMethods.IsWindowVisible(_hwnd);
            minimized = NativeMethods.IsIconic(_hwnd);
            cloaked = IsWindowCloaked(_hwnd);
            foreground = NativeMethods.GetForegroundWindow() == _hwnd;
        }

        bool? xamlVisible = null;
        if (_winUiWindow != null)
        {
            try { xamlVisible = _winUiWindow.Visible; }
            catch { xamlVisible = null; }
        }

        return new WindowRenderState(
            IsOsVisible: osVisible,
            IsMinimized: minimized,
            IsCloaked: cloaked,
            IsForeground: foreground,
            XamlVisible: xamlVisible);
    }

    private static bool IsMinimized(AppWindow appWindow)
        => appWindow.Presenter is OverlappedPresenter overlapped &&
           overlapped.State == OverlappedPresenterState.Minimized;

    private static bool IsWindowCloaked(nint hwnd)
        => NativeMethods.DwmGetWindowAttribute(hwnd, DwmwaCloaked, out uint cloaked, sizeof(uint)) == 0 && cloaked != 0;

    private void SubscribeRendering() => CompositionTarget.Rendering += OnRendering;

    private void UnsubscribeRendering() => CompositionTarget.Rendering -= OnRendering;

    private void OnRendering(object? sender, object e) => _core.OnRenderingCallback();

    private void EnsureWatchdogTimer(DispatcherQueue? queue)
    {
        if (queue == null || _watchdogTimer != null) return;
        _watchdogTimer = queue.CreateTimer();
        _watchdogTimer.IsRepeating = true;
        _watchdogTimer.Tick += OnWatchdogTick;
    }

    private void StartWatchdog(TimeSpan interval)
    {
        if (_disposed) return;
        EnsureWatchdogTimer(_winUiWindow?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread());
        if (_watchdogTimer == null) return;
        if (_watchdogTimer.Interval != interval)
            _watchdogTimer.Interval = interval;
        if (!_watchdogTimer.IsRunning)
            _watchdogTimer.Start();
    }

    private void StopWatchdog()
    {
        if (_watchdogTimer?.IsRunning == true)
            _watchdogTimer.Stop();
    }

    private void OnWatchdogTick(DispatcherQueueTimer sender, object args) => _core.OnWatchdogTick();

    private void DetachWindow()
    {
        if (_winUiWindow != null)
        {
            _winUiWindow.VisibilityChanged -= OnWindowVisibilityChanged;
            _winUiWindow.Activated -= OnWindowActivated;
            _winUiWindow.SizeChanged -= OnWindowSizeChanged;
            _winUiWindow = null;
        }
        if (_appWindow != null)
        {
            _appWindow.Changed -= OnAppWindowChanged;
            _appWindow = null;
        }
        _hwnd = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _core.Dispose();
        if (_watchdogTimer != null)
        {
            _watchdogTimer.Stop();
            _watchdogTimer.Tick -= OnWatchdogTick;
            _watchdogTimer = null;
        }
        DetachWindow();
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(nint hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsIconic(nint hWnd);

        [DllImport("user32.dll")]
        public static extern nint GetForegroundWindow();

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(nint hwnd, uint dwAttribute, out uint pvAttribute, int cbAttribute);
    }
}
