using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Integrations.Internal.Context;

/// <summary>The services of one connector instance; disposed by the runtime when the instance stops.</summary>
internal sealed class InstanceServices
{
    public required ConnectorContext Context { get; init; }

    public required ObservationSink Sink { get; init; }

    public required DeviceMap Map { get; init; }

    public required ConnectorScheduler Scheduler { get; init; }

    public required RequestGate Gate { get; init; }

    public required InboundEndpoints Inbound { get; init; }

    public required ConnectorHttp Http { get; init; }

    /// <summary>Gets what says that the instance is over; ended before the services are released.</summary>
    public required InstanceEnd End { get; init; }

    /// <summary>Releases everything but the connector: loops, inbound registrations, then the sink (drained within <paramref name="drain"/>).</summary>
    public async Task ReleaseAsync(TimeSpan drain)
    {
        Scheduler.Dispose();
        await Inbound.DisposeAsync().ConfigureAwait(false);
        await Sink.CloseAsync(drain).ConfigureAwait(false);
        Gate.Dispose();
    }
}

/// <summary>Assembles the connector context of an instance (spec IRT §8) from the node's services.</summary>
internal sealed class ConnectorContextFactory(IObservationIngest ingest, IRegistryReader registry, ISecretVault vault, InboundRouter router,
    UdpDispatcher udp, ConnectorMeter meter, ConnectionsOptions options, TimeProvider time, ILoggerFactory loggers, IWorkOwnership? ownership = null, IEventLogReader? log = null)
{
    public const string AllowInsecureHttpSetting = "allowInsecureHttp";
    public const string InboundTcpSetting = "inboundTcp";
    public const string MaxConcurrencySetting = "maxConcurrency";
    public const int DefaultMaxConcurrency = 4;

    public TimeProvider Time => time;

    /// <summary>The settings document with the schema's defaults applied (spec IRT §8).</summary>
    public static JsonElement EffectiveSettings(ConnectionSettingsSchema schema, JsonElement settings) =>
        new ParameterSchema(schema.Settings).ApplyDefaults(settings);

    public InstanceServices Create(Connection connection, ConnectionSettingsSchema schema, HostedConnector hosted, IConnectionStore store,
        ConnectionCounterSource counters, Action<Integration.Abstractions.Context.ConnectionStatus, ConnectorMessage?> health, Action<InventorySnapshot> inventory,
        CancellationToken stopping, IReadOnlyDictionary<string, string>? plainSecrets = null, bool loadDevices = true,
        ProtocolTrace? trace = null)
    {
        var id = connection.Id;
        var package = connection.PackageId.Value;
        var logger = loggers.CreateLogger("Watchpoint.Integrations.Connections");
        var settings = EffectiveSettings(schema, connection.Settings);
        var redaction = new SecretRedaction([.. schema.Secrets.Select(s => s.Id)]);
        var secrets = new SecretAccessor(id, connection.Secrets, vault, redaction, logger, plainSecrets);
        var map = new DeviceMap(logger, id.Value);
        if (loadDevices)
        {
            map.Update(DeviceMapSnapshot.Load(registry, id));
        }

        var end = new InstanceEnd(id.Value, () => counters.AddRejected(1), logger);
        var events = log is null ? ingest : new RecordedEvents(id, ingest, log, time, logger);
        var sink = new ObservationSink(id, events, map, counters, inventory, options.SinkBuffer, options.UnknownDeviceHold, time, logger, end, ownership?.IsClustered == true);
        var allowHttp = Flag(settings, AllowInsecureHttpSetting);
        if (allowHttp)
        {
            IntegrationLog.InsecureHttpAllowed(logger, id.Value);
        }

        var http = new ConnectorHttp(allowHttp);
        var maxConcurrency = ResolveMaxConcurrency(settings, hosted.Limits?.MaxConcurrency);
        var gate = new RequestGate(maxConcurrency);
        var scheduler = new ConnectorScheduler(sink, time);
        var inbound = new InboundEndpoints(id, router, secrets, schema.Secrets.Select(s => s.Id).ToHashSet(StringComparer.Ordinal),
            hosted.Permissions.Contains(InboundEndpoints.InboundTcpPermission), Flag(settings, InboundTcpSetting), logger, udp,
            hosted.Permissions.Contains(InboundEndpoints.InboundUdpPermission), time,
            count => meter.SetGauge(id.Value.ToString("D"), package, "inbound_tcp_refused", count));
        var logging = new ConnectorLoggerFactory(loggers, id.Value, package, redaction, trace ?? new ProtocolTrace(time));
        var context = new ConnectorContext(
            new ConnectionInfo(id.Value, connection.Name.Default, package, connection.PackageVersion.ToString(), connection.ServerType, options.Culture),
            settings, secrets, sink, map, new InstanceStore(store, end), scheduler, gate, new ConnectionHealthReporter((status, reason) =>
            {
                // At once, not with the runtime's next message: the first states come right after it.
                sink.OnConnection(status);
                health(status, reason);
            }), http, inbound,
            new ConnectorMetrics(meter, id.Value.ToString("D"), package), logging, time, stopping);
        return new InstanceServices { Context = context, Sink = sink, Map = map, Scheduler = scheduler, Gate = gate, Inbound = inbound, Http = http, End = end };
    }

    /// <summary>The gate size: the connection's <c>maxConcurrency</c> setting, else the manifest's <c>limits.maxConcurrency</c>, else 4 (spec IRT §8).</summary>
    /// <param name="settings">The effective settings.</param>
    /// <param name="manifestLimit">The manifest limit, if any.</param>
    /// <returns>The maximum number of concurrent requests.</returns>
    internal static int ResolveMaxConcurrency(JsonElement settings, int? manifestLimit) =>
        settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty(MaxConcurrencySetting, out var max) && max.ValueKind == JsonValueKind.Number && max.TryGetInt32(out var value) && value > 0
            ? value
            : manifestLimit is > 0 ? manifestLimit.Value : DefaultMaxConcurrency;

    private static bool Flag(JsonElement settings, string name) =>
        settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.True;
}
