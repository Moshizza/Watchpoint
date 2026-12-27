using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;

namespace Watchpoint.ContractTests.Cluster;

/// <summary>What happens at a site while its nodes fail: events of the simulated doors, and commands of a person on one node.</summary>
internal sealed class SiteLoad : IAsyncDisposable
{
    /// <summary>How long before the death of a node an event can have come that is in the log and not in the cursor yet.</summary>
    private static readonly TimeSpan _atDeath = TimeSpan.FromSeconds(2);

    /// <summary>How long a person asks for the same command.</summary>
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(60);

    private readonly ClusterSite _site;
    private readonly string[] _doors;
    private readonly Dictionary<string, Guid> _devices;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _running = [];
    private int _command;

    public SiteLoad(ClusterSite site, Dictionary<string, Guid> devices)
    {
        _site = site;
        _devices = devices;
        _doors = [.. devices.Keys.Where(d => d.StartsWith("door-", StringComparison.Ordinal) && d.Count(c => c == '-') == 1).Order(StringComparer.Ordinal)];
    }

    /// <summary>Gets how many events each door had.</summary>
    public ConcurrentDictionary<Guid, int> Events { get; } = new();

    /// <summary>Gets the commands a node took: the id, by the key of the client.</summary>
    public ConcurrentDictionary<string, Guid> Commands { get; } = new();

    /// <summary>Gets the refusals and lost answers a person saw; each was asked again.</summary>
    public ConcurrentBag<string> Unsure { get; } = [];

    public void StartEvents(int perSecond) => _running.Add(PacedAsync(perSecond, async n =>
    {
        var door = _doors[n % _doors.Length];
        await _site.Simulator.InjectEventAsync(door, "doorPosition.forced");
        Events.AddOrUpdate(_devices[door], 1, (_, c) => c + 1);
    }));

    /// <summary>Locks one door after the other; without an answer the same request is made again, on the node a person is on then.</summary>
    public void StartCommands(Func<ClusterSite.Node> node, int perSecond) => _running.Add(PacedAsync(perSecond, async _ =>
    {
        var n = Interlocked.Increment(ref _command);
        var key = "lock-" + n;
        for (var asked = Stopwatch.StartNew(); asked.Elapsed < _patience;)
        {
            try
            {
                using var response = await node().Http.PostAsJsonAsync("api/v1/commands",
                    new { target = new { deviceId = _devices[_doors[n % _doors.Length]] }, command = "lockable.lock", arguments = new { }, reason = "test", clientCommandId = key });
                var text = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode)
                {
                    Commands[key] = JsonNode.Parse(text)!["id"]!.GetValue<Guid>();
                    return;
                }

                if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
                {
                    throw new InvalidOperationException($"Command {key}: {(int)response.StatusCode} {text}");
                }

                Unsure.Add(text);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                Unsure.Add(ex.Message);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, CancellationToken.None);
        }

        throw new TimeoutException($"No node took the command {key}: {string.Join(" | ", Unsure.Distinct().Take(3))}");
    }));

    /// <summary>Waits until so many more events happened.</summary>
    public Task EventsAsync(int more)
    {
        var until = Events.Values.Sum() + more;
        return Eventually.UntilAsync(() => Events.Values.Sum() >= until, TimeSpan.FromSeconds(60), $"{until} events", TimeSpan.FromMilliseconds(50), CancellationToken.None);
    }

    /// <summary>Ends the load, and waits for what was begun.</summary>
    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAll(_running);
    }

    /// <summary>
    /// Waits until every event and every command of the load has its records, and says what is wrong with them: an event is in the log, and
    /// again only when it came at the moment a node died (the log and the cursor of a connection are two stores); a command is sent once.
    /// </summary>
    public async Task<string[]> CheckAsync(IReadOnlyList<DateTimeOffset> deaths, TimeSpan limit, bool moves = false)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var wrong = await WrongAsync(deaths, moves);
            if (wrong.Length == 0 || watch.Elapsed > limit)
            {
                return wrong;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, CancellationToken.None);
        }
    }

    private async Task<string[]> WrongAsync(IReadOnlyList<DateTimeOffset> deaths, bool moves)
    {
        var log = await _site.ReadLogAsync();
        List<string> wrong = [];
        var events = log.Where(r => r.Kind == RecordKinds.Event && r.Body.GetProperty("path").GetString() == "doorPosition.forced")
            .GroupBy(r => (Device: r.Dev!.Value.Value, r.Src)).ToList();
        foreach (var (device, count) in Events)
        {
            var got = events.Count(e => e.Key.Device == device);
            if (got != count)
            {
                wrong.Add($"door {device}: {count} events, {got} in the log");
            }
        }

        foreach (var repeated in events.Where(e => e.Count() > 1))
        {
            if (repeated.Count() > 2 || !deaths.Any(d => repeated.Key.Src <= d && d - repeated.Key.Src < _atDeath))
            {
                wrong.Add($"door {repeated.Key.Device}: the event of {repeated.Key.Src:O} is {repeated.Count()} times in the log: {string.Join(", ", repeated.Select(r => $"{r.Id} written {r.Ts:O}"))}");
            }
        }

        var commands = log.Where(r => r.Corr.Command is not null).ToLookup(r => r.Corr.Command!.Value.Value);
        foreach (var (key, id) in Commands)
        {
            var records = commands[id].ToList();
            var sent = records.Count(r => r.Kind == "command.dispatched");
            var ended = records.Any(r => r.Kind == "command.verified")
                || records.Any(r => r.Kind == "command.failed" && r.Body.GetRawText().Contains("errors.commands.outcome_unknown", StringComparison.Ordinal));

            // One that was written down as sent when its connection moved, and was not, goes back into the queue. What the system got is counted below.
            if (sent != (moves ? records.Count(r => r.Kind == "command.queued") : 1) || !ended)
            {
                wrong.Add($"command {key}: sent {sent} times, {string.Join(' ', records.Select(r => r.Kind == "command.failed" ? r.Kind + r.Body.GetRawText() : r.Kind))}");
            }
        }

        var received = await _site.Simulator.ReceivedAsync("command");
        if (received > Commands.Count || commands.Count(c => c.Any(r => r.Kind == "command.requested")) != Commands.Count)
        {
            wrong.Add($"{Commands.Count} commands, the system got {received}");
        }

        return [.. wrong];
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _stop.Dispose();
    }

    private async Task PacedAsync(int perSecond, Func<int, Task> act)
    {
        var watch = Stopwatch.StartNew();
        var token = _stop.Token;
        List<Task> begun = [];
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                for (var due = (int)(watch.Elapsed.TotalSeconds * perSecond); begun.Count < due;)
                {
                    begun.Add(act(begun.Count));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The load ends.
        }

        await Task.WhenAll(begun);
    }
}
