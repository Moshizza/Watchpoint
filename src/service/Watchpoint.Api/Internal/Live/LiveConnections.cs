using System.Collections.Concurrent;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Api.Internal.Live;

/// <summary>The open live connections (spec API §8.6): limits per session and the events that concern several connections.</summary>
internal sealed class LiveConnections(LiveOptions options, LiveMetrics metrics) : ILiveHubControl
{
    private readonly ConcurrentDictionary<string, LiveConnection> _connections = new(StringComparer.Ordinal);

    /// <summary>
    /// The sequence domain of this process (spec API §8.4): live sequences (e.g. the STA change feed) are per process, so a
    /// resume is honoured only for the epoch the client got its sequences from; another node or a restart gives a snapshot.
    /// </summary>
    public string FeedEpoch { get; } = Guid.NewGuid().ToString("N");

    public int Count => _connections.Count;

    public int ConnectedSessions => _connections.Values.Select(c => c.User.SessionId).Distinct().Count();

    public int CountForSession(SessionId session) => _connections.Values.Count(c => c.User.SessionId == session);

    public bool HasRoom(SessionId session) => CountForSession(session) < options.MaxConnectionsPerSession;

    public bool TryAdd(LiveConnection connection)
    {
        if (!HasRoom(connection.User.SessionId))
        {
            return false;
        }

        if (_connections.TryAdd(connection.Id, connection))
        {
            metrics.Connection(connection.User.ClientKind.ToString(), 1);
            return true;
        }

        return false;
    }

    public LiveConnection? Get(string id) => _connections.GetValueOrDefault(id);

    public LiveConnection? Remove(string id)
    {
        if (_connections.TryRemove(id, out var connection))
        {
            metrics.Connection(connection.User.ClientKind.ToString(), -1);
            return connection;
        }

        return null;
    }

    public void RightsChanged(UserId user)
    {
        foreach (var connection in _connections.Values.Where(c => c.User.UserId == user))
        {
            connection.RightsChanged();
        }
    }

    public void SessionRevoked(SessionId session) => SessionClosed(session, LiveClosings.SessionRevoked);

    public void SessionClosed(SessionId session, string reason)
    {
        foreach (var connection in _connections.Values.Where(c => c.User.SessionId == session))
        {
            connection.Close(reason);
        }
    }

    public void MaintenanceStarted(Func<SessionId, bool> losesAccess)
    {
        foreach (var connection in _connections.Values.Where(c => c.User.ClientKind != ClientKind.Api && losesAccess(c.User.SessionId)))
        {
            connection.Close("maintenance");
        }
    }

    public void Broadcast(NoticeMessage notice)
    {
        foreach (var connection in _connections.Values)
        {
            connection.Notice(notice);
        }
    }

    public void CloseAll(string reason)
    {
        foreach (var connection in _connections.Values)
        {
            connection.Close(reason);
        }
    }
}
