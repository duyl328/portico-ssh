using Microsoft.Win32;

namespace Portico.Windows.Services;

/// <summary>
/// Observes Windows sleep/resume events (<see cref="SystemEvents.PowerModeChanged"/>) to evict
/// stale SSH sockets in <c>porticod</c> and trigger fresh probes smoothly upon wake.
/// </summary>
public sealed class PowerLifecycleService : IDisposable
{
    private Action? _onResume;
    private ClientLogger? _logger;
    private bool _subscribed;

    public void Start(Action onResume, ClientLogger? logger = null)
    {
        if (_subscribed)
            return;
        _onResume = onResume;
        _logger = logger;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _subscribed = true;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _logger?.Info("lifecycle", "power.suspend", "System entering sleep/suspend");
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _logger?.Info("lifecycle", "power.resume", "System resumed from sleep");
            _onResume?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_subscribed)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _subscribed = false;
        }
    }
}
