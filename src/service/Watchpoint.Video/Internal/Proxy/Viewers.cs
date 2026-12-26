using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Gateway;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video.Internal.Proxy;

/// <summary>Everybody who watches something on this node.</summary>
internal sealed class Viewers
{
    /// <summary>One audit record per person and camera in this time (spec VID §6).</summary>
    public static readonly TimeSpan AuditWindow = TimeSpan.FromMinutes(10);

    private readonly StreamBroker _broker;
    private readonly IGatewayClient _gateway;
    private readonly Tickets _tickets;
    private readonly VideoRights _rights;
    private readonly ISessionRegistry _sessions;
    private readonly IAuditSink _audit;
    private readonly ICameras _cameras;
    private readonly IUserNames _names;
    private readonly VideoMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger<Viewers> _logger;
    private readonly ConcurrentDictionary<string, Viewer> _viewers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(UserId User, DeviceId Camera), DateTimeOffset> _audited = new();
    private readonly ConcurrentQueue<DateTimeOffset> _failures = new();

    public Viewers(StreamBroker broker, IGatewayClient gateway, GatewayMonitor monitor, Tickets tickets, VideoRights rights, ISessionRegistry sessions, IAuditSink audit,
        ICameras cameras, IUserNames names, VideoMetrics metrics, TimeProvider time, ILogger<Viewers> logger)
    {
        (_broker, _gateway, _tickets, _rights, _sessions, _audit, _cameras, _names, _metrics, _time, _logger) =
            (broker, gateway, tickets, rights, sessions, audit, cameras, names, metrics, time, logger);
        monitor.Viewers = () => _viewers.Keys.ToHashSet(StringComparer.Ordinal);
        metrics.Observe(() => _broker.Count, () => _viewers.Count);
    }

    public int Count => _viewers.Count;

    /// <summary>Gets how many viewers of the last hour got no picture.</summary>
    public int FailuresLastHour
    {
        get
        {
            var from = _time.GetUtcNow().AddHours(-1);
            while (_failures.TryPeek(out var oldest) && oldest < from)
            {
                _failures.TryDequeue(out _);
            }

            return _failures.Count;
        }
    }

    public int CountOf(UserId user) => _viewers.Values.Count(v => v.Grant.Requester.User == user);

    /// <summary>Uses a ticket up. The session and the right are asked again: they may have gone since the ticket was given.</summary>
    /// <param name="ticket">The ticket.</param>
    /// <param name="address">The address of the client.</param>
    /// <returns>What it is for.</returns>
    public Result<TicketGrant> Admit(string? ticket, string address)
    {
        var redeemed = _tickets.Redeem(ticket, address);
        if (redeemed.TryGetValue(out var grant, out var error))
        {
            redeemed = _sessions.IsRevoked(grant.Requester.Session) ? VideoErrors.TicketInvalidError()
                : _rights.Check(grant.Camera, grant.Requester, VideoRights.Live).TryGetValue(out _, out error) ? grant
                : error;
        }

        _metrics.Ticket(redeemed.IsSuccess ? "used" : redeemed.Error.Code.Value);
        return redeemed;
    }

    /// <summary>Serves a client until its stream ends.</summary>
    /// <param name="grant">What it may see.</param>
    /// <param name="client">Its connection.</param>
    /// <param name="ct">The client is gone, or the node stops.</param>
    /// <returns>A task that ends with the stream.</returns>
    public async Task ServeAsync(TicketGrant grant, WebSocket client, CancellationToken ct)
    {
        using var viewer = new Viewer(GatewayMonitor.ViewerAgent + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)), grant, client, _gateway, _rights, _sessions, _cameras, _time, _logger);
        _viewers[viewer.Agent] = viewer;
        var counted = _broker.TryCount(grant.Stream, 1);
        var reason = EndReasons.GatewayLost;
        try
        {
            await AuditAsync(grant).ConfigureAwait(false);
            reason = await viewer.RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // From here on go2rtc must not list the viewer for long.
            _viewers.TryRemove(viewer.Agent, out _);
            if (counted)
            {
                _broker.TryCount(grant.Stream, -1);
            }

            if (viewer.Failed)
            {
                _failures.Enqueue(_time.GetUtcNow());
            }

            VideoLog.ViewerEnded(_logger, grant.Camera.Value, grant.Requester.User.Value, reason);
        }
    }

    private async Task AuditAsync(TicketGrant grant)
    {
        var (requester, now) = (grant.Requester, _time.GetUtcNow());
        foreach (var old in _audited.Where(a => now - a.Value >= AuditWindow).ToList())
        {
            _audited.TryRemove(old);
        }

        if (!_audited.TryAdd((requester.User, grant.Camera), now))
        {
            return;
        }

        AuditClientKind? client = Enum.TryParse<AuditClientKind>(requester.Client?.ToString(), out var kind) ? kind : null;
        try
        {
            await _audit.WriteAsync(new AuditRecord(new AuditAction("video.liveViewed"), AuditOutcome.Success,
                AuditActor.User(requester.User.Value, _names.NameOf(requester.User) ?? requester.User.Value.ToString("D"), client, requester.Workstation, requester.Address),
                [new AuditObjectRef("registry.device", grant.Camera.Value, _cameras.NameOf(grant.Camera))], null,
                JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["profile"] = grant.Stream.Profile.ToString() }, VideoJson.Default.DictionaryStringString)), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            _audited.TryRemove((requester.User, grant.Camera), out _);
            throw;
        }
    }
}
