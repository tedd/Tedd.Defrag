using System.Runtime.CompilerServices;
using Tedd.Defrag.Cli.Tui;
using Tedd.Defrag.Client;
using Tedd.Defrag.Core;
using Tedd.Defrag.Windows;
using Tedd.TUI;
using Tedd.TUI.Media;
using Tedd.TUI.Platform.Console;
using Tedd.TUI.Platform.WindowsTerminal;
using KeyEventArgs = Tedd.TUI.KeyEventArgs;
using MouseEventArgs = Tedd.TUI.MouseEventArgs;
using MouseWheelEventArgs = Tedd.TUI.MouseWheelEventArgs;
using Size = Tedd.TUI.Size;

[assembly: InternalsVisibleTo("Tedd.Defrag.Tests")]

namespace Tedd.Defrag.Cli;

internal sealed class TerminalDashboard : UIElement
{
    private readonly DefragClient _client = new();
    private readonly SpeedDiskState _state;
    private readonly CancellationTokenSource _stop = new();
    private TuiApp? _app;
    private int _systemShutdown;

    private TerminalDashboard(VolumeInfo volume)
    {
        Focusable = true;
        _state = new SpeedDiskState(volume, new BrokerSpeedDiskBackend(_client), Invalidate, () => _app?.Stop());
    }

    public static void Run(string volume)
    {
        var info = VolumeDiscovery.Get(volume);
        FileSystemCapabilities.Validate(info.FileSystem, Operation.Analyze);

        var dashboard = new TerminalDashboard(info);
        var window = new TuiWindow { Content = dashboard };
        var app = new TuiApp(window, new WindowsTerminalPlatform());
        dashboard._app = app;

        using var completed = new ManualResetEventSlim(false);
        using var shutdownHook = WindowsShutdown.RegisterConsoleShutdown(_ =>
        {
            Volatile.Write(ref dashboard._systemShutdown, 1);
            dashboard._stop.Cancel();
            app.Stop();
        }, completed);

        _ = dashboard.PollAsync();
        try
        {
            app.Run();
        }
        finally
        {
            dashboard._stop.Cancel();
            try
            {
                bool systemShutdown = Volatile.Read(ref dashboard._systemShutdown) != 0;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(systemShutdown ? 3 : 2));
                if (systemShutdown)
                    dashboard._client.ShutdownWorker(timeout.Token).GetAwaiter().GetResult();
                else
                    dashboard._client.StopIdleWorker(timeout.Token).GetAwaiter().GetResult();
            }
            catch { }
            completed.Set();
        }
    }

    protected override Size MeasureOverride(Size availableSize) => availableSize;

    public override void OnKeyDown(KeyEventArgs e)
    {
        _state.HandleKey(e.Key, e.KeyChar, e.Modifiers);
        e.Handled = true;
    }

    public override void OnMouseDown(MouseEventArgs e)
    {
        _state.HandleMouseDown(e.X, e.Y);
        e.Handled = true;
    }

    public override void OnMouseMove(MouseEventArgs e)
    {
        _state.HandleMouseMove(e.X, e.Y);
        e.Handled = true;
    }

    public override void OnMouseWheel(MouseWheelEventArgs e)
    {
        _state.HandleMouseWheel(e.Delta);
        e.Handled = true;
    }

    public override void Render(VirtualBuffer buffer, int offsetX, int offsetY)
        => SpeedDiskRenderer.Render(buffer, _state);

    private async Task PollAsync()
    {
        await _state.TryAttachActiveJobAsync(_stop.Token);
        int tick = 0;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (_state.JobId != Guid.Empty)
                {
                    await _state.PollOnceAsync(_stop.Token);
                    if (++tick % 3 == 0 && _state.HasActiveJob) Invalidate();
                }
                await Task.Delay(200, _stop.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _state.SetNotice(ex.Message);
                try { await Task.Delay(500, _stop.Token); }
                catch (OperationCanceledException) { break; }
            }
        }
    }
}
