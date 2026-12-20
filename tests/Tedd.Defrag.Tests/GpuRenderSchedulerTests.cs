using Tedd.Defrag.Desktop;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class GpuRenderSchedulerTests
{
    private const long TicksPerSecond = 1_000_000;

    [Fact]
    public void ResumesAfterMinimizeAndRestoreEvenWhenVisibilityChangedTrueIsMissed()
    {
        var harness = new SchedulerHarness();
        harness.Animating = true;
        harness.Core.Wake();
        Assert.True(harness.Core.IsRunning);

        // Minimize mid-animation (both AppWindow state and XAML VisibilityChanged(false) fire)
        harness.State = new(IsOsVisible: true, IsMinimized: true, IsCloaked: false, IsForeground: false, XamlVisible: false);
        harness.Core.OnWindowVisibilityChanged(false);
        harness.Core.OnWindowStateChanged();

        Assert.True(harness.Core.IsPaused);
        Assert.False(harness.Core.IsRunning);
        Assert.False(harness.WatchdogRunning);

        // Background poll wakes while still minimized -> must stay paused at 0%
        harness.Core.Wake();
        Assert.True(harness.Core.IsPaused);
        Assert.False(harness.Core.IsRunning);

        // Restore window: Windows App SDK 1.8 fires AppWindow.Changed (size/position),
        // and even if XAML VisibilityChanged(true) was missed and XamlVisible is stale false,
        // live OS state is not minimized and visible.
        harness.State = new(IsOsVisible: true, IsMinimized: false, IsCloaked: false, IsForeground: false, XamlVisible: false);
        harness.Core.OnWindowStateChanged();

        Assert.False(harness.Core.IsPaused);
        Assert.False(harness.Core.IsWindowMinimized);
        Assert.True(harness.Core.IsWindowVisible);
        Assert.True(harness.Core.IsRunning);

        harness.AdvanceMs(16);
        harness.Core.OnRenderingCallback();
        Assert.Equal(1, harness.Invalidations);
    }

    [Fact]
    public void RecoversOnWakeAndActivationWhenXamlVisibilityWasStuckFalse()
    {
        var harness = new SchedulerHarness();
        harness.Animating = false;
        harness.Core.Wake();
        harness.AdvanceMs(16);
        harness.Core.OnRenderingCallback();
        Assert.False(harness.Core.IsRunning);
        Assert.Equal(1, harness.Invalidations);

        // Screen locks or window becomes hidden via XAML VisibilityChanged(false)
        harness.State = new(IsOsVisible: true, IsMinimized: false, IsCloaked: false, IsForeground: false, XamlVisible: false);
        harness.Core.OnWindowVisibilityChanged(false);
        Assert.True(harness.Core.IsPaused);

        // Background polling while locked must NOT resume rendering
        harness.Core.Wake();
        Assert.True(harness.Core.IsPaused);
        Assert.False(harness.Core.IsRunning);

        // User brings window to foreground / clicks a drive button even if VisibilityChanged(true) never fired
        harness.State = new(IsOsVisible: true, IsMinimized: false, IsCloaked: false, IsForeground: true, XamlVisible: false);
        harness.Core.Wake();

        Assert.False(harness.Core.IsPaused);
        Assert.True(harness.Core.IsRunning);
        harness.AdvanceMs(16);
        harness.Core.OnRenderingCallback();
        Assert.Equal(2, harness.Invalidations);
        Assert.False(harness.Core.IsRunning);
    }

    [Fact]
    public void RecoversAutomaticallyWhenCompositionTargetRenderingStalls()
    {
        var harness = new SchedulerHarness();
        harness.Animating = true;
        harness.Core.Wake();
        Assert.True(harness.Core.IsRunning);
        Assert.Equal(1, harness.SubscribeCount);

        // Normal VSync frame runs
        harness.AdvanceMs(16);
        harness.Core.OnRenderingCallback();
        Assert.Equal(1, harness.Invalidations);
        Assert.Equal(GpuRenderSchedulerCore.WatchdogInterval, harness.WatchdogInterval);

        // CompositionTarget.Rendering silently stops firing for > 250ms while window stays visible
        harness.AdvanceMs(300);
        harness.Core.OnWatchdogTick();

        // Watchdog should re-subscribe CompositionTarget.Rendering, switch to fallback cadence, and draw immediately
        Assert.Equal(2, harness.SubscribeCount);
        Assert.Equal(1, harness.UnsubscribeCount);
        Assert.Equal(2, harness.Invalidations);
        Assert.Equal(GpuRenderSchedulerCore.FallbackFrameInterval, harness.WatchdogInterval);

        // Clicking a button / changing drive (Wake) while stalled also drives an immediate frame
        harness.AdvanceMs(300);
        harness.Core.Wake();
        Assert.Equal(3, harness.Invalidations);

        // Once CompositionTarget.Rendering resumes, watchdog returns to low-frequency monitoring
        harness.AdvanceMs(16);
        harness.Core.OnRenderingCallback();
        Assert.Equal(4, harness.Invalidations);
        Assert.Equal(GpuRenderSchedulerCore.WatchdogInterval, harness.WatchdogInterval);

        // Once animation settles, both rendering subscription and watchdog stop completely
        harness.Animating = false;
        harness.AdvanceMs(16);
        harness.Core.OnRenderingCallback();
        Assert.Equal(5, harness.Invalidations);
        Assert.False(harness.Core.IsRunning);
        Assert.False(harness.WatchdogRunning);
    }

    [Fact]
    public void PausesWhenCloakedOnAnotherVirtualDesktopAndResumesWhenUncloaked()
    {
        var harness = new SchedulerHarness();
        harness.Animating = true;
        harness.Core.Wake();
        Assert.True(harness.Core.IsRunning);

        // Window moves to another virtual desktop (DWM cloaked)
        harness.State = new(IsOsVisible: true, IsMinimized: false, IsCloaked: true, IsForeground: false, XamlVisible: false);
        harness.Core.OnWindowVisibilityChanged(false);
        Assert.True(harness.Core.IsPaused);
        Assert.False(harness.Core.IsRunning);

        // Switching back uncloaks the window
        harness.State = new(IsOsVisible: true, IsMinimized: false, IsCloaked: false, IsForeground: false, XamlVisible: false);
        harness.Core.OnWindowStateChanged();
        Assert.False(harness.Core.IsPaused);
        Assert.True(harness.Core.IsRunning);
    }

    [Fact]
    public void ActivationRepaintsAndClearsStalePause()
    {
        var harness = new SchedulerHarness();
        harness.Animating = false;
        harness.Core.Wake();
        harness.AdvanceMs(16);
        harness.Core.OnRenderingCallback();
        Assert.Equal(1, harness.Invalidations);
        Assert.False(harness.Core.IsRunning);

        // Window loses focus (visible on another monitor) -> stays unpaused
        harness.State = new(IsOsVisible: true, IsMinimized: false, IsCloaked: false, IsForeground: false, XamlVisible: true);
        harness.Core.OnWindowActivated(false);
        Assert.False(harness.Core.IsPaused);

        // Window is hidden via VisibilityChanged(false), then activated again without VisibilityChanged(true)
        harness.State = new(IsOsVisible: true, IsMinimized: false, IsCloaked: false, IsForeground: false, XamlVisible: false);
        harness.Core.OnWindowVisibilityChanged(false);
        Assert.True(harness.Core.IsPaused);

        harness.State = new(IsOsVisible: true, IsMinimized: false, IsCloaked: false, IsForeground: true, XamlVisible: false);
        harness.Core.OnWindowActivated(true);
        Assert.False(harness.Core.IsPaused);
        Assert.True(harness.Core.IsRunning);

        harness.AdvanceMs(16);
        harness.Core.OnRenderingCallback();
        Assert.Equal(2, harness.Invalidations);
        Assert.False(harness.Core.IsRunning);
    }

    [Fact]
    public void SurfaceVisibilityPausesAndResumesCleanly()
    {
        var harness = new SchedulerHarness();
        harness.Animating = true;
        harness.Core.Wake();
        Assert.True(harness.Core.IsRunning);

        harness.Core.SetSurfaceVisible(false);
        Assert.True(harness.Core.IsPaused);
        Assert.False(harness.Core.IsRunning);
        Assert.False(harness.WatchdogRunning);

        harness.Core.SetSurfaceVisible(true);
        Assert.False(harness.Core.IsPaused);
        Assert.True(harness.Core.IsRunning);
    }

    private sealed class SchedulerHarness
    {
        public WindowRenderState State = new(
            IsOsVisible: true,
            IsMinimized: false,
            IsCloaked: false,
            IsForeground: true,
            XamlVisible: true);

        public bool Animating;
        public int Ticks;
        public int Invalidations;
        public int SubscribeCount;
        public int UnsubscribeCount;
        public bool WatchdogRunning;
        public TimeSpan WatchdogInterval;
        public long NowTicks = TicksPerSecond;

        public GpuRenderSchedulerCore Core { get; }

        public SchedulerHarness()
        {
            Core = new GpuRenderSchedulerCore(
                onTick: _ => { Ticks++; return Animating; },
                invalidateCanvases: () => Invalidations++,
                queryWindowState: () => State,
                subscribeRendering: () => SubscribeCount++,
                unsubscribeRendering: () => UnsubscribeCount++,
                startWatchdog: interval => { WatchdogRunning = true; WatchdogInterval = interval; },
                stopWatchdog: () => WatchdogRunning = false,
                getTimestamp: () => NowTicks,
                timestampFrequency: TicksPerSecond);
        }

        public void AdvanceMs(int milliseconds) => NowTicks += milliseconds * (TicksPerSecond / 1000);
    }
}
