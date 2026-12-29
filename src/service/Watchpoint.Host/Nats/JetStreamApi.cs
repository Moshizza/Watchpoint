using System.Text.Json;
using NATS.Client.Core;
using Watchpoint.Hosting;

namespace Watchpoint.Host.Nats;

/// <summary>The API of JetStream as it is: a configuration is handed on as received, also what the client library does not know.</summary>
internal sealed class JetStreamApi(NatsEndpoint endpoint, string name = "watchpoint-first-node") : IAsyncDisposable
{
    private static readonly TimeSpan _short = TimeSpan.FromSeconds(2);

    /// <summary>How long a question waits, each time: short first for one that was lost, longer then for a server that is busy.</summary>
    private static readonly TimeSpan[] _attempts = [.. new[] { 5, 10, 20, 40 }.Select(s => TimeSpan.FromSeconds(s))];

    public NatsConnection Connection { get; } = new(NatsOpts.Default with
    {
        Url = endpoint.Url,
        Name = name,
        AuthOpts = NatsClientCheck.AuthOf(endpoint),
        ConnectTimeout = TimeSpan.FromSeconds(5),
    });

    public ValueTask DisposeAsync() => Connection.DisposeAsync();

    public string Inbox() => Connection.NewInbox();

    /// <summary>Waits until JetStream answers: a cluster elects its leader first.</summary>
    public async Task WaitAsync(TimeSpan timeout, TimeProvider time, CancellationToken ct)
    {
        var began = time.GetTimestamp();
        while (true)
        {
            try
            {
                await RequestAsync("$JS.API.STREAM.NAMES", [], _short, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is NatsException or InvalidOperationException && time.GetElapsedTime(began) < timeout)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), time, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The leader and the size of the cluster as the server itself (its system user asks) sees them.</summary>
    public async Task<(string? Leader, int Servers)> ClusterAsync(CancellationToken ct)
    {
        try
        {
            await Connection.ConnectAsync().ConfigureAwait(false);
            var answer = await RequestAsync($"$SYS.REQ.SERVER.{Connection.ServerInfo?.Id}.JSZ", [], _short, ct).ConfigureAwait(false);
            return answer.TryGetProperty("data", out var data) && data.TryGetProperty("meta_cluster", out var meta)
                ? (meta.TryGetProperty("leader", out var leader) ? leader.GetString() : null, meta.TryGetProperty("cluster_size", out var size) ? size.GetInt32() : 0)
                : default;
        }
        catch (Exception ex) when (ex is NatsException or InvalidOperationException)
        {
            return default;
        }
    }

    /// <summary>Asks, whatever the answer.</summary>
    public async Task TryAsync(string subject, object body, CancellationToken ct)
    {
        try
        {
            await RequestAsync(subject, JsonSerializer.SerializeToUtf8Bytes(body), _short, ct, orThrow: false).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NatsException or InvalidOperationException)
        {
            // Asked again.
        }
    }

    public async Task<JsonElement> RequestAsync(string subject, byte[] body, TimeSpan timeout, CancellationToken ct, bool orThrow = true)
    {
        var answer = await Connection.RequestAsync<byte[], byte[]>(subject, body, replyOpts: new NatsSubOpts { Timeout = timeout }, cancellationToken: ct).ConfigureAwait(false);
        if (answer.Data is not { Length: > 0 } data)
        {
            // The answer to a chunk of a restore.
            return answer.Headers is { Code: >= 400 } headers ? throw new InvalidOperationException($"{subject}: {headers.Code} {headers.MessageText}") : default;
        }

        using var json = JsonDocument.Parse(data);
        return orThrow && json.RootElement.TryGetProperty("error", out var error)
            ? throw new InvalidOperationException($"{subject}: {error}")
            : json.RootElement.Clone();
    }

    /// <summary>
    /// Asks for something that changes nothing, again when nobody answers: while a cluster has no leader, for example because a server has just joined or left,
    /// a question is dropped without a word (seen in CI, NATS 2.15.2) or refused as unavailable for now.
    /// </summary>
    private async Task<JsonElement> AskAsync(string subject, byte[] body, CancellationToken ct, bool orThrow = true)
    {
        for (var i = 0; ; i++)
        {
            var last = i == _attempts.Length - 1;
            try
            {
                var answer = await RequestAsync(subject, body, _attempts[i], ct, orThrow: false).ConfigureAwait(false);
                var error = answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("error", out var found) ? found : (JsonElement?)null;
                if (last || !(error is { } e && e.TryGetProperty("code", out var code) && code.GetInt32() == 503))
                {
                    return orThrow && error is not null ? throw new InvalidOperationException($"{subject}: {error}") : answer;
                }
            }
            catch (NatsNoReplyException) when (!last)
            {
                // Asked again.
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
    }

    public async Task<List<JetStreamInfo>> ListAsync(CancellationToken ct) => (await ListWithMissingAsync(ct).ConfigureAwait(false)).Streams;

    /// <summary>The streams, and the names of those the cluster knows but could not ask: their server does not answer.</summary>
    public async Task<(List<JetStreamInfo> Streams, IReadOnlyList<string> Missing)> ListWithMissingAsync(CancellationToken ct)
    {
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var found = await PagesAsync("$JS.API.STREAM.LIST", "streams", ct, missing).ConfigureAwait(false);
        return ([.. found.Select(Read)], [.. missing]);
    }

    public async Task<JetStreamInfo> InfoAsync(string stream, CancellationToken ct) =>
        Read(await AskAsync("$JS.API.STREAM.INFO." + stream, [], ct).ConfigureAwait(false));

    /// <summary>The durable consumers with what was delivered and acknowledged.</summary>
    public async Task<Dictionary<string, (long Delivered, long Acknowledged)>> ConsumersAsync(string stream, CancellationToken ct) =>
        (await PagesAsync("$JS.API.CONSUMER.LIST." + stream, "consumers", ct).ConfigureAwait(false))
        .Where(c => c.GetProperty("config").TryGetProperty("durable_name", out _))
        .ToDictionary(c => c.GetProperty("name").GetString()!,
            c => (c.GetProperty("delivered").GetProperty("stream_seq").GetInt64(), c.GetProperty("ack_floor").GetProperty("stream_seq").GetInt64()), StringComparer.Ordinal);

    /// <summary>
    /// Where the positions of a stream's durable consumers are complete; they get their copies after the stream has its own (measured).
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The consumers; <c>Replicas</c> is 0 for one that has as many as its stream.</returns>
    public async Task<List<(string Name, int Replicas, IReadOnlyList<string> Complete)>> ConsumerCopiesAsync(string stream, CancellationToken ct)
    {
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var found = await PagesAsync("$JS.API.CONSUMER.LIST." + stream, "consumers", ct, missing).ConfigureAwait(false);
        return missing.Count > 0
            ? throw new InvalidOperationException($"{stream}: no answer for the consumers {string.Join(", ", missing)}")
            : [.. found.Where(c => c.GetProperty("config").TryGetProperty("durable_name", out _))
                .Select(c => (NameOf(c), c.GetProperty("config").TryGetProperty("num_replicas", out var replicas) ? replicas.GetInt32() : 0, CompleteOf(c)))];
    }

    /// <summary>Whether the record of a number is gone, or old enough to go.</summary>
    public async Task<bool> IsExpiredAsync(JetStreamInfo stream, long sequence, DateTimeOffset now, CancellationToken ct)
    {
        var found = await AskAsync("$JS.API.STREAM.MSG.GET." + stream.Name, JsonSerializer.SerializeToUtf8Bytes(new { seq = sequence }), ct, orThrow: false)
            .ConfigureAwait(false);
        return !found.TryGetProperty("message", out var message)
            || (stream.MaxAge > TimeSpan.Zero && message.GetProperty("time").GetDateTimeOffset() < now - stream.MaxAge + TimeSpan.FromSeconds(5));
    }

    /// <summary>A consumer has its name at the top, a stream in its configuration.</summary>
    private static string NameOf(JsonElement item) => (item.TryGetProperty("name", out var name) ? name : item.GetProperty("config").GetProperty("name")).GetString()!;

    /// <summary>The servers that have everything: the leader, and the others that are current. A server on its own names none: one copy, its own.</summary>
    private static List<string> CompleteOf(JsonElement info)
    {
        if (!info.TryGetProperty("cluster", out var cluster))
        {
            return [string.Empty];
        }

        var complete = new List<string>();
        if (cluster.TryGetProperty("leader", out var leader) && leader.GetString() is { Length: > 0 } name)
        {
            complete.Add(name);
        }

        if (cluster.TryGetProperty("replicas", out var others) && others.ValueKind == JsonValueKind.Array)
        {
            complete.AddRange(others.EnumerateArray()
                .Where(o => o.TryGetProperty("current", out var current) && current.GetBoolean() && !(o.TryGetProperty("offline", out var offline) && offline.GetBoolean()))
                .Select(o => o.GetProperty("name").GetString()!));
        }

        return complete;
    }

    private static JetStreamInfo Read(JsonElement info)
    {
        var (config, state) = (info.GetProperty("config"), info.GetProperty("state"));
        long Number(string name) => state.TryGetProperty(name, out var value) ? value.GetInt64() : 0;
        return new JetStreamInfo(config.GetProperty("name").GetString()!, info.GetProperty("created").GetDateTimeOffset().UtcTicks, Number("first_seq"), Number("last_seq"),
            Number("num_deleted"), Number("bytes"), config.TryGetProperty("max_age", out var age) ? TimeSpan.FromTicks(age.GetInt64() / 100) : TimeSpan.Zero,
            config.GetProperty("num_replicas").GetInt32(), config, CompleteOf(info));
    }

    /// <summary>All pages. A list that changes between two of them names an item twice (measured, while a restore puts consumers in their place): the later one counts.</summary>
    private async Task<IEnumerable<JsonElement>> PagesAsync(string subject, string property, CancellationToken ct, HashSet<string>? missing = null)
    {
        var all = new List<JsonElement>();
        while (true)
        {
            var page = await AskAsync(subject, JsonSerializer.SerializeToUtf8Bytes(new { offset = all.Count }), ct).ConfigureAwait(false);
            var items = page.TryGetProperty(property, out var found) && found.ValueKind == JsonValueKind.Array ? found.EnumerateArray().ToList() : [];
            all.AddRange(items);
            if (missing is not null && page.TryGetProperty("missing", out var absent) && absent.ValueKind == JsonValueKind.Array)
            {
                missing.UnionWith(absent.EnumerateArray().Select(a => a.GetString()!));
            }

            if (items.Count == 0 || all.Count >= page.GetProperty("total").GetInt32())
            {
                return all.GroupBy(NameOf, StringComparer.Ordinal).Select(g => g.Last());
            }
        }
    }
}

/// <summary>A stream as the server describes it.</summary>
/// <param name="Name">The name.</param>
/// <param name="Created">The ticks of its creation time.</param>
/// <param name="FirstSequence">The first number.</param>
/// <param name="LastSequence">The last number.</param>
/// <param name="Deleted">The holes between them.</param>
/// <param name="Bytes">Its size.</param>
/// <param name="MaxAge">How long it keeps a record; zero: for ever.</param>
/// <param name="Replicas">The copies it should have.</param>
/// <param name="Config">Its configuration.</param>
/// <param name="Complete">The servers whose copy is complete.</param>
internal sealed record JetStreamInfo(
    string Name, long Created, long FirstSequence, long LastSequence, long Deleted, long Bytes, TimeSpan MaxAge, int Replicas, JsonElement Config, IReadOnlyList<string> Complete)
{
    public override string ToString() => $"{FirstSequence}-{LastSequence} with {Deleted} holes";
}
