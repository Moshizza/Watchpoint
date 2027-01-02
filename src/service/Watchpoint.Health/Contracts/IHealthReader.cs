namespace Watchpoint.Health.Contracts;

/// <summary>Reads how the site is now (spec HLT §9), for other modules.</summary>
public interface IHealthReader
{
    /// <summary>Gets the present picture of all nodes.</summary>
    /// <returns>The snapshot.</returns>
    HealthSnapshot Snapshot();
}
