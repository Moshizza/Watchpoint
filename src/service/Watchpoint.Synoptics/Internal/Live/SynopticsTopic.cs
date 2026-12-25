using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal.Reading;

namespace Watchpoint.Synoptics.Internal.Live;

/// <summary>
/// The <c>synoptics</c> topic (spec SYN §7.4): filter <c>{ "ids": [...] }</c>, or <c>{}</c> for every plan the subscriber may
/// open. An item says that a plan may be opened and at which version; a removal that it may no longer be. For a plan named in
/// the filter it also carries a stamp of what the subscriber would read now. Per-node sequence: no resume.
/// </summary>
internal sealed class SynopticsTopic : ILiveTopic
{
    public const int MaxIds = 20;

    private readonly SynopticReader _reader;
    private readonly ISights _sights;
    private readonly LiveFeed<bool> _feed;

    public SynopticsTopic(PlanChanges changes, SynopticReader reader, ISights sights, TimeProvider time, ILogger<SynopticsTopic>? logger = null)
    {
        _reader = reader;
        _sights = sights;
        _feed = new LiveFeed<bool>(Name, logger, time);

        // For the life of the node.
        changes.Changed += () => _feed.Publish(true);
    }

    public string Name => "synoptics";

    public PermissionCode? Permission => PermissionCode.FromTrusted("operate.devices.view");

    public bool FiltersByRights => true;

    public bool OperationRead => true;

    public bool Coalescable => false;

    public int? MaxPerConnection => 10;

    public IReadOnlyList<Type> ItemTypes => [typeof(SynopticLiveItem)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        return ValueTask.FromResult(IdsOf(filter).TryGetValue(out var ids, out var error)
            ? Result.Success<ILiveSubscription>(new Subscription(this, user, ids, sink))
            : Result.Failure<ILiveSubscription>(error));
    }

    private static Result<Guid[]?> IdsOf(JsonElement filter)
    {
        if (filter.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || (filter.ValueKind == JsonValueKind.Object && !filter.TryGetProperty("ids", out _)))
        {
            return Result.Success<Guid[]?>(null);
        }

        if (filter.ValueKind != JsonValueKind.Object || filter.GetProperty("ids") is not { ValueKind: JsonValueKind.Array } array)
        {
            return ApiErrors.LiveFilterInvalid([FieldError.Create("/ids", CommonErrorCodes.ValueInvalidFormat)]);
        }

        if (array.GetArrayLength() > MaxIds)
        {
            return ApiErrors.LiveFilterInvalid([FieldError.Create("/ids", CommonErrorCodes.ValueOutOfRange, ("min", 0L), ("max", (long)MaxIds))]);
        }

        List<Guid> ids = [];
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || !element.TryGetGuid(out var id))
            {
                return ApiErrors.LiveFilterInvalid([FieldError.Create($"/ids/{ids.Count}", CommonErrorCodes.ValueInvalidFormat, ("expected", "uuid"))]);
            }

            ids.Add(id);
        }

        return ids.Distinct().ToArray();
    }

    /// <summary>What the subscriber may open now: every plan, or those named, with the stamp of what they would read.</summary>
    private async Task<Dictionary<Guid, SynopticLiveItem>> OpenAsync(ICurrentUser user, Guid[]? ids, CancellationToken ct)
    {
        // Asked anew each time, the rights of an administrator too.
        var sight = _sights.Of(user.UserId, user.ClientKind);
        if (ids is null)
        {
            return (await _reader.ListAsync(sight, null, null, null, ct).ConfigureAwait(false))
                .ToDictionary(p => p.Id, p => new SynopticLiveItem(p.Id, p.Version, null, false));
        }

        Dictionary<Guid, SynopticLiveItem> open = [];
        foreach (var id in ids)
        {
            var read = await _reader.GetAsync(id, sight, ct).ConfigureAwait(false);
            if (read.TryGetValue(out var plan, out var error))
            {
                var view = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plan.Document.ToJsonString())).AsSpan(0, 16));
                open[id] = new SynopticLiveItem(id, plan.Version, view, false);
            }
            else if (error.Kind is not (ErrorKind.NotFound or ErrorKind.Forbidden))
            {
                // A read that failed says nothing about the plan: what was sent stays and it is read again (the base class).
                throw new InvalidOperationException($"A plan could not be read: {error.Code.Value}.");
            }
        }

        return open;
    }

    private sealed class Subscription(SynopticsTopic topic, ICurrentUser user, Guid[]? ids, ILiveSink sink) : LiveSubscription<bool>(topic._feed, sink)
    {
        private Guid[]? _ids = ids;

        /// <summary>What the client holds.</summary>
        private Dictionary<Guid, SynopticLiveItem> _sent = [];

        public override async ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            if (!IdsOf(filter).TryGetValue(out var next, out var error))
            {
                return error;
            }

            await RestartAsync(null, () => _ids = next, ct).ConfigureAwait(false);
            return Result.Success();
        }

        public override async ValueTask ResyncAsync(string reason, CancellationToken ct)
        {
            // Before anything is read: what a right that went showed is gone, also when the read then fails.
            Sink.Resync(reason);
            await RestartAsync(null, null, ct).ConfigureAwait(false);
        }

        protected override async ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            _sent = await topic.OpenAsync(user, _ids, ct).ConfigureAwait(false);
            return [.. _sent.Values.OrderBy(i => i.Id)];
        }

        protected override async ValueTask DeliverAsync(long sequence, bool change, CancellationToken ct)
        {
            // Changes that wait are one change: only the last of them is read for.
            if (sequence < topic._feed.LastSequence)
            {
                return;
            }

            var now = await topic.OpenAsync(user, _ids, ct).ConfigureAwait(false);
            List<object> deltas =
            [
                .. _sent.Keys.Where(id => !now.ContainsKey(id)).Order().Select(id => new SynopticLiveItem(id, 0, null, true)),
                .. now.Values.Where(item => !_sent.TryGetValue(item.Id, out var had) || had != item).OrderBy(i => i.Id),
            ];
            _sent = now;
            if (deltas.Count > 0)
            {
                Sink.Delta(sequence, new LiveDeltaBatch(deltas), null);
            }
        }
    }
}
