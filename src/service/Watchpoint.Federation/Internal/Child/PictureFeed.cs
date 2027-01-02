using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Contracts;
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
internal sealed class PictureFeed(LinkSession session, ChildServices services, Func<Outgoing?> current, Action sightChanged, ILogger logger)
{
    /// <summary>The name of this way in a <see cref="Position"/>: the number of the batch in this session.</summary>
    public const string Name = "now";

    private const int MaxChanges = 50_000;
    private static readonly TimeSpan _tick = TimeSpan.FromSeconds(1);

    /// <summary>So often the tree and the health are looked at.</summary>
    private static readonly TimeSpan _slow = TimeSpan.FromSeconds(10);

    private readonly FeedWindow _window = new(session, Name, session.Number.ToString(CultureInfo.InvariantCulture));
    private readonly Dictionary<Guid, string> _locations = [];
    private readonly Dictionary<Guid, string> _devices = [];
    private readonly Queue<Guid> _waiting = new();
    private readonly HashSet<Guid> _isWaiting = [];
    private long _batch;
    private int _untilSetEnds;
    private string? _health;

    public void Stored(Position position)
    {
        if (position.Log == Name)
        {
            _window.Stored(position);
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await SendAsync(ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Whatever a reader says: the link stands, and all of it is sent again.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                FederationLog.FeedFailed(logger, ex, session.Entry.Link.Id.Value, Name);
            }

            await Task.Delay(_slow, services.Time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Sends everything and then what changes, until the changes come faster than they can be kept.</summary>
    private async Task SendAsync(CancellationToken ct)
    {
        using var changes = services.Changes.Subscribe("federation", MaxChanges);
        Outgoing? last = null;
        string? filter = null;
        var (revision, looked) = (-1L, 0L);
        using var timer = new PeriodicTimer(_tick, services.Time);
        do
        {
            if (current() is not { } outgoing)
            {
                continue;
            }

            var chosen = FilterRules.Write(outgoing.Filter);
            var anew = last is null || filter != chosen || !outgoing.Sight.Equals(last.Sight);
            var slow = anew || services.Time.GetElapsedTime(looked) >= _slow;
            if (slow)
            {
                looked = services.Time.GetTimestamp();
            }

            if (anew || (slow && services.Registry.Revision != revision))
            {
                revision = services.Registry.Revision;
                await SendTreeAsync(outgoing, whole: last is null, ct).ConfigureAwait(false);
            }

            if (anew)
            {
                if (last is not null)
                {
                    sightChanged();
                }

                await BeginStatesAsync(outgoing, ct).ConfigureAwait(false);
                _health = null;
            }

            (last, filter) = (outgoing, chosen);
            while (changes.Changes.TryRead(out var change))
            {
                Enqueue(change.EntityId);
            }

            await SendStatesAsync(outgoing, ct).ConfigureAwait(false);
            if (slow)
            {
                await SendHealthAsync(outgoing, ct).ConfigureAwait(false);
            }
        }
        while (!changes.Overflowed && await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Locations before devices, and parents before children. After the first time only what is different.</summary>
    private async Task SendTreeAsync(Outgoing outgoing, bool whole, CancellationToken ct)
    {
        var now = services.Time.GetUtcNow();
        if (whole)
        {
            _locations.Clear();
            _devices.Clear();
        }

        await SendKindAsync(outgoing, ItemKinds.Location, _locations, services.Registry.GetLocationTree().OrderBy(l => l.Depth).Select(l => outgoing.Of(l, now)), whole, ct).ConfigureAwait(false);
        await SendKindAsync(outgoing, ItemKinds.Device, _devices, Devices().Select(d => outgoing.Of(d, now)), whole, ct).ConfigureAwait(false);
    }

    private async Task SendKindAsync(Outgoing outgoing, string kind, Dictionary<Guid, string> sent, IEnumerable<Item?> all, bool whole, CancellationToken ct)
    {
        var gone = sent.Keys.ToHashSet();
        List<Item> items = [];
        foreach (var item in all.OfType<Item>())
        {
            var id = Guid.Parse(item.Id);
            var hash = Hash(item);
            gone.Remove(id);
            if (sent.GetValueOrDefault(id) != hash)
            {
                sent[id] = hash;
                items.Add(item);
            }
        }

        foreach (var id in gone)
        {
            sent.Remove(id);
        }

        if (whole)
        {
            items = [Set(outgoing, ItemKinds.SetBegin, kind), .. items, Set(outgoing, ItemKinds.SetEnd, kind)];
        }
        else if (gone.Count > 0)
        {
            items.Add(Make(outgoing, ItemKinds.Removed, new RemovedDocument(kind, [.. gone])));
        }

        await SendAsync(items, ct).ConfigureAwait(false);
    }

    private async Task BeginStatesAsync(Outgoing outgoing, CancellationToken ct)
    {
        _waiting.Clear();
        _isWaiting.Clear();
        await SendAsync([Set(outgoing, ItemKinds.SetBegin, ItemKinds.State)], ct).ConfigureAwait(false);
        if (outgoing.Filter.States is not null)
        {
            foreach (var device in Devices())
            {
                Enqueue(device.Id.Value);
            }
        }

        _untilSetEnds = _waiting.Count;
        if (_untilSetEnds == 0)
        {
            await SendAsync([Set(outgoing, ItemKinds.SetEnd, ItemKinds.State)], ct).ConfigureAwait(false);
        }
    }

    private async Task SendStatesAsync(Outgoing outgoing, CancellationToken ct)
    {
        // What the link does not see takes no place of what it sees.
        List<Item> items = [];
        for (var sent = 0; sent < outgoing.Filter.StatesPerSecond && _waiting.TryDequeue(out var entity);)
        {
            _isWaiting.Remove(entity);
            if (services.States.Get(entity).TryGetValue(out var state, out _) && outgoing.Of(state) is { } item)
            {
                items.Add(item);
                sent++;
            }

            if (_untilSetEnds > 0 && --_untilSetEnds == 0)
            {
                items.Add(Set(outgoing, ItemKinds.SetEnd, ItemKinds.State));
            }
        }

        await SendAsync(items, ct).ConfigureAwait(false);
    }

    private async Task SendHealthAsync(Outgoing outgoing, CancellationToken ct)
    {
        HealthDocument? document = null;
        if (outgoing.Filter.Health && services.Health is { } health)
        {
            var now = health.Snapshot();
            document = new HealthDocument(Name_(now.Overall), now.Nodes.Count(n => n.Status != HealthStatus.Unknown), now.Nodes.Count,
                [.. now.Items.Where(i => i.Status is HealthStatus.Warning or HealthStatus.Error).Select(i => i.Id).Distinct().Order(StringComparer.Ordinal).Take(100)]);
        }

        var written = Convert.ToBase64String(Documents.Write(document));
        if (written != _health)
        {
            _health = written;
            Item[] items = [Set(outgoing, ItemKinds.SetBegin, ItemKinds.Health), .. document is null ? Array.Empty<Item>() : [Make(outgoing, ItemKinds.Health, document)], Set(outgoing, ItemKinds.SetEnd, ItemKinds.Health)];
            await SendAsync(items, ct).ConfigureAwait(false);
        }
    }

    private void Enqueue(Guid entity)
    {
        if (_isWaiting.Add(entity))
        {
            _waiting.Enqueue(entity);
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

    private Task SendAsync(IReadOnlyList<Item> items, CancellationToken ct) =>
        items.Count == 0 ? Task.CompletedTask : _window.SendAsync(items.Select(i => (i, ++_batch)).ToList(), ++_batch, ct);

    private Item Set(Outgoing outgoing, string kind, string of) => Make(outgoing, kind, new SetDocument(of));

    private Item Make<T>(Outgoing outgoing, string kind, T document)
    {
        var now = services.Time.GetUtcNow();
        return outgoing.Make(kind, Guid.CreateVersion7(now), now, document);
    }

    private static string Hash(Item item) => Convert.ToBase64String(SHA256.HashData(item.Document.Span));

    private static string Name_(HealthStatus status) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(status.ToString());
}
