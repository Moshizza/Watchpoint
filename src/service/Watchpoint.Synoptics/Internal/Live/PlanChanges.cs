using Watchpoint.Registry.Contracts;

namespace Watchpoint.Synoptics.Internal.Live;

/// <summary>
/// When what a subscriber reads of a plan may have changed (spec SYN §7.4): a publish on this node or, through the revisions
/// of the configuration (STO §7.4), on another; and a change of the registry, which a plan is reduced by. A change of rights
/// is not one of these: the hub resyncs the subscription.
/// </summary>
internal sealed class PlanChanges : IDisposable
{
    /// <summary>Changes of the registry come in bursts (a discovery): they are told once.</summary>
    public static readonly TimeSpan RegistryDelay = TimeSpan.FromMilliseconds(500);

    private readonly IRegistryReader _registry;
    private readonly ITimer _later;
    private int _waiting;

    public PlanChanges(IRegistryReader registry, TimeProvider time)
    {
        _registry = registry;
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
        if (Interlocked.Exchange(ref _waiting, 1) == 0)
        {
            _later.Change(RegistryDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void Later()
    {
        // Before it is told: a change from here on is told again.
        Interlocked.Exchange(ref _waiting, 0);
        Changed?.Invoke();
    }
}
