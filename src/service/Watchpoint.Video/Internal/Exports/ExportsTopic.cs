using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Storage;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video.Internal.Exports;

/// <summary>The <c>videoExports</c> topic (spec VID §10): the last exports of the subscriber and those they may decide about, and every change of one of them. Per-node sequence: no resume.</summary>
internal sealed class ExportsTopic : ILiveTopic
{
    private const int Shown = 50;

    private readonly ExportStore _store;
    private readonly ExportService _service;
    private readonly LiveFeed<Guid> _feed;

    public ExportsTopic(ExportStore store, ExportService service, ExportChanges changes, ILogger<ExportsTopic>? logger = null)
    {
        _store = store;
        _service = service;
        _feed = new LiveFeed<Guid>(Name, logger);

        // For the life of the node.
        changes.Changed += _feed.Publish;
    }

    public string Name => "videoExports";

    public PermissionCode? Permission => VideoRights.Export;

    public bool Coalescable => true;

    public int? MaxPerConnection => 2;

    public IReadOnlyList<Type> ItemTypes => [typeof(ExportLiveItem)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success<ILiveSubscription>(new Subscription(this, new VideoRequester(user.UserId, user.SessionId, user.ClientKind, string.Empty), sink)));

    private static ExportLiveItem ItemOf(ExportRecord export) => new(export.Id, JsonNamingPolicy.CamelCase.ConvertName(export.State.ToString()), export.Progress, export.File, export.Error);

    private sealed class Subscription(ExportsTopic topic, VideoRequester user, ILiveSink sink) : LiveSubscription<Guid>(topic._feed, sink)
    {
        /// <summary>Those of others that were sent, because the subscriber could decide: they are told how each of them goes on.</summary>
        private readonly HashSet<Guid> _ofOthers = [];

        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override async ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            var own = (await topic._store.ListAsync(user.User, new PageRequest(Shown), ct).ConfigureAwait(false)).Value.Items;
            var waiting = await topic._service.ListApprovalsAsync(user, ct).ConfigureAwait(false);
            _ofOthers.Clear();
            _ofOthers.UnionWith(waiting.Select(e => e.Id));
            return [.. own.Concat(waiting).Select(ItemOf)];
        }

        protected override async ValueTask DeliverAsync(long sequence, Guid change, CancellationToken ct)
        {
            if (await topic._store.FindAsync(change, ct).ConfigureAwait(false) is not { } export)
            {
                return;
            }

            if (export.Requester != user.User.Value && topic._service.MayDecide(export, user))
            {
                _ofOthers.Add(change);
            }

            if (export.Requester == user.User.Value || _ofOthers.Contains(change))
            {
                Sink.Delta(sequence, ItemOf(export), change.ToString("N"));
            }
        }
    }
}
