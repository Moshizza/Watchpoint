using System.Globalization;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;
using Watchpoint.Health.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>
/// Sends what is now (spec FED §5): locations, devices, states, health. It is no log: each session begins with all of it, and what changes follows. A device that changes faster than it is
/// sent is sent as it is then, and a limit makes it wait, not miss.
/// </summary>
internal sealed class PictureFeed(LinkSession session, ChildServices services, Func<Outgoing?> current, ILogger logger)
    : Feed(session, Way, current, services.Time, logger)
{
    /// <summary>The name of this way in a <see cref="Position"/>: the number of the batch in this session.</summary>
    public const string Way = "now";

    private const int MaxChanges = 50_000;
    private static readonly TimeSpan _tick = TimeSpan.FromSeconds(1);

    /// <summary>So often the health is looked at, and the tree when the registry or the sight of the link has changed.</summary>
    private static readonly TimeSpan _slow = TimeSpan.FromSeconds(5);

    private readonly Dictionary<Guid, Shown> _locations = [];
    private readonly Dictionary<Guid, Shown> _devices = [];
    private readonly Lock _gate = new();
    private readonly Queue<Guid> _waiting = new();
    private readonly HashSet<Guid> _isWaiting = [];
    private readonly string _incarnation = session.Number.ToString(CultureInfo.InvariantCulture);
    private volatile bool _sightChanged;
    private long _batch;
    private long _look;
    private int _untilSetEnds;
    private string? _health;
    private TimeSpan? _personalLimit;

    public override void SightChanged() => _sightChanged = true;

    /// <summary>Sends everything and then what changes.</summary>
    protected override async Task SendAsync(CancellationToken ct)
    {
        using var changes = services.Changes.Subscribe("federation", MaxChanges);
        if (!Allowed)
        {
            return;
        }

        using var ends = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reading = ReadAsync(changes, ends.Token);
        try
        {
            await SendAllAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await ends.CancelAsync().ConfigureAwait(false);
            await reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Reads the changes also while this way waits for the central: each device waits once, however often it changes.</summary>
    private async Task ReadAsync(IStateChangeListener changes, CancellationToken ct)
    {
        await foreach (var change in changes.Changes.ReadAllAsync(ct).ConfigureAwait(false))
        {
            Enqueue(change.EntityId);
            if (changes.Overflowed)
            {
                // Nobody knows which ones are missing: each has its turn, and the sets stay as they are.
                foreach (var device in Devices())
                {
                    Enqueue(device.Id.Value);
                }
            }
        }
    }

    private async Task SendAllAsync(CancellationToken ct)
    {
        (_health, _personalLimit) = (null, null);
        _sightChanged = false;
        var (revision, looked) = (services.Registry.Revision, services.Time.GetTimestamp());
        _locations.Clear();
        _devices.Clear();
        if (!await SendAsync(PersonalLimit(), ct).ConfigureAwait(false) || !await SendAsync(Tree(whole: true), ct).ConfigureAwait(false) || !await SendAsync(BeginStates(), ct).ConfigureAwait(false) || !await SendAsync(Health(), ct).ConfigureAwait(false))
        {
            return;
        }

        using var timer = new PeriodicTimer(_tick, services.Time);
        do
        {
            if (!await SendAsync(States(), ct).ConfigureAwait(false))
            {
                return;
            }

            if (services.Time.GetElapsedTime(looked) < _slow)
            {
                continue;
            }

            looked = services.Time.GetTimestamp();
            if (services.Registry.Revision != revision || _sightChanged)
            {
                (revision, _sightChanged) = (services.Registry.Revision, false);
                if (!await SendAsync(Tree(whole: false), ct).ConfigureAwait(false))
                {
                    return;
                }
            }

            if (!await SendAsync(PersonalLimit(), ct).ConfigureAwait(false) || !await SendAsync(Health(), ct).ConfigureAwait(false))
            {
                return;
            }
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Locations before devices, and parents before children. After the first time only what is different.</summary>
    private IEnumerable<Piece> Tree(bool whole)
    {
        _look++;
        var now = services.Time.GetUtcNow();
        return
            Kind(ItemKinds.Location, _locations, services.Registry.GetLocationTree().OrderBy(l => l.Depth).Select(l => (l.Id.Value, (Func<Outgoing, Item?>)(o => o.Of(l, now)))), whole)
            .Concat(Kind(ItemKinds.Device, _devices, Devices().Select(d => (d.Id.Value, (Func<Outgoing, Item?>)(o => o.Of(d, now)))), whole));
    }

    private IEnumerable<Piece> Kind(string kind, Dictionary<Guid, Shown> sent, IEnumerable<(Guid Id, Func<Outgoing, Item?> Make)> all, bool whole)
    {
        if (whole)
        {
            yield return Of((outgoing, items) => items.Add(Set(outgoing, ItemKinds.SetBegin, kind)));
        }

        foreach (var (id, make) in all)
        {
            yield return Of((outgoing, items) =>
            {
                if (make(outgoing) is not { } item)
                {
                    return;
                }

                var shown = new Shown(item.Document, kind == ItemKinds.Device && outgoing.SeesPersonal(id, DateTimeOffset.MaxValue), _look);
                var known = sent.TryGetValue(id, out var before);
                sent[id] = shown;
                if (!known || !before.Document.Equals(item.Document))
                {
                    items.Add(item);
                }

                // A state says what it is only when it changes: also a device that came into sight has one.
                if (kind == ItemKinds.Device && !whole && (!known || before.Personal != shown.Personal))
                {
                    Enqueue(id);
                }
            });
        }

        foreach (var gone in Cut(sent.Where(s => s.Value.Look != _look).Select(s => s.Key).ToList()))
        {
            yield return Of((outgoing, items) =>
            {
                Array.ForEach(gone, id => sent.Remove(id));
                items.Add(Make(outgoing, ItemKinds.Removed, new RemovedDocument(kind, gone)));
            });
        }

        yield return Of((outgoing, items) =>
        {
            if (whole)
            {
                items.Add(Set(outgoing, ItemKinds.SetEnd, kind));
            }
        });
    }

    private IEnumerable<Piece> BeginStates()
    {
        yield return Of((outgoing, items) =>
        {
            items.Add(Set(outgoing, ItemKinds.SetBegin, ItemKinds.State));
            Guid[] devices = outgoing.Filter.States is null ? [] : [.. Devices().Select(d => d.Id.Value)];
            lock (_gate)
            {
                _waiting.Clear();
                _isWaiting.Clear();
                Array.ForEach(devices, Enqueue);
                _untilSetEnds = _waiting.Count;
            }

            if (devices.Length == 0)
            {
                items.Add(Set(outgoing, ItemKinds.SetEnd, ItemKinds.State));
            }
        });
    }

    private IEnumerable<Piece> States()
    {
        // What the link does not see takes no place of what it sees.
        for (var sent = 0; TryDequeue(out var entity);)
        {
            var full = false;
            yield return Of((outgoing, items) =>
            {
                if (services.States.Get(entity).TryGetValue(out var state, out _) && outgoing.Of(state) is { } item)
                {
                    items.Add(item);
                    full = ++sent >= outgoing.Filter.StatesPerSecond;
                }

                if (_untilSetEnds > 0 && --_untilSetEnds == 0)
                {
                    items.Add(Set(outgoing, ItemKinds.SetEnd, ItemKinds.State));
                }
            });
            if (full)
            {
                yield break;
            }
        }
    }

    /// <summary>How long this site keeps personal data: the central keeps it no longer.</summary>
    private IEnumerable<Piece> PersonalLimit()
    {
        yield return Of((outgoing, items) =>
        {
            if (services.PersonalLimit?.Limit is { } limit && limit != _personalLimit)
            {
                _personalLimit = limit;
                items.Add(Make(outgoing, ItemKinds.PersonalLimit, new PersonalLimitDocument((int)limit.TotalDays)));
            }
        });
    }

    private IEnumerable<Piece> Health()
    {
        yield return Of((outgoing, items) =>
        {
            HealthDocument? document = null;
            if (outgoing.Filter.Health && services.Health is { } health)
            {
                var now = health.Snapshot();
                document = new HealthDocument(Text(now.Overall), now.Nodes.Count(n => n.Status != HealthStatus.Unknown), now.Nodes.Count,
                    [.. now.Items.Where(i => i.Status is HealthStatus.Warning or HealthStatus.Error).Select(i => i.Id).Distinct().Order(StringComparer.Ordinal).Take(100)]);
            }

            var written = Convert.ToBase64String(Documents.Write(document));
            if (written != _health)
            {
                _health = written;
                items.AddRange([Set(outgoing, ItemKinds.SetBegin, ItemKinds.Health), .. document is null ? Array.Empty<Item>() : [Make(outgoing, ItemKinds.Health, document)], Set(outgoing, ItemKinds.SetEnd, ItemKinds.Health)]);
            }
        });
    }

    private void Enqueue(Guid entity)
    {
        lock (_gate)
        {
            if (_isWaiting.Add(entity))
            {
                _waiting.Enqueue(entity);
            }
        }
    }

    private bool TryDequeue(out Guid entity)
    {
        lock (_gate)
        {
            return _waiting.TryDequeue(out entity) && _isWaiting.Remove(entity);
        }
    }

    private IEnumerable<Device> Devices()
    {
        string? cursor = null;
        do
        {
            var page = services.Registry.QueryDevices(new DeviceQuery(), new PageRequest(PageRequest.MaxLimit, cursor));
            foreach (var device in page.Items)
            {
                yield return device;
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }

    /// <returns>Whether something may leave at all.</returns>
    private async Task<bool> SendAsync(IEnumerable<Piece> pieces, CancellationToken ct) =>
        await SendAsync(_incarnation, pieces, () => ++_batch, always: false, ct).ConfigureAwait(false) is not null;

    private Piece Of(Action<Outgoing, List<Item>> make) => new(make, () => ++_batch);

    private Item Set(Outgoing outgoing, string kind, string of) => Make(outgoing, kind, new SetDocument(of));

    private Item Make<T>(Outgoing outgoing, string kind, T document)
    {
        var now = services.Time.GetUtcNow();
        return outgoing.Make(kind, Guid.CreateVersion7(now), now, document);
    }

    private static string Text(HealthStatus status) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(status.ToString());

    /// <param name="Document">What the central has.</param>
    /// <param name="Personal">Whether the state goes with personal data.</param>
    /// <param name="Look">The last look that found it.</param>
    private readonly record struct Shown(ByteString Document, bool Personal, long Look);
}
