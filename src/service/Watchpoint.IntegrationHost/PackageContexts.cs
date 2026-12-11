using Watchpoint.Integrations.Loading;

namespace Watchpoint.IntegrationHost;

/// <summary>The load contexts of the packages the host runs: one per package version, unloaded when its last instance is disposed.</summary>
internal sealed class PackageContexts
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (PackageLoadContext Context, int Leases, string Folder)> _contexts = new(StringComparer.Ordinal);

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _contexts.Count;
            }
        }
    }

    /// <summary>The package folders loaded now (a remote host's cache never removes them).</summary>
    public IReadOnlySet<string> Folders()
    {
        lock (_lock)
        {
            return _contexts.Values.Select(c => c.Folder).ToHashSet(StringComparer.Ordinal);
        }
    }

    public Lease Acquire(string key, string packageDir, string mainAssembly)
    {
        lock (_lock)
        {
            var (context, leases, folder) = _contexts.TryGetValue(key, out var slot) ? slot : (new PackageLoadContext(key, packageDir, mainAssembly), 0, Path.GetFullPath(packageDir));
            _contexts[key] = (context, leases + 1, folder);
            return new Lease(this, key, context);
        }
    }

    private void Release(string key)
    {
        PackageLoadContext? unload = null;
        lock (_lock)
        {
            if (_contexts.TryGetValue(key, out var slot))
            {
                if (slot.Leases <= 1)
                {
                    _contexts.Remove(key);
                    unload = slot.Context;
                }
                else
                {
                    _contexts[key] = slot with { Leases = slot.Leases - 1 };
                }
            }
        }

        unload?.Unload();
    }

    /// <summary>A use of a package's load context.</summary>
    internal sealed class Lease(PackageContexts owner, string key, PackageLoadContext context) : IDisposable
    {
        private int _released;

        public PackageLoadContext Context { get; } = context;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(key);
            }
        }
    }
}
