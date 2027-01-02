namespace Watchpoint.Scripting.Contracts;

/// <summary>Whether the site uses scripts (LIC §6).</summary>
public interface IPublishedScripts
{
    /// <summary>Gets whether scripts run on this node, or <see langword="null"/> when it is not the one that runs them (SCR §6).</summary>
    bool? RunHere { get; }

    /// <summary>Looks whether a published script is switched on.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether.</returns>
    Task<bool> AnyEnabledAsync(CancellationToken ct);
}
