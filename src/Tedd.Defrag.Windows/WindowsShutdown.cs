using System.Runtime.InteropServices;

namespace Tedd.Defrag.Windows;

/// <summary>
/// Hooks native Windows shutdown and sign-out notifications for console processes
/// (<c>SetConsoleCtrlHandler</c>) and Win32 windows (<c>WM_QUERYENDSESSION</c> / <c>WM_ENDSESSION</c>).
/// </summary>
public static class WindowsShutdown
{
    private const uint CtrlCloseEvent = 2;
    private const uint CtrlLogoffEvent = 5;
    private const uint CtrlShutdownEvent = 6;

    private const uint WmQueryEndSession = 0x0011;
    private const uint WmEndSession = 0x0016;
    private const uint WmNcDestroy = 0x0082;

    private static long _nextSubclassId;

    /// <summary>
    /// Registers a console control handler that responds to <c>CTRL_CLOSE_EVENT</c>,
    /// <c>CTRL_LOGOFF_EVENT</c>, and <c>CTRL_SHUTDOWN_EVENT</c>.
    /// </summary>
    /// <param name="onShutdown">Invoked once with a human-readable shutdown reason.</param>
    /// <param name="completion">
    /// Optional event signalled by the process once graceful shutdown finishes.
    /// Windows terminates a console process as soon as the control handler returns,
    /// so waiting on this event gives the process time to flush state and exit cleanly.
    /// </param>
    /// <param name="waitTimeout">Maximum time the handler waits for <paramref name="completion"/>. Defaults to 4 seconds.</param>
    public static IDisposable RegisterConsoleShutdown(Action<string> onShutdown, ManualResetEventSlim? completion = null, TimeSpan? waitTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(onShutdown);
        return new ConsoleShutdownRegistration(onShutdown, completion, waitTimeout ?? TimeSpan.FromSeconds(4));
    }

    /// <summary>
    /// Subclasses a top-level Win32 window so <c>WM_QUERYENDSESSION</c> immediately returns <c>TRUE</c>
    /// and <c>WM_ENDSESSION</c> (when <c>wParam != 0</c>) invokes <paramref name="onEndSession"/>.
    /// </summary>
    public static IDisposable RegisterWindowShutdown(nint hWnd, Action onEndSession)
    {
        ArgumentNullException.ThrowIfNull(onEndSession);
        if (hWnd == 0) return EmptyDisposable.Instance;
        return new WindowShutdownRegistration(hWnd, onEndSession);
    }

    internal static string DescribeConsoleEvent(uint ctrlType) => ctrlType switch
    {
        CtrlShutdownEvent => "Cancelled because Windows is shutting down.",
        CtrlLogoffEvent => "Cancelled because Windows is signing out.",
        CtrlCloseEvent => "Cancelled because the console closed.",
        _ => "Cancelled because the process is shutting down."
    };

    private delegate bool ConsoleCtrlRoutine(uint ctrlType);
    private delegate nint SubclassProc(nint hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlRoutine handler, [MarshalAs(UnmanagedType.Bool)] bool add);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hWnd, uint uMsg, nuint wParam, nint lParam);

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class ConsoleShutdownRegistration : IDisposable
    {
        private readonly Action<string> _onShutdown;
        private readonly ManualResetEventSlim? _completion;
        private readonly TimeSpan _waitTimeout;
        private readonly ConsoleCtrlRoutine _handler;
        private readonly bool _registered;
        private int _triggered;
        private int _disposed;

        public ConsoleShutdownRegistration(Action<string> onShutdown, ManualResetEventSlim? completion, TimeSpan waitTimeout)
        {
            _onShutdown = onShutdown;
            _completion = completion;
            _waitTimeout = waitTimeout;
            _handler = HandleControlEvent;
            _registered = SetConsoleCtrlHandler(_handler, add: true);
        }

        private bool HandleControlEvent(uint ctrlType)
        {
            if (ctrlType is not (CtrlCloseEvent or CtrlLogoffEvent or CtrlShutdownEvent))
                return false;

            if (Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                try { _onShutdown(DescribeConsoleEvent(ctrlType)); }
                catch { }
            }

            try { _completion?.Wait(_waitTimeout); }
            catch (ObjectDisposedException) { }
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (_registered)
                SetConsoleCtrlHandler(_handler, add: false);
        }
    }

    private sealed class WindowShutdownRegistration : IDisposable
    {
        private readonly nint _hWnd;
        private readonly Action _onEndSession;
        private readonly SubclassProc _proc;
        private readonly nuint _subclassId;
        private readonly bool _registered;
        private int _triggered;
        private int _removed;

        public WindowShutdownRegistration(nint hWnd, Action onEndSession)
        {
            _hWnd = hWnd;
            _onEndSession = onEndSession;
            _proc = WindowProc;
            _subclassId = (nuint)Interlocked.Increment(ref _nextSubclassId);
            _registered = SetWindowSubclass(_hWnd, _proc, _subclassId, 0);
        }

        private nint WindowProc(nint hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
        {
            if (uMsg == WmQueryEndSession)
                return 1; // TRUE: obey Windows shutdown/sign-out without blocking.

            if (uMsg == WmEndSession)
            {
                if (wParam != 0 && Interlocked.Exchange(ref _triggered, 1) == 0)
                {
                    try { _onEndSession(); }
                    catch { }
                }
                return 0;
            }

            if (uMsg == WmNcDestroy)
            {
                nint result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                Remove();
                return result;
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        private void Remove()
        {
            if (Interlocked.Exchange(ref _removed, 1) != 0) return;
            if (_registered)
                RemoveWindowSubclass(_hWnd, _proc, _subclassId);
        }

        public void Dispose() => Remove();
    }
}
