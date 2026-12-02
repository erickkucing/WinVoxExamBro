using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Serilog;

namespace ExamBro.Exam.Services;

/// <summary>
/// Keeps the Windows display and system awake throughout an active exam session
/// using <c>SetThreadExecutionState</c> on the owning UI thread so idle periods
/// (such as handwritten essay questions) never dim, lock, or switch desktop.
/// </summary>
public sealed class DisplayKeepAwakeService : IDisposable
{
    private static readonly ILogger Log = Serilog.Log.ForContext<DisplayKeepAwakeService>();

    private const uint ES_SYSTEM_REQUIRED = 0x00000001;
    private const uint ES_DISPLAY_REQUIRED = 0x00000002;
    private const uint ES_CONTINUOUS = 0x80000000;

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _refreshTimer;
    private readonly object _stateLock = new();
    private bool _engaged;
    private volatile bool _disposed;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    public DisplayKeepAwakeService(Dispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _refreshTimer.Tick += OnRefreshTick;
    }

    /// <summary>
    /// Enables continuous system and display wake-lock on the UI thread.
    /// </summary>
    public void Engage()
    {
        if (_disposed)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_disposed || _engaged)
            {
                return;
            }
            _engaged = true;
        }

        ApplyExecutionStateOnUiThread(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);
        RunOnDispatcher(() =>
        {
            if (!_disposed && _engaged)
            {
                _refreshTimer.Start();
            }
        });
        Log.Information("DisplayKeepAwakeService engaged (display and system sleep inhibited during exam).");
    }

    /// <summary>
    /// Releases the wake-lock on the UI thread and restores normal Windows power policy.
    /// </summary>
    public void Disengage()
    {
        bool wasEngaged;
        lock (_stateLock)
        {
            wasEngaged = _engaged;
            _engaged = false;
        }

        RunOnDispatcher(() => _refreshTimer.Stop());
        if (wasEngaged)
        {
            ApplyExecutionStateOnUiThread(ES_CONTINUOUS);
            Log.Information("DisplayKeepAwakeService disengaged (Windows power policy restored).");
        }
    }

    private void OnRefreshTick(object? sender, EventArgs e)
    {
        if (_disposed || !_engaged)
        {
            return;
        }

        ApplyExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);
    }

    private void RunOnDispatcher(Action action)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _dispatcher.BeginInvoke(action);
        }
    }

    private void ApplyExecutionStateOnUiThread(uint flags)
    {
        if (_dispatcher.CheckAccess())
        {
            ApplyExecutionState(flags);
        }
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            _dispatcher.BeginInvoke(() => ApplyExecutionState(flags));
        }
    }

    private static void ApplyExecutionState(uint flags)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        try
        {
            uint previous = SetThreadExecutionState(flags);
            if (previous == 0)
            {
                Log.Debug("SetThreadExecutionState(0x{Flags:X8}) returned 0", flags);
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "SetThreadExecutionState failed for flags 0x{Flags:X8}", flags);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Disengage();
        _disposed = true;
    }
}
