using System.Text.Json;
using NATS.Client.Core;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Hosting.Supervision;

namespace Watchpoint.Host.Nats;

/// <summary>
/// The known nodes in the configuration of the bundled server (spec CLU §4.2, HST §7.4). The server reads it again when its system user asks: no restart, and
/// no signal, which Windows does not have. It cuts the routes of a key that is gone at once.
/// </summary>
/// <param name="factory">The configuration.</param>
/// <param name="settings">The node settings.</param>
/// <param name="supervisor">Runs the server.</param>
public sealed class NatsPeers(NatsProcessSpecFactory factory, NodeSettings settings, ISupervisor supervisor) : IClusterPeers, IDisposable
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);

    /// <summary>How long after the last answer nobody else is waited for.</summary>
    private static readonly TimeSpan _gather = TimeSpan.FromSeconds(1);

    /// <summary>With more servers than these, more than one has a part of the log (CLU §4.5).</summary>
    private const int MostWithOneLog = 2;

    private readonly SemaphoreSlim _changing = new(1, 1);
    private string? _key;
    private volatile bool _pending;
    private volatile bool _taking;

    /// <inheritdoc />
    public ClusterPeer? Self => factory.ChecksPeers ? new ClusterPeer(settings.Node.Id, settings.Node.Name, _key ??= factory.OwnKey(), factory.ServerName) : null;

    /// <inheritdoc />
    public IReadOnlyList<ClusterPeer> Known => factory.ChecksPeers ? factory.ReadPeers() : [];

    /// <inheritdoc />
    public async Task ApplyAsync(IReadOnlyList<ClusterPeer> peers, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(peers);
        if (!factory.ChecksPeers)
        {
            return;
        }

        await _changing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var before = factory.ReadConfiguration();
            if (!factory.WritePeers(peers) && !_pending)
            {
                return;
            }

            // Until the server says that it has it: the file alone lets nobody in and cuts nobody off.
            _pending = true;
            var answer = await RequestAsync("$SYS.REQ.SERVER.{0}.RELOAD", null, ct).ConfigureAwait(false)
                ?? throw new TimeoutException("The event log server did not answer the request to read its configuration again.");
            if (answer.TryGetProperty("error", out var error))
            {
                // The server goes on with the old one, and must find that at its next start too.
                factory.RestoreConfiguration(before);
                _pending = false;
                throw new InvalidOperationException("The event log server refused its configuration: " + error);
            }

            _pending = false;
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> TakeLogAsync(CancellationToken ct)
    {
        if (factory.HoldsLog && !_taking)
        {
            return true;
        }

        if (!_taking && !IsTurn(await AskAllAsync(ct).ConfigureAwait(false), Known.Select(p => p.Server).ToHashSet(StringComparer.Ordinal), factory.ServerName))
        {
            return false;
        }

        await _changing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Decided, and on the disk: when the server does not take it now, it does the next time it is asked or started.
            _taking = true;
            factory.TakeLog();

            // Not by reading its configuration again: a server that switches its store on while it runs does not know its own name in the cluster, so that
            // nobody learns who leads and which copies are complete once it leads something (measured, NATS 2.15.2).
            var server = supervisor.Processes.FirstOrDefault(p => p.Name == NatsProcessSpecFactory.ProcessName)
                ?? throw new InvalidOperationException("The event log server of this node does not run.");
            await server.RestartAsync(ct).ConfigureAwait(false);
            _taking = false;
            return true;
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <summary>
    /// Whether a server without a part of the log takes it now: three servers answer, known nodes or others that have a part (a witness), but not one that
    /// helps another to start; at least one has a part, and those that do have a leader and know of each other; and no other one
    /// is before it. While only one has a part, every known node must answer: a silent one may be the one that is just restarted with its part.
    /// </summary>
    internal static bool IsTurn(IReadOnlyCollection<LogServer> answering, IReadOnlySet<string> known, string own)
    {
        var servers = answering.Where(s => s.HoldsLog || known.Contains(s.Name)).ToList();
        var holders = servers.Where(s => s.HoldsLog).ToList();
        return servers.Count >= MostWithOneLog + 1
            && holders.Count > 0
            && holders.All(s => s.HasLeader && s.Majority >= holders.Count)
            && (holders.Count > 1 || known.All(k => servers.Any(s => s.Name == k)))
            && servers.Where(s => !s.HoldsLog).Select(s => s.Name).Min(StringComparer.Ordinal) == own;
    }

    /// <inheritdoc />
    public async Task<int?> CountServersAsync(CancellationToken ct)
    {
        if (!factory.ChecksPeers)
        {
            return null;
        }

        if (factory.HoldsLog)
        {
            return await RequestAsync("$SYS.REQ.SERVER.{0}.JSZ", null, ct).ConfigureAwait(false) is { } answer ? Read(answer)?.Majority : null;
        }

        return (await AskAllAsync(ct).ConfigureAwait(false)).Max(s => s.Majority);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>?> ServersAnsweringAsync(CancellationToken ct) =>
        factory.ChecksPeers && await AskAllAsync(ct).ConfigureAwait(false) is { Count: > 0 } all
            ? all.Where(s => s.HoldsLog).Select(s => s.Name).ToHashSet(StringComparer.Ordinal)
            : null;

    /// <summary>Every server that answers, with or without a part of the log; none when this node's own server does not.</summary>
    private async Task<IReadOnlyList<LogServer>> AskAllAsync(CancellationToken ct)
    {
        await using var connection = Connection();
        var servers = new Dictionary<string, LogServer>(StringComparer.Ordinal);
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(ct).ConfigureAwait(false);
            await foreach (var answer in connection.RequestManyAsync<byte[], byte[]>("$SYS.REQ.SERVER.PING.JSZ", [],
                replyOpts: new NatsSubOpts { StartUpTimeout = _timeout, IdleTimeout = _gather }, cancellationToken: ct).ConfigureAwait(false))
            {
                if (answer.Data is not { Length: > 0 } data)
                {
                    continue;
                }

                using var json = JsonDocument.Parse(data);
                if (Read(json.RootElement) is { } server)
                {
                    servers[server.Name] = server;
                }
            }
        }
        catch (NatsException)
        {
            return [];
        }

        return [.. servers.Values];
    }

    private static LogServer? Read(JsonElement answer)
    {
        if (!answer.TryGetProperty("server", out var server) || !server.TryGetProperty("name", out var name) || name.GetString() is not { } text)
        {
            return null;
        }

        return answer.TryGetProperty("data", out var data) && data.TryGetProperty("meta_cluster", out var meta)
            ? new LogServer(text, true, meta.TryGetProperty("cluster_size", out var size) ? size.GetInt32() : null, meta.TryGetProperty("leader", out var leader) && leader.GetString() is { Length: > 0 })
            : new LogServer(text, false);
    }

    /// <inheritdoc />
    public async Task<bool> RemoveServerAsync(string server, CancellationToken ct) =>
        factory.ChecksPeers && await RequestAsync("$JS.API.SERVER.REMOVE", JsonSerializer.SerializeToUtf8Bytes(new { peer = server }), ct).ConfigureAwait(false) is { } answer
        && ((answer.TryGetProperty("success", out var done) && done.GetBoolean()) || IsGone(answer));

    /// <inheritdoc />
    public void Dispose() => _changing.Dispose();

    /// <summary>A server the cluster does not know (any more) is what was asked for.</summary>
    private static bool IsGone(JsonElement answer) =>
        answer.TryGetProperty("error", out var error) && error.TryGetProperty("err_code", out var code) && code.GetInt32() == ServerNotMember;

    private const int ServerNotMember = 10044;

    private NatsConnection Connection()
    {
        var endpoint = factory.SystemEndpoint();
        return new NatsConnection(NatsOpts.Default with
        {
            Url = endpoint.Url,
            Name = "watchpoint-system",
            AuthOpts = NatsClientCheck.AuthOf(endpoint),
            ConnectTimeout = TimeSpan.FromSeconds(2),
        });
    }

    /// <summary>One request of the system user, on a connection of its own: it is rare.</summary>
    /// <returns>The answer, or <see langword="null"/> without one.</returns>
    private async Task<JsonElement?> RequestAsync(string subject, byte[]? body, CancellationToken ct)
    {
        await using var connection = Connection();
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(ct).ConfigureAwait(false);
            var answer = await connection.RequestAsync<byte[], byte[]>(string.Format(System.Globalization.CultureInfo.InvariantCulture, subject, connection.ServerInfo?.Id), body ?? [],
                replyOpts: new NatsSubOpts { Timeout = _timeout }, cancellationToken: ct).ConfigureAwait(false);
            if (answer.Data is not { Length: > 0 } data)
            {
                return null;
            }

            using var json = JsonDocument.Parse(data);
            return json.RootElement.Clone();
        }
        catch (NatsException)
        {
            return null;
        }
    }
}

/// <summary>An event log server that answers.</summary>
/// <param name="Name">Its name.</param>
/// <param name="HoldsLog">Whether it has a part of the log.</param>
/// <param name="Majority">How many servers form the majority, as it knows it.</param>
/// <param name="HasLeader">Whether it knows a leader.</param>
internal sealed record LogServer(string Name, bool HoldsLog, int? Majority = null, bool HasLeader = false);
