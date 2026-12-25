using Watchpoint.Registry.Contracts;

namespace Watchpoint.Synoptics.Internal.Live;

/// <summary>
/// When what a subscriber reads of a plan may have changed (spec SYN §7.4): a publish on this node or, through the revisions
/// of the configuration (STO §7.4), on another; and a change of the registry, which a plan is reduced by. A change of rights
/// is not one of these: the hub resyncs the subscription.
/// </summary>
internal sealed class PlanChanges : IDisposable
{
    /// <summary>Changes of the registry come in bursts (a discovery, an import): the first is told after this.</summary>
    public static readonly TimeSpan RegistryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>While they go on, the wait doubles up to this: every open plan is read for each time.</summary>
    public static readonly TimeSpan LongestDelay = TimeSpan.FromSeconds(30);

    /// <summary>The changes go on when the next follows the last told one within this.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);

    private readonly IRegistryReader _registry;
    private readonly TimeProvider _time;
    private readonly ITimer _later;
    private readonly Lock _sync = new();
    private TimeSpan _delay = RegistryDelay;
    private long? _told;
    private bool _waiting;

    public PlanChanges(IRegistryReader registry, TimeProvider time)
    {
        _registry = registry;
        _time = time;
        _later = time.CreateTimer(_ => Later(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        registry.Changed += OnRegistryChanged;
    }

    public event Action? Changed;

    /// <summary>Plans were published or deleted.</summary>
    public void Published() => Changed?.Invoke();

    public void Dispose()
    {
        _registry.Changed -= OnRegistryChanged;
        _later.Dispose();
    }

    private void OnRegistryChanged(object? sender, RegistryChangedEventArgs e)
    {
        lock (_sync)
        {
            if (_waiting)
            {
                return;
            }

            _waiting = true;
            var goingOn = _told is { } last && _time.GetElapsedTime(last) < Quiet;
            _delay = !goingOn ? RegistryDelay : _delay * 2 < LongestDelay ? _delay * 2 : LongestDelay;
            _later.Change(_delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void Later()
    {
        // Before it is told: a change from here on is told again.
        lock (_sync)
        {
            _waiting = false;
            _told = _time.GetTimestamp();
        }

        Changed?.Invoke();
    }
}
