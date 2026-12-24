using System.Globalization;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;

namespace Watchpoint.Integration.Snmp.Transport;

/// <summary>Request counters of the client.</summary>
internal sealed class SnmpClientStats
{
    private long _requests;
    private long _timeouts;
    private long _undecodable;

    public long Requests => Interlocked.Read(ref _requests);

    public long Timeouts => Interlocked.Read(ref _timeouts);

    public long Undecodable => Interlocked.Read(ref _undecodable);

    internal void Request() => Interlocked.Increment(ref _requests);

    internal void Timeout() => Interlocked.Increment(ref _timeouts);

    internal void BadDatagram() => Interlocked.Increment(ref _undecodable);
}

/// <summary>
/// One UDP socket for every agent of a connection: requests are encoded with SharpSnmpLib, responses are matched by source endpoint,
/// version and request id (v3: also message id, engine and user). Timeouts and retries use the connector's time provider. v3 engine discovery and time-window
/// re-synchronisation (RFC 3414 §4) are handled here; security reports become <see cref="SnmpFailure.Authentication"/> failures.
/// </summary>
internal sealed class UdpSnmpClient : ISnmpClient, IAsyncDisposable
{
    private const string UsmStats = "1.3.6.1.6.3.15.1.1.";
    private static readonly TimeSpan _reportLifetime = TimeSpan.FromSeconds(120);

