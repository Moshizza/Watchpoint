using System.Text.Json;
using MessagePack;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Live;

/// <summary>Item of the <c>hosts</c> topic (IHO §7): the live state and resources of one integration host (snapshot and delta).</summary>
/// <param name="Id">The host.</param>
/// <param name="State">Its state (<c>ready</c>, <c>backoff</c>…, camel case).</param>
/// <param name="Enabled">Whether it may run.</param>
/// <param name="Connections">How many connections run in it.</param>
/// <param name="CpuPercent">CPU use (percent of one core), while it runs.</param>
/// <param name="WorkingSetBytes">Working set, while it runs.</param>
/// <param name="MemoryLimitMb">Its memory limit, while it runs.</param>
/// <param name="Restarts">Restarts after failures since the node started.</param>
/// <param name="LastSeen">When it last sent its status.</param>
[MessagePackObject]
public sealed record HostStatusItem(
    [property: Key(0)] Guid Id,
    [property: Key(1)] string State,
    [property: Key(2)] bool Enabled,
    [property: Key(3)] int Connections,
    [property: Key(4)] double? CpuPercent,
    [property: Key(5)] long? WorkingSetBytes,
    [property: Key(6)] int? MemoryLimitMb,
    [property: Key(7)] int Restarts,
    [property: Key(8)] DateTimeOffset? LastSeen) : ILiveDeltaItem
{
    /// <inheritdoc />
    public object Merge(object later) => later;

    /// <summary>The item of a host.</summary>
    /// <param name="host">The host.</param>
    /// <returns>The item.</returns>
    public static HostStatusItem Of(HostInfo host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return new(host.Id.Value, JsonNamingPolicy.CamelCase.ConvertName(host.State.ToString()), host.Enabled, host.Connections.Count, host.Resources?.CpuPercent,
            host.Resources?.WorkingSetBytes, host.Resources?.MemoryLimitMb, host.Restarts, host.LastSeen);
    }
}

/// <summary>
/// The <c>hosts</c> topic (IHO §7): filter <c>{}</c> (every host) or <c>{ "ids": [...] }</c>; needs the integration view permission;
/// a delta per change (state, resources every 10 s, settings). Per-node sequence: no resume, always a snapshot.
/// </summary>
internal sealed class HostsTopic : ILiveTopic
{
    private readonly IHostRegistry _registry;
    private readonly LiveFeed<HostId> _changes;

    public HostsTopic(IHostRegistry registry, ILogger<HostsTopic>? logger = null)
    {
        _registry = registry;
        _changes = new LiveFeed<HostId>(Name, logger);

        // For the life of the node.
        registry.Changed += host => _changes.Publish(host.Id);
    }

    public string Name => "hosts";

    public PermissionCode? Permission => PermissionCode.FromTrusted(ConnectionEndpoints.ViewPermission);

    public bool Coalescable => true;

    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(HostStatusItem)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        var ids = ParseIds(filter, out var error);
        return ValueTask.FromResult(error is null
            ? Result.Success<ILiveSubscription>(new Subscription(this, ids, sink))
            : (Result<ILiveSubscription>)error);
    }

    private static HashSet<Guid>? ParseIds(JsonElement filter, out Error? error)
    {
        error = null;
        if (filter.ValueKind != JsonValueKind.Object || !filter.TryGetProperty("ids", out var array))
        {
            return null;
        }

        var ids = new HashSet<Guid>();
        if (array.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String || !Guid.TryParse(element.GetString(), out var id))
                {
                    break;
                }

                ids.Add(id);
            }

            if (ids.Count == array.GetArrayLength())
            {
                return ids;
            }
        }

        error = ApiErrors.LiveFilterInvalid([FieldError.Create("/ids", CommonErrorCodes.ValueInvalidFormat, ("expected", "array of uuid"))]);
        return null;
    }

    /// <summary>
    /// A change names the host, and its state is read when the delta is sent: the registry reads a host before it announces the
    /// change, from several threads, so the last announcement may hold an older state than the host.
    /// </summary>
    private sealed class Subscription(HostsTopic topic, HashSet<Guid>? initial, ILiveSink sink) : LiveSubscription<HostId>(topic._changes, sink)
    {
        private HashSet<Guid>? _ids = initial;

        public override async ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var ids = ParseIds(filter, out var error);
            if (error is not null)
            {
                return error;
            }

            await RestartAsync("filterInvalidated", () => _ids = ids, ct).ConfigureAwait(false);
            return Result.Success();
        }

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<object>>([.. topic._registry.All.Where(h => Selects(h.Id.Value)).Select(h => (object)HostStatusItem.Of(h))]);

        protected override ValueTask DeliverAsync(long sequence, HostId change, CancellationToken ct)
        {
            if (Selects(change.Value) && topic._registry.Get(change).TryGetValue(out var host, out _))
            {
                Sink.Delta(sequence, HostStatusItem.Of(host), change.Value.ToString("N"));
            }

            return ValueTask.CompletedTask;
        }

        private bool Selects(Guid id) => _ids is null || _ids.Contains(id);
    }
}
