using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Live.Topics;

/// <summary>
/// The <c>popups</c> topic (spec API §8.5): what comes up on the screen of the subscriber without being asked for. No permission of its own: each source looks at the rights of
/// the person before every message. Per-node sequence: no resume. What changes is told at once, then at most every <see cref="Pace"/>: a storm of alarms becomes a few messages.
/// </summary>
internal sealed class PopupsTopic : ILiveTopic, IDisposable
{
    /// <summary>The shortest time between two messages.</summary>
    public static readonly TimeSpan Pace = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly Lock _gate = new();

    /// <summary>What changed since the last message; an entry without ids: any may have.</summary>
    private Dictionary<string, HashSet<Guid>?> _changes = new(StringComparer.Ordinal);
    private DateTimeOffset _next;
    private bool _waiting;

    private readonly Dictionary<string, ILivePopupSource> _sources;
    private readonly LiveFeed<IReadOnlyDictionary<string, HashSet<Guid>?>> _feed;

    public PopupsTopic(IEnumerable<ILivePopupSource> sources, ILogger<PopupsTopic>? logger = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _timer = _time.CreateTimer(_ => Tell(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _sources = sources.ToDictionary(s => s.Kind, StringComparer.Ordinal);
        _feed = new LiveFeed<IReadOnlyDictionary<string, HashSet<Guid>?>>(Name, logger);
        foreach (var source in _sources.Values)
        {
            // For the life of the node.
            source.Changed += id => OnChanged(source.Kind, id);
        }
    }

    public string Name => "popups";

    public PermissionCode? Permission => null;

    public bool OperationRead => true;

    public bool Coalescable => false;

    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(PopupLiveItem)];

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success<ILiveSubscription>(new Subscription(this, user, sink)));

    public void Dispose() => _timer.Dispose();

    private void OnChanged(string kind, Guid? id)
    {
        lock (_gate)
        {
            if (id is not { } one)
            {
                _changes[kind] = null;
            }
            else if (!_changes.TryGetValue(kind, out var ids))
            {
                _changes[kind] = [one];
            }
            else
            {
                ids?.Add(one);
            }

            if (_waiting)
            {
                return;
            }

            var wait = _next - _time.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                _waiting = true;
                _timer.Change(wait < Pace ? wait : Pace, Timeout.InfiniteTimeSpan);
                return;
            }
        }

        Tell();
    }

    private void Tell()
    {
        lock (_gate)
        {
            _waiting = false;
            if (_changes.Count == 0)
            {
                return;
            }

            _next = _time.GetUtcNow() + Pace;
            _feed.Publish(_changes);
            _changes = new(StringComparer.Ordinal);
        }
    }

    private sealed class Subscription(PopupsTopic topic, ICurrentUser user, ILiveSink sink) : LiveSubscription<IReadOnlyDictionary<string, HashSet<Guid>?>>(topic._feed, sink)
    {
        /// <summary>What the subscriber was told.</summary>
        private readonly Dictionary<(string Kind, Guid Id), LivePopup> _told = [];

        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            _told.Clear();
            List<object> items = [];
            foreach (var source in topic._sources.Values)
            {
                foreach (var popup in source.OpenFor(user))
                {
                    _told[(source.Kind, popup.Id)] = popup;
                    items.Add(Item(source.Kind, popup));
                }
            }

            return ValueTask.FromResult<IReadOnlyList<object>>(items);
        }

        protected override ValueTask DeliverAsync(long sequence, IReadOnlyDictionary<string, HashSet<Guid>?> change, CancellationToken ct)
        {
            List<object> items = [];
            foreach (var (kind, ids) in change)
            {
                var source = topic._sources[kind];
                var open = (ids is null ? source.OpenFor(user) : ids.SelectMany(id => source.OpenFor(user, id))).ToDictionary(p => p.Id);
                foreach (var id in ids ?? [.. _told.Keys.Where(k => k.Kind == kind).Select(k => k.Id)])
                {
                    if (!open.ContainsKey(id) && _told.Remove((kind, id), out var gone))
                    {
                        items.Add(Item(kind, gone) with { Removed = true });
                    }
                }

                foreach (var popup in open.Values.Where(p => !_told.TryGetValue((kind, p.Id), out var told) || told != p))
                {
                    _told[(kind, popup.Id)] = popup;
                    items.Add(Item(kind, popup));
                }
            }

            if (items.Count > 0)
            {
                Sink.Delta(sequence, new LiveDeltaBatch(items), null);
            }

            return ValueTask.CompletedTask;
        }

        private static PopupLiveItem Item(string kind, LivePopup popup) => new(kind, popup.Id, popup.Occasion, Restored: popup.Restored);
    }
}
