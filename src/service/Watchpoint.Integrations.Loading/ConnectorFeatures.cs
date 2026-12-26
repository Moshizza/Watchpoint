using System.Collections.Frozen;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Sdk;

namespace Watchpoint.Integrations.Loading;

/// <summary>
/// The optional features a connector implements (INT §6), by interface name: what an integration host reports for a
/// connector that runs out of process (IHO §4), so that the node calls only what exists.
/// </summary>
public static class ConnectorFeatures
{
    /// <summary>The connector derives from the SDK's <see cref="ConnectorBase"/> (it refreshes and catches up by itself).</summary>
    public const string ConnectorBaseMarker = "ConnectorBase";

    /// <summary>Every feature name, in a stable order.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        nameof(ICommandExecutor), nameof(IBatchCommandExecutor), nameof(IStateRefresh), nameof(IEventCatchUp), nameof(IDiagnostics),
        nameof(IDiscovery), nameof(ILookup), nameof(ITimeSync), nameof(IServerLocator), nameof(IVideoProvider), ConnectorBaseMarker,
    ];

    /// <summary>The features of a connector instance.</summary>
    /// <param name="connector">The connector.</param>
    /// <returns>The feature names.</returns>
    public static FrozenSet<string> Of(IConnector connector)
    {
        ArgumentNullException.ThrowIfNull(connector);
        List<string> features = [];
        Add<ICommandExecutor>();
        Add<IBatchCommandExecutor>();
        Add<IStateRefresh>();
        Add<IEventCatchUp>();
        Add<IDiagnostics>();
        Add<IDiscovery>();
        Add<ILookup>();
        Add<ITimeSync>();
        Add<IServerLocator>();
        Add<IVideoProvider>();
        if (connector is ConnectorBase)
        {
            features.Add(ConnectorBaseMarker);
        }

        return features.ToFrozenSet(StringComparer.Ordinal);

        void Add<T>()
        {
            if (connector is T)
            {
                features.Add(typeof(T).Name);
            }
        }
    }

    /// <summary>
    /// Whether a connector has a feature: for a connector that reports its features (<see cref="IReportedFeatures"/>, an
    /// out-of-process proxy), the reported set decides; otherwise the interfaces it implements.
    /// </summary>
    /// <typeparam name="T">The feature interface.</typeparam>
    /// <param name="connector">The connector, or <see langword="null"/>.</param>
    /// <param name="feature">The connector as the feature.</param>
    /// <returns>Whether the connector has the feature.</returns>
    public static bool Has<T>(IConnector? connector, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? feature)
        where T : class
    {
        feature = connector as T;
        return feature is not null && (connector is not IReportedFeatures reported || reported.Features.Contains(typeof(T).Name));
    }

    /// <summary>Whether a connector has a feature (see the overload with the feature as output).</summary>
    /// <typeparam name="T">The feature interface.</typeparam>
    /// <param name="connector">The connector, or <see langword="null"/>.</param>
    /// <returns>Whether the connector has the feature.</returns>
    public static bool Has<T>(IConnector? connector)
        where T : class => Has<T>(connector, out _);

    /// <summary>Whether the connector derives from the SDK's <see cref="ConnectorBase"/>, or reports that it does.</summary>
    /// <param name="connector">The connector, or <see langword="null"/>.</param>
    /// <returns>Whether it does.</returns>
    public static bool IsConnectorBase(IConnector? connector) =>
        connector is ConnectorBase || (connector is IReportedFeatures reported && reported.Features.Contains(ConnectorBaseMarker));
}

/// <summary>A connector that stands for one running elsewhere and reports the features of that one (IHO §4).</summary>
public interface IReportedFeatures
{
    /// <summary>Gets the features of the real connector (<see cref="ConnectorFeatures.All"/> names).</summary>
    IReadOnlySet<string> Features { get; }
}
