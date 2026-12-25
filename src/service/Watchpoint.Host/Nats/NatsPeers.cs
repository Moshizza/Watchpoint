using System.Text.Json;
using NATS.Client.Core;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Hosting;

namespace Watchpoint.Host.Nats;

/// <summary>
/// The known nodes in the configuration of the bundled server (spec CLU §4.2, HST §7.4). The server reads it again when its system user asks: no restart, and
/// no signal, which Windows does not have. It cuts the routes of a key that is gone at once.
/// </summary>
/// <param name="factory">The configuration.</param>
/// <param name="settings">The node settings.</param>
public sealed class NatsPeers(NatsProcessSpecFactory factory, NodeSettings settings) : IClusterPeers
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);

    /// <summary>How long after the last answer nobody else is waited for.</summary>
    private static readonly TimeSpan _gather = TimeSpan.FromSeconds(1);

    private string? _key;
    private volatile bool _pending;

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

    /// <inheritdoc />
    public async Task<int?> CountServersAsync(CancellationToken ct) =>
        factory.ChecksPeers && await RequestAsync("$SYS.REQ.SERVER.{0}.JSZ", null, ct).ConfigureAwait(false) is { } answer
            && answer.TryGetProperty("data", out var data) && data.TryGetProperty("meta_cluster", out var meta) && meta.TryGetProperty("cluster_size", out var size)
            ? size.GetInt32()
            : null;

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>?> ServersAnsweringAsync(CancellationToken ct)
    {
        if (!factory.ChecksPeers)
        {
            return null;
        }

        await using var connection = Connection();
        var names = new HashSet<string>(StringComparer.Ordinal);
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
                if (json.RootElement.TryGetProperty("server", out var server) && server.TryGetProperty("name", out var name) && name.GetString() is { } text
                    && json.RootElement.TryGetProperty("data", out var js) && js.TryGetProperty("meta_cluster", out _))
                {
                    names.Add(text);
                }
            }
        }
        catch (NatsException)
        {
            return null;
        }

        return names;
    }

    /// <inheritdoc />
    public async Task<bool> RemoveServerAsync(string server, CancellationToken ct) =>
        factory.ChecksPeers && await RequestAsync("$JS.API.SERVER.REMOVE", JsonSerializer.SerializeToUtf8Bytes(new { peer = server }), ct).ConfigureAwait(false) is { } answer
        && ((answer.TryGetProperty("success", out var done) && done.GetBoolean()) || IsGone(answer));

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
