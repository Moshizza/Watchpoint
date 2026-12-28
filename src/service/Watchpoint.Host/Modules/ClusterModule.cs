using System.Reflection;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Cluster;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>
/// Cluster module (spec CLU §3, HST §5.2): with <c>Cluster:Enabled</c>, membership, leases and the ownership of partitions,
/// connections and singletons. Started in <c>Infrastructure</c> (order 30, after the event log streams), stopped at
/// shutdown before the event log server, after the workers drained, so that the leases are handed over at once. Without it the node owns everything.
/// </summary>
public sealed class ClusterModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Cluster";

    /// <inheritdoc />
    /// <exception cref="InvalidSettingsException">A <c>Cluster</c> setting is out of range (exit code 78).</exception>
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        var node = context.Node;
        var roles = node.Node.Roles.Select(r => Enum.TryParse<NodeRole>(r, ignoreCase: true, out var role) ? role : (NodeRole?)null)
            .OfType<NodeRole>().ToHashSet();
        var endpoints = node.Http.Urls.Append(node.Nats.Url)
            .Select(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) ? uri : null).OfType<Uri>().ToList();
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";
        var options = new ClusterNodeOptions(NodeId.From(node.Node.Id), node.Node.Name, roles, version, endpoints, node.Site.Id);
        try
        {
            services.AddWatchpointCluster(context.Configuration, options, SiteMismatch(node.Site.Id));
            if (!ClusterSettings.Bind(context.Configuration).Enabled)
            {
                return;
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidSettingsException(Name, ex.Message);
        }

        services.AddSingleton(JoinSettings(context.Configuration, node));
        services.AddSingleton<IPlacementSource, PlacementSource>();
        services.AddSingleton<IClusterPeers, Nats.NatsPeers>();
        services.AddSingleton<Nats.EventLogCopiesService>();
        services.AddSingleton<Watchpoint.Pipeline.Contracts.IEventLogServers>(sp => sp.GetRequiredService<Nats.EventLogCopiesService>());
        services.AddHostedService(sp => sp.GetRequiredService<Nats.EventLogCopiesService>());
        services.AddHostedService<ClusterAlert>();
        services.AddStartupTask<ClusterStartupTask>();
        services.AddShutdownTask<ClusterShutdownTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapClusterEndpoints();

    /// <summary>
    /// What a node that joins takes over (CLU §4): the database settings without the passwords, which go with the secrets, and the event log servers of
    /// this cluster. A database on <c>localhost</c> is another one on another machine.
    /// </summary>
    internal static ClusterJoinSettings JoinSettings(IConfiguration configuration, NodeSettings node)
    {
        var settings = configuration.GetSection("Database").AsEnumerable()
            .Where(s => !string.IsNullOrEmpty(s.Value) && !s.Key.EndsWith(":PasswordDev", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(s => s.Key, s => s.Value!, StringComparer.OrdinalIgnoreCase);
        const string Bootstrap = "bootstrap:";
        var secrets = settings.Where(s => s.Key.EndsWith(":PasswordRef", StringComparison.OrdinalIgnoreCase) && s.Value.StartsWith(Bootstrap, StringComparison.Ordinal))
            .Select(s => s.Value[Bootstrap.Length..])
            .Append("database.default")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var local = configuration.GetSection("Database:Databases").GetChildren().FirstOrDefault(d => OnThisMachine(d["Host"]))?.Key;
        var routes = new[] { $"nats-route://{System.Net.Dns.GetHostName()}:{node.Nats.ClusterPort}" }.Concat(node.Nats.Routes).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new ClusterJoinSettings(settings, secrets, routes, local);
    }

    private static bool OnThisMachine(string? hosts) =>
        (hosts ?? "localhost").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .All(h => h.StartsWith('/') || h.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (System.Net.IPAddress.TryParse(h, out var ip) && System.Net.IPAddress.IsLoopback(ip)));

    /// <summary>A node whose registry site differs from <c>Site:Id</c> does not join (REG §4 R1, CLU-U-081).</summary>
    private static Func<IServiceProvider, string?> SiteMismatch(Guid siteId) => sp =>
    {
        try
        {
            return sp.GetService<IRegistryReader>() is { } reader && reader.Site.Id.Value != siteId ? "siteId" : null;
        }
        catch (InvalidOperationException)
        {
            // The registry is not loaded yet: wait for it before joining.
            return Watchpoint.Cluster.ClusterModule.RegistryNotLoaded;
        }
    };
}

/// <summary>Tells the screens of this node when it is drained and nobody else works (CLU §10).</summary>
/// <param name="placement">What is known about the place of work.</param>
/// <param name="screens">The screens.</param>
internal sealed class ClusterAlert(IPlacementStatus placement, ILiveSystemPublisher screens) : IHostedService
{
    /// <summary>The code of the alert.</summary>
    internal const string DrainedAlone = "drainedAlone";

    private readonly Lock _gate = new();
    private bool _shown;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        placement.Changed += Show;
        Show();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        placement.Changed -= Show;
        return Task.CompletedTask;
    }

    private void Show()
    {
        lock (_gate)
        {
            if (placement.IsDrainedAlone != _shown)
            {
                _shown = !_shown;
                screens.SetClusterAlert(_shown ? DrainedAlone : null);
            }
        }
    }
}

/// <summary>Phase <c>Infrastructure</c>, order 30: opens the cluster buckets and starts the cluster loops (CLU §4–§6).</summary>
/// <param name="cluster">The cluster lifecycle.</param>
public sealed class ClusterStartupTask(IClusterLifecycle cluster) : IStartupTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Infrastructure;

    /// <inheritdoc />
    public int Order => 30;

    /// <inheritdoc />
    public string Name => "Cluster";

    /// <inheritdoc />
    public Task ExecuteAsync(CancellationToken ct) => cluster.StartAsync(ct);
}

/// <summary>At shutdown, before <c>Infrastructure</c>, where the bundled event log server stops: releases the leases and leaves the cluster (CLU §10), which needs it.</summary>
/// <param name="cluster">The cluster lifecycle.</param>
public sealed class ClusterShutdownTask(IClusterLifecycle cluster) : IShutdownTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Schema;

    /// <inheritdoc />
    public string Name => "ClusterLeave";

    /// <inheritdoc />
    public Task ExecuteAsync(CancellationToken ct) => cluster.StopAsync(ct);
}
