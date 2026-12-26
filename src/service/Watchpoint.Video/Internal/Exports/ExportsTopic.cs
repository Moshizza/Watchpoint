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

/// <summary>The <c>videoExports</c> topic (spec VID §10): the last exports of the subscriber, and every change of one of theirs. Per-node sequence: no resume.</summary>
internal sealed class ExportsTopic : ILiveTopic
{
    private const int Shown = 50;

    private readonly ExportStore _store;
    private readonly LiveFeed<Guid> _feed;

    public ExportsTopic(ExportStore store, ExportChanges changes, ILogger<ExportsTopic>? logger = null)
    {
        _store = store;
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
        ValueTask.FromResult(Result.Success<ILiveSubscription>(new Subscription(this, user.UserId, sink)));

    private static ExportLiveItem ItemOf(ExportRecord export) => new(export.Id, JsonNamingPolicy.CamelCase.ConvertName(export.State.ToString()), export.Progress, export.File, export.Error);

    private sealed class Subscription(ExportsTopic topic, UserId user, ILiveSink sink) : LiveSubscription<Guid>(topic._feed, sink)
    {
        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override async ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct) =>
            (await topic._store.ListAsync(user, new PageRequest(Shown), ct).ConfigureAwait(false)).TryGetValue(out var page, out _) ? [.. page.Items.Select(ItemOf)] : [];

        protected override async ValueTask DeliverAsync(long sequence, Guid change, CancellationToken ct)
        {
            if (await topic._store.FindAsync(change, ct).ConfigureAwait(false) is { } export && export.Requester == user.Value)
            {
                Sink.Delta(sequence, ItemOf(export), change.ToString("N"));
            }
        }
    }
}
