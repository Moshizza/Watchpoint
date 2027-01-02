using Watchpoint.Integrations.Contracts;

namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>Counts enabled, paired remote hosts (IHO) for the <c>remoteHosts</c> quota (spec LIC §6).</summary>
internal interface IRemoteHostsSource
{
    /// <summary>Counts enabled remote hosts.</summary>
    /// <returns>The count, or <see langword="null"/> while this node does not know it.</returns>
    int? CountEnabled();
}

/// <summary>The remote hosts of the host registry, which is the same on every node.</summary>
internal sealed class RegisteredRemoteHosts(Func<IHostRegistryStartup?> startup, Func<IHostRegistry?> registry) : IRemoteHostsSource
{
    /// <inheritdoc />
    public int? CountEnabled() => startup() is { Loaded: true } ? registry()?.All.Count(h => h is { Kind: HostKind.Remote, Enabled: true }) : null;
}
