using Microsoft.Win32;

namespace Portico.Windows.Services;

/// <summary>
/// Observes Windows sleep/resume events (<see cref="SystemEvents.PowerModeChanged"/>) to evict
/// stale SSH sockets in <c>porticod</c> and trigger fresh probes smoothly upon wake.
/// </summary>
public sealed class PowerLifecycleService : IDisposable
{
    private Action? _onResume;
    private bool _subscribed;

    public void Start(Action onResume)
    {
        if (_subscribed)
            return;
        _onResume = onResume;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _subscribed = true;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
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
