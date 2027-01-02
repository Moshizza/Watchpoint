using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Enforcement;

namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>Reports which feature/option keys (<c>int.*</c>/<c>opt.*</c>) are currently in use (spec LIC §6).</summary>
internal interface IFeatureUsageSource
{
    /// <summary>Looks at what is in use now.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What is known of it.</returns>
    Task<FeaturesInUse> LookAsync(CancellationToken ct);
}

/// <summary>What is known of the features in use.</summary>
/// <param name="Keys">The keys.</param>
/// <param name="Known">Whether these are all.</param>
/// <param name="ScriptsRun">Whether scripts run on this node; <see langword="null"/> when it cannot say.</param>
internal sealed record FeaturesInUse(IReadOnlySet<string> Keys, bool Known = true, bool? ScriptsRun = null);

/// <summary>The packages of the connections that are switched on, and the options that the modules say are used.</summary>
internal sealed class FeatureUsage(Func<IConnectionsLifecycle?> lifecycle, Func<IConnectionManager?> connections, Func<IPackageCatalog?> packages, Func<IEnumerable<IOptionUsage>> options,
    ILogger<FeatureUsage> logger) : IFeatureUsageSource
{
    /// <inheritdoc />
    public async Task<FeaturesInUse> LookAsync(CancellationToken ct)
    {
        var (keys, known) = lifecycle() is { Loaded: true } ? OfConnections(connections(), packages(), c => c.Enabled) : ([], false);
        bool? scripts = null;
        foreach (var option in options())
        {
            OptionUse? use = null;
            try
            {
                use = await option.LookAsync(ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // What another module cannot say is not known; it must not stop the evaluation of the licence.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                LicensingLog.OptionNotLookedAt(logger, option.OptionKey, ex);
            }

            known &= use is not null;
            if (use is { InUse: true })
            {
                keys.Add(option.OptionKey);
            }

            if (option.OptionKey == Scripting)
            {
                scripts = use?.Running;
            }
        }

        return new FeaturesInUse(keys, known, scripts);
    }

    /// <summary>The option of scripts.</summary>
    public const string Scripting = "opt.scripting";

    /// <summary>The features that the packages of connections need (the same rule as at the admission of a new one), and whether every package is known here.</summary>
    public static (HashSet<string> Keys, bool Known) OfConnections(IConnectionManager? connections, IPackageCatalog? packages, Func<Connection, bool> counts)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (connections is null || packages is null)
        {
            return (used, false);
        }

        var known = true;
        foreach (var connection in connections.List().Where(counts))
        {
            if (!packages.Get(connection.PackageId, connection.PackageVersion).TryGetValue(out var package, out _))
            {
                known = false;
            }
            else if (ConnectionGuard.Feature(package) is { } feature)
            {
                used.Add(feature);
            }
        }

        return (used, known);
    }
}
