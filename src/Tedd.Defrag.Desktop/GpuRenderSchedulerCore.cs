namespace Tedd.Defrag.Desktop;

/// <summary>
/// Live snapshot of the host window's OS and XAML visibility state used by
/// <see cref="GpuRenderSchedulerCore"/> so cached event flags can never get stuck.
/// </summary>
public readonly record struct WindowRenderState(
    bool IsOsVisible,
    bool IsMinimized,
    bool IsCloaked,
    bool IsForeground,
    bool? XamlVisible)
{
    public static readonly WindowRenderState VisibleDefault = new(
        IsOsVisible: true,
        IsMinimized: false,
        IsCloaked: false,
        IsForeground: false,
        XamlVisible: null);
}

/// <summary>
/// Pure, testable state machine for demand-driven VSync rendering with live window-state
/// reconciliation and automatic recovery if <c>CompositionTarget.Rendering</c> stalls.
/// </summary>
internal sealed class GpuRenderSchedulerCore : IDisposable
{
    internal static readonly TimeSpan WatchdogInterval = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan FallbackFrameInterval = TimeSpan.FromMilliseconds(33);
    internal static readonly TimeSpan StallThreshold = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan ResubscribeInterval = TimeSpan.FromSeconds(1);

    private readonly Func<float, bool> _onTick;
    private readonly Action _invalidateCanvases;
    private readonly Func<WindowRenderState> _queryWindowState;
    private readonly Action _subscribeRendering;
    private readonly Action _unsubscribeRendering;
    private readonly Action<TimeSpan> _startWatchdog;
    private readonly Action _stopWatchdog;
    private readonly Func<long> _getTimestamp;
    private readonly long _timestampFrequency;
    private readonly long _stallThresholdTicks;
    private readonly long _resubscribeIntervalTicks;

    private bool _subscribed;
    private bool _disposed;
    private bool _inFrame;
    private bool _windowVisible = true;
    private bool _windowMinimized;
    private bool _compositorHidden;
    private bool _wasOsHiddenOrMinimized;
    private bool _surfaceVisible = true;
    private bool _dirty = true;
    private bool _usingFallbackWatchdog;
    private long _lastFrameTicks;
    private long _lastRenderCallbackTicks;
    private long _lastResubscribeTicks;

    public bool IsWindowVisible => _windowVisible;
    public bool IsWindowMinimized => _windowMinimized;
    public bool IsSurfaceVisible => _surfaceVisible;
    public bool IsPaused => !_windowVisible || _windowMinimized || !_surfaceVisible;
    public bool IsRunning => _subscribed;

    public GpuRenderSchedulerCore(
        Func<float, bool> onTick,
        Action invalidateCanvases,
        Func<WindowRenderState> queryWindowState,
        Action subscribeRendering,
        Action unsubscribeRendering,
        Action<TimeSpan> startWatchdog,
        Action stopWatchdog,
        Func<long> getTimestamp,
        long timestampFrequency)
    {
        _onTick = onTick;
        _invalidateCanvases = invalidateCanvases;
        _queryWindowState = queryWindowState;
        _subscribeRendering = subscribeRendering;
        _unsubscribeRendering = unsubscribeRendering;
        _startWatchdog = startWatchdog;
        _stopWatchdog = stopWatchdog;
        _getTimestamp = getTimestamp;
        _timestampFrequency = Math.Max(1L, timestampFrequency);
        _stallThresholdTicks = Math.Max(1L, (long)(_timestampFrequency * StallThreshold.TotalSeconds));
        _resubscribeIntervalTicks = Math.Max(1L, (long)(_timestampFrequency * ResubscribeInterval.TotalSeconds));
    }

    public void SetSurfaceVisible(bool visible)
    {
        if (_disposed || _surfaceVisible == visible) return;
        _surfaceVisible = visible;
        if (visible)
        {
            _dirty = true;
            Wake();
        }
        else
        {
            UpdateSubscription();
        }
    }

    /// <summary>Marks the canvases dirty, reconciles live window state, and wakes or recovers the render loop.</summary>
    public void Wake()
    {
        if (_disposed) return;
        _dirty = true;
        RefreshWindowState(activated: false, markDirtyOnResume: false);
        if (IsPaused)
        {
            StopLoop();
            return;
        }

        EnsureRunning(allowImmediateStallRecovery: true);
    }

    /// <summary>Handles XAML <c>Window.VisibilityChanged</c> notifications without letting stale false values stick.</summary>
    public void OnWindowVisibilityChanged(bool visible)
    {
        if (_disposed) return;
        var state = _queryWindowState();
        bool osVisible = state.IsOsVisible && !state.IsCloaked;
        _wasOsHiddenOrMinimized = state.IsMinimized || !osVisible;
        _compositorHidden = !visible;
        _windowMinimized = state.IsMinimized;
        _windowVisible = osVisible && !_compositorHidden;

        if (IsPaused)
        {
            StopLoop();
            return;
        }

        if (visible)
            _dirty = true;

        if (_dirty)
            EnsureRunning(allowImmediateStallRecovery: true);
    }

    /// <summary>Handles <c>Window.Activated</c> (focus gained or lost).</summary>
    public void OnWindowActivated(bool isActivated)
    {
        if (_disposed) return;
        RefreshWindowState(activated: isActivated, markDirtyOnResume: isActivated);
    }

