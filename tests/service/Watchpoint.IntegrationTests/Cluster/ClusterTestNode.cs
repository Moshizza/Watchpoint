using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Watchpoint.Cluster;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Log;
using Watchpoint.Pipeline.Internal.Nats;
using Watchpoint.Testing.Logging;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>
/// A Watchpoint node of a test cluster: the pipeline and cluster modules on one server of a <see cref="NatsTestCluster"/>,
/// with fast timings (renewal and heartbeat 500 ms, settle 2 s, takeover grace 3 s). Streams and buckets are R3.
/// </summary>
internal sealed class ClusterTestNode : IAsyncDisposable
{
    private ClusterTestNode(ServiceProvider services, LogCollector logs, NodeId id)
    {
        Services = services;
        Logs = logs;
        Id = id;
    }

    public ServiceProvider Services { get; }

    public LogCollector Logs { get; }

    public NodeId Id { get; }

    public IClusterMembership Membership => Services.GetRequiredService<IClusterMembership>();

    public IWorkOwnership Ownership => Services.GetRequiredService<IWorkOwnership>();

    public IClusterLifecycle Lifecycle => Services.GetRequiredService<IClusterLifecycle>();

    public IReadOnlySet<int> OwnedPartitions =>
        Enumerable.Range(0, Partitioning.PartitionCount).Where(Ownership.OwnsPartition).ToHashSet();

    /// <summary>Settings of a test cluster: the bucket prefix keeps tests apart on a shared server.</summary>
    public static Dictionary<string, string?> Settings(string bucketPrefix) => new()
    {
        ["Cluster:Enabled"] = "true",
        ["Cluster:BucketPrefix"] = bucketPrefix,
        ["Cluster:RenewInterval"] = "00:00:00.500",
        ["Cluster:HeartbeatInterval"] = "00:00:00.500",
        ["Cluster:UnreachableAfter"] = "00:00:03",
        ["Cluster:SettleDelay"] = "00:00:02",
        ["Cluster:TakeoverGrace"] = "00:00:03",

        // Work moves only in the tests that are about it.
        ["Cluster:Rebalance:Enabled"] = "false",
    };

    /// <summary>Builds a node on <paramref name="natsUrl"/> and starts the cluster loops.</summary>
    public static async Task<ClusterTestNode> StartAsync(
        string natsUrl, IReadOnlyDictionary<string, string?> settings, PipelineOptions pipeline, CancellationToken ct, bool provisionStreams = false,
        Action<IServiceCollection>? configure = null, Func<ILogBroker, ILogBroker>? broker = null)
    {
        var logs = new LogCollector();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));
        services.AddSingleton(new EventLogEndpoint(natsUrl, null));
        configure?.Invoke(services);
        services.AddPipeline(pipeline);
        if (broker is not null)
        {
            services.AddSingleton(sp => broker(sp.GetRequiredService<NatsLogBroker>()));
        }

        var id = NodeId.New();
        var node = new ClusterNodeOptions(id, "node-" + id.Value.ToString("N")[..6], Enum.GetValues<NodeRole>().ToHashSet(), "1.0.0", [], Guid.Parse("01937b5e-8c00-7000-8000-0000000000aa"));
        services.AddWatchpointCluster(configuration, node);
        var provider = services.BuildServiceProvider();
        var started = new ClusterTestNode(provider, logs, id);
        try
        {
            if (provisionStreams)
            {
                await provider.GetRequiredService<IEventLogSetup>().EnsureStreamsAsync(ct);
            }

            await started.Lifecycle.StartAsync(ct);
            return started;
        }
        catch
        {
            await started.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Lifecycle.StopAsync(stop.Token);
        await Services.DisposeAsync();
        Logs.Dispose();
    }
}
