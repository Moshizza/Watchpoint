using Watchpoint.Integrations.Hosting.Contracts;

namespace Watchpoint.Integrations.Tests.Support;

/// <summary>The isolated hosts of a node, as a host registry sees them: set by the test; records restarts and enable changes.</summary>
internal sealed class FakeHostDirectory : IIsolatedHostDirectory
{
    private readonly Dictionary<Guid, IsolatedHostSnapshot> _hosts = [];

    public Dictionary<Guid, bool> Enabled { get; } = [];

    public List<Guid> Restarts { get; } = [];

    public IReadOnlyList<IsolatedHostSnapshot> Hosts
    {
        get
        {
            lock (_hosts)
            {
                return [.. _hosts.Values];
            }
        }
    }

    public void Put(IsolatedHostSnapshot snapshot)
    {
        lock (_hosts)
        {
            _hosts[snapshot.Id] = snapshot;
        }
    }

    public IsolatedHostSnapshot? Find(Guid id)
    {
        lock (_hosts)
        {
            return _hosts.GetValueOrDefault(id);
        }
    }

    public bool Restart(Guid id)
    {
        Restarts.Add(id);
        return true;
    }

    public void SetEnabled(Guid id, bool enabled)
    {
        Enabled[id] = enabled;
        lock (_hosts)
        {
            if (_hosts.TryGetValue(id, out var host))
            {
                _hosts[id] = host with { Enabled = enabled, State = enabled ? host.State : HostState.Stopped };
            }
        }
    }
}