    private readonly Socket _socket;
    private readonly TimeProvider _time;
    private readonly Func<string, CancellationToken, ValueTask<IPAddress[]>> _resolve;
    private readonly ConcurrentDictionary<string, AgentSession> _byEndpoint = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Endpoint, int Id), PendingRequest> _pending = new();
    private readonly Action<string, long>? _dropped;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _receive;

    // Used by the receive loop only.
    private long _unreported;
    private long? _reportedAt;

    /// <summary>Opens the socket.</summary>
    /// <param name="time">The clock of timeouts and retries.</param>
    /// <param name="resolve">Resolves host names; DNS when <see langword="null"/>.</param>
    /// <param name="dropped">Told the last source and the number of dropped datagrams, at most once per <see cref="DropReportInterval"/>.</param>
    public UdpSnmpClient(TimeProvider time, Func<string, CancellationToken, ValueTask<IPAddress[]>>? resolve = null, Action<string, long>? dropped = null)
    {
        _dropped = dropped;
        _time = time;
        _resolve = resolve ?? ((host, ct) => new ValueTask<IPAddress[]>(Dns.GetHostAddressesAsync(host, ct)));
        _socket = CreateSocket();
        _receive = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>How often dropped datagrams are reported, so a flood cannot fill the log.</summary>
    internal static TimeSpan DropReportInterval { get; } = TimeSpan.FromMinutes(10);

    public SnmpClientStats Stats { get; } = new();

    /// <inheritdoc/>
    public async ValueTask<SnmpResponse> SendAsync(AgentSession session, SnmpRequest request, CancellationToken ct)
    {
        var endpoint = await EndpointAsync(session, ct).ConfigureAwait(false);
        var key = Key(endpoint);
        _byEndpoint[key] = session;
        if (session.Version == VersionCode.V3 && (session.Report is null || _time.GetUtcNow() - session.ReportAt > _reportLifetime))
        {
            await DiscoverAsync(session, endpoint, ct).ConfigureAwait(false);
        }

        var resynchronised = false;
        var rediscovered = false;
        for (var attempt = 0; attempt <= session.Agent.Retries; attempt++)
        {
            var message = Build(session, request);
            if (session.Trace is { Enabled: true } trace)
            {
                trace.Write("SENT", string.Create(CultureInfo.InvariantCulture, $"{endpoint} {request.Kind} request {message.RequestId()}"),
                    message.ToBytes().Length, request.Varbinds);
            }

            var reply = await ExchangeAsync(session, endpoint, message, ct).ConfigureAwait(false);
            if (reply is null)
            {
                continue;
            }

            if (reply is ReportMessage report)
            {
                var oid = report.Pdu().Variables.Count > 0 ? SnmpCodec.Oid(report.Pdu().Variables[0].Id) : string.Empty;
                if (oid == UsmStats + "2.0" && !resynchronised)
                {
                    // usmStatsNotInTimeWindows: the report carries the agent's current boots and time.
                    session.Report = report;
                    session.ReportAt = _time.GetUtcNow();
                    resynchronised = true;
                    attempt--;
                    continue;
                }

                if (oid == UsmStats + "4.0" && !rediscovered)
                {
                    await DiscoverAsync(session, endpoint, ct).ConfigureAwait(false);
                    rediscovered = true;
                    attempt--;
                    continue;
                }

                throw new SnmpRequestException(SnmpFailure.Authentication, ReportText(oid));
            }

            var pdu = reply.Pdu();
            return new SnmpResponse(pdu.ErrorStatus.ToInt32(), pdu.ErrorIndex.ToInt32(), [.. pdu.Variables.Select(SnmpCodec.Varbind)]);
        }

        throw new SnmpRequestException(SnmpFailure.Timeout,
            $"No response from {session.Agent.Address}:{session.Agent.Port} after {session.Agent.Retries + 1} attempts.");
    }

    /// <summary>Gets a plain message for a usmStats report OID (RFC 3414 §5).</summary>
    public static string ReportText(string oid) => oid switch
    {
        UsmStats + "1.0" => "The agent does not support the requested security level (authentication or privacy).",
        UsmStats + "2.0" => "The agent's clock is out of the time window.",
        UsmStats + "3.0" => "The agent does not know this user name.",
        UsmStats + "4.0" => "The agent's engine id changed.",
        UsmStats + "5.0" => "Wrong authentication key or protocol.",
        UsmStats + "6.0" => "Wrong privacy key or protocol.",
        _ => "The agent rejected the request (" + oid + ").",
    };

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _socket.Dispose();
        try
        {
            await _receive.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        foreach (var pending in _pending.Values)
        {
            pending.Answer.TrySetCanceled();
        }

        _stop.Dispose();
    }

    private static Socket CreateSocket()
    {
        Socket socket;
        try
        {
            socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
            socket.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        }
        catch (SocketException)
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        }

        if (OperatingSystem.IsWindows())
        {
            // SIO_UDP_CONNRESET off: an ICMP port unreachable must not fault the shared receive loop.
            socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
        }

        return socket;
    }

    private static string Key(IPEndPoint endpoint) =>
        (endpoint.Address.IsIPv4MappedToIPv6 ? endpoint.Address.MapToIPv4() : endpoint.Address) + "|" + endpoint.Port;

    private static ISnmpMessage Build(AgentSession session, SnmpRequest request)
    {
        var variables = request.Kind == SnmpPduKind.Set
            ? request.Varbinds.Select(SnmpCodec.Variable).ToList()
            : request.Varbinds.Select(v => SnmpCodec.Variable(v.Oid)).ToList();
        var requestId = Messenger.NextRequestId;
        if (session.Version != VersionCode.V3)
        {
            var community = session.Community ?? throw new SnmpRequestException(SnmpFailure.Authentication, "The community is not set.");
            return request.Kind switch
            {
                SnmpPduKind.Get => new GetRequestMessage(requestId, session.Version, community, variables),
                SnmpPduKind.GetNext => new GetNextRequestMessage(requestId, session.Version, community, variables),
                SnmpPduKind.GetBulk => new GetBulkRequestMessage(requestId, session.Version, community, request.NonRepeaters, request.MaxRepetitions, variables),
                _ => new SetRequestMessage(requestId, session.Version, community, variables),
            };
        }

        var messageId = Messenger.NextMessageId;
        var user = session.User!;
        var privacy = session.Privacy!;
        var report = session.Report!;
        var size = Messenger.MaxMessageSize;
        return request.Kind switch
        {
            SnmpPduKind.Get => new GetRequestMessage(VersionCode.V3, messageId, requestId, user, session.ContextName, variables, privacy, size, report),
            SnmpPduKind.GetNext => new GetNextRequestMessage(VersionCode.V3, messageId, requestId, user, session.ContextName, variables, privacy, size, report),
            SnmpPduKind.GetBulk => new GetBulkRequestMessage(VersionCode.V3, messageId, requestId, user, session.ContextName, request.NonRepeaters,
                request.MaxRepetitions, variables, privacy, size, report),
            _ => new SetRequestMessage(VersionCode.V3, messageId, requestId, user, session.ContextName, variables, privacy, size, report),
        };
    }

    private async ValueTask<IPEndPoint> EndpointAsync(AgentSession session, CancellationToken ct)
    {
        if (session.Endpoint is { } known)
        {
            return known;
        }

        var host = session.Agent.Address;
        if (!IPAddress.TryParse(host, out var address))
        {
            IPAddress[] addresses;
            try
            {
                addresses = await _resolve(host, ct).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                throw new SnmpRequestException(SnmpFailure.Unresolved, $"Cannot resolve {host}: {ex.Message}");
            }

            address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault()
                ?? throw new SnmpRequestException(SnmpFailure.Unresolved, $"Cannot resolve {host}.");
        }

        if (_socket.AddressFamily == AddressFamily.InterNetwork && address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            throw new SnmpRequestException(SnmpFailure.Unresolved, $"IPv6 is not available for {host}.");
        }

        session.Endpoint = new IPEndPoint(address, session.Agent.Port);
        return session.Endpoint;
    }

    private async ValueTask DiscoverAsync(AgentSession session, IPEndPoint endpoint, CancellationToken ct)
    {
        for (var attempt = 0; attempt <= session.Agent.Retries; attempt++)
        {
            var messageId = Messenger.NextMessageId;
            var discovery = new Discovery(messageId, Messenger.NextRequestId, Messenger.MaxMessageSize);
            if (session.Trace is { Enabled: true } trace)
            {
                trace.Write("SENT", endpoint + " engine discovery", discovery.ToBytes().Length);
            }

            var reply = await ExchangeAsync(session, endpoint, discovery.ToBytes(), messageId, null, ct).ConfigureAwait(false);
            if (reply is ReportMessage report)
            {
                session.Report = report;
                session.ReportAt = _time.GetUtcNow();
                return;
            }
        }

        throw new SnmpRequestException(SnmpFailure.Timeout,
            $"No response to SNMPv3 engine discovery from {session.Agent.Address}:{session.Agent.Port} after {session.Agent.Retries + 1} attempts.");
    }

    private ValueTask<ISnmpMessage?> ExchangeAsync(AgentSession session, IPEndPoint endpoint, ISnmpMessage message, CancellationToken ct) =>
        ExchangeAsync(session, endpoint, message.ToBytes(), message.Version == VersionCode.V3 ? message.MessageId() : message.RequestId(),
            message.RequestId(), ct);

    private async ValueTask<ISnmpMessage?> ExchangeAsync(AgentSession session, IPEndPoint endpoint, byte[] bytes, int id, int? requestId,
        CancellationToken ct)
    {
        var key = (Key(endpoint), id);
        var completion = new TaskCompletionSource<ISnmpMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[key] = new PendingRequest(session, session.EngineId, requestId, completion);
        Stats.Request();
        try
        {
            await _socket.SendToAsync(bytes, SocketFlags.None, endpoint, ct).ConfigureAwait(false);
            return await completion.Task.WaitAsync(session.Agent.Timeout, _time, ct).ConfigureAwait(false);
        }
        catch (System.TimeoutException)
        {
            Stats.Timeout();
            return null;
        }
        catch (SocketException)
        {
            // Network unreachable and similar: counts as no response.
            Stats.Timeout();
            return null;
        }
        finally
        {
            _pending.TryRemove(key, out _);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[65_535];
        EndPoint any = _socket.AddressFamily == AddressFamily.InterNetworkV6 ? new IPEndPoint(IPAddress.IPv6Any, 0) : new IPEndPoint(IPAddress.Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            var key = Key((IPEndPoint)received.RemoteEndPoint);
            if (!_byEndpoint.TryGetValue(key, out var session) || !BerGuard.IsWellFormed(buffer.AsSpan(0, received.ReceivedBytes)))
            {
                Drop(key);
                continue;
            }

            try
            {
                foreach (var message in MessageFactory.ParseMessages(buffer, 0, received.ReceivedBytes, session.Registry))
                {
                    if (session.Trace is { Enabled: true } trace)
                    {
                        var pdu = message.Pdu();
                        trace.Write("RECEIVED", string.Create(CultureInfo.InvariantCulture,
                            $"{received.RemoteEndPoint} {message.TypeCode()} request {message.RequestId()}, error status {pdu.ErrorStatus.ToInt32()}"),
                            received.ReceivedBytes, pdu.Variables.Select(SnmpCodec.Varbind));
                    }

                    Dispatch(key, session, message);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Undecodable, or not decryptable with this agent's keys: a wrong key surfaces as a timeout or a report.
                // Nothing a datagram holds may end this loop: every agent of the connection depends on it.
                Drop(key);
            }
        }
    }

    /// <summary>Completes the request a message answers; anything but a valid answer is counted and dropped, so the request times out.</summary>
    private void Dispatch(string endpoint, AgentSession session, ISnmpMessage message)
    {
        // Only a response or a v3 report answers a request (not a trap, nor our own request echoed back). A wrong digest or a lower
        // security level than the user's is not from the agent we talk to.
        if (message.TypeCode() is not (SnmpType.ResponsePdu or SnmpType.ReportPdu) || !UsmChecks.Accept(message, session.Privacy))
        {
            Drop(endpoint);
            return;
        }

        var key = (endpoint, message.Version == VersionCode.V3 ? message.MessageId() : message.RequestId());
        if (!_pending.TryGetValue(key, out var pending))
        {
            return;   // usually the late answer to a request that already timed out
        }

        if (!pending.IsAnsweredBy(message))
        {
            Drop(endpoint);
        }
        else if (_pending.TryRemove(key, out _))
        {
            pending.Answer.TrySetResult(message);
        }
    }

    /// <summary>Counts a dropped datagram and reports the count now and then.</summary>
    private void Drop(string source)
    {
        Stats.BadDatagram();
        _unreported++;
        if (_dropped is null || (_reportedAt is { } last && _time.GetElapsedTime(last) < DropReportInterval))
        {
            return;
        }

        _reportedAt = _time.GetTimestamp();
        _dropped(source, _unreported);
        _unreported = 0;
    }

    /// <summary>A datagram waiting for its answer.</summary>
    /// <param name="Session">The agent it was sent to.</param>
    /// <param name="EngineId">The agent's v3 engine when it was sent, once discovered.</param>
    /// <param name="RequestId">The PDU's request id; none for an engine discovery, which only a report answers.</param>
    /// <param name="Answer">Completed by the answer.</param>
    private sealed record PendingRequest(AgentSession Session, string? EngineId, int? RequestId, TaskCompletionSource<ISnmpMessage> Answer)
    {
        /// <summary>
        /// Whether a message whose source and id match also has the request's version and, for a v3 response, its request id, engine and
        /// user. A v3 report names the agent's real engine and often no user or request id, so those are not compared.
        /// </summary>
        public bool IsAnsweredBy(ISnmpMessage message) =>
            message.Version == Session.Version
            && (message.Version != VersionCode.V3 || message.TypeCode() == SnmpType.ReportPdu
                || (message.RequestId() == RequestId
                    && message.Parameters.UserName.Equals(Session.User)
                    && message.Parameters.EngineId is { } engine && Convert.ToHexString(engine.GetRaw()) == EngineId));
    }
}
