namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>Counts enabled, paired remote hosts (IHO) for the <c>remoteHosts</c> quota (spec LIC §6).</summary>
internal interface IRemoteHostsSource
{
    /// <summary>Counts enabled remote hosts.</summary>
    /// <returns>The count.</returns>
    int CountEnabled();
}

/// <summary>
/// Remote hosts (IHO) are not implemented yet (not a dependency of T7.01): returns 0 until that module lands.
/// </summary>
internal sealed class NotYetAvailableRemoteHostsSource : IRemoteHostsSource
{
    /// <inheritdoc />
    public int CountEnabled() => 0;
}