    /// <summary>Handles <c>AppWindow.Changed</c>, <c>Window.SizeChanged</c>, or window attachment.</summary>
    public void OnWindowStateChanged()
    {
        if (_disposed) return;
        RefreshWindowState(activated: false, markDirtyOnResume: true);
    }

    /// <summary>Invoked by <c>CompositionTarget.Rendering</c>.</summary>
    public void OnRenderingCallback()
    {
        if (_disposed)
        {
            StopLoop();
            return;
        }

        _lastRenderCallbackTicks = _getTimestamp();
        if (_usingFallbackWatchdog && _subscribed)
        {
            _usingFallbackWatchdog = false;
            _startWatchdog(WatchdogInterval);
        }

        RunFrame();
    }

    /// <summary>
    /// Low-frequency watchdog that runs ONLY while subscribed. If <c>CompositionTarget.Rendering</c>
    /// silently stops firing (e.g. after backgrounding, display sleep, or DWM reset), it re-subscribes
    /// and drives fallback frames so visuals never freeze.
    /// </summary>
    public void OnWatchdogTick()
    {
        if (_disposed || !_subscribed)
        {
            _stopWatchdog();
            return;
        }

        RefreshWindowState(activated: false, markDirtyOnResume: false);
        if (IsPaused || !_subscribed)
            return;

        long now = _getTimestamp();
        if (now - _lastRenderCallbackTicks < _stallThresholdTicks)
            return;

        RecoverStalledLoop(now, runFrameImmediately: true);
    }

    private void RefreshWindowState(bool activated, bool markDirtyOnResume)
    {
        bool wasPaused = IsPaused;
        var state = _queryWindowState();
        bool osVisible = state.IsOsVisible && !state.IsCloaked;
        bool minimized = state.IsMinimized;
        bool wasOsHiddenOrMinimized = _wasOsHiddenOrMinimized;
        _wasOsHiddenOrMinimized = minimized || !osVisible;

        if (activated || state.IsForeground || state.XamlVisible == true)
        {
            _compositorHidden = false;
        }
        else if (wasOsHiddenOrMinimized && osVisible && !minimized)
        {
            // Transitioned back from minimized/hidden/cloaked to visible on screen;
            // do not let a missed WinUI VisibilityChanged(true) leave rendering paused.
            _compositorHidden = false;
        }

        _windowMinimized = minimized;
        _windowVisible = osVisible && !_compositorHidden;

        if (IsPaused)
        {
            StopLoop();
            return;
        }

        if (markDirtyOnResume && (wasPaused || activated || wasOsHiddenOrMinimized))
            _dirty = true;

        if (_dirty)
            EnsureRunning(allowImmediateStallRecovery: activated || wasPaused || wasOsHiddenOrMinimized);
    }

    private void UpdateSubscription()
    {
        if (IsPaused)
            StopLoop();
        else if (_dirty)
            EnsureRunning(allowImmediateStallRecovery: false);
    }

    private void EnsureRunning(bool allowImmediateStallRecovery)
    {
        if (_disposed || IsPaused) return;
        if (!_subscribed)
        {
            StartLoop();
            return;
        }

        if (allowImmediateStallRecovery)
        {
            long now = _getTimestamp();
            if (now - _lastRenderCallbackTicks >= _stallThresholdTicks)
                RecoverStalledLoop(now, runFrameImmediately: true);
        }
    }

    private void StartLoop()
    {
        if (_subscribed || _disposed || IsPaused) return;
        long now = _getTimestamp();
        _lastFrameTicks = now;
        _lastRenderCallbackTicks = now;
        _lastResubscribeTicks = now;
        _usingFallbackWatchdog = false;
        _subscribed = true;
        _subscribeRendering();
        _startWatchdog(WatchdogInterval);
    }

    private void StopLoop()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _usingFallbackWatchdog = false;
        _unsubscribeRendering();
        _stopWatchdog();
    }

    private void RecoverStalledLoop(long now, bool runFrameImmediately)
    {
        if (_disposed || !_subscribed || IsPaused) return;

        if (now - _lastResubscribeTicks >= _resubscribeIntervalTicks || !_usingFallbackWatchdog)
        {
            _unsubscribeRendering();
            _subscribeRendering();
            _lastResubscribeTicks = now;
        }

        if (!_usingFallbackWatchdog)
        {
            _usingFallbackWatchdog = true;
            _startWatchdog(FallbackFrameInterval);
        }

        if (runFrameImmediately)
            RunFrame();
    }

    private void RunFrame()
    {
        if (_disposed || _inFrame) return;

        // Reconcile OS window state before rendering so we immediately stop if minimized/hidden.
        var state = _queryWindowState();
        bool osVisible = state.IsOsVisible && !state.IsCloaked;
        _wasOsHiddenOrMinimized = state.IsMinimized || !osVisible;
        if (state.IsForeground || state.XamlVisible == true)
            _compositorHidden = false;
        _windowMinimized = state.IsMinimized;
        _windowVisible = osVisible && !_compositorHidden;

        if (IsPaused)
        {
            StopLoop();
            return;
        }

        _inFrame = true;
        try
        {
            long now = _getTimestamp();
            float dt = (float)(now - _lastFrameTicks) / _timestampFrequency;
            _lastFrameTicks = now;
            dt = Math.Clamp(dt, 0f, 0.05f);

            bool needsMoreFrames = _onTick(dt);
            _invalidateCanvases();
            _dirty = needsMoreFrames;

            if (!needsMoreFrames)
                StopLoop();
        }
        finally
        {
            _inFrame = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopLoop();
    }
}
