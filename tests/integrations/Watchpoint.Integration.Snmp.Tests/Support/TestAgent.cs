using System.Net;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using Watchpoint.Integration.Snmp.Polling;
using Watchpoint.Integration.Snmp.Mib;
using Watchpoint.Integration.Snmp.Transport;

namespace Watchpoint.Integration.Snmp.Tests.Support;

/// <summary>
/// An in-process SNMP agent on loopback UDP (v1, v2c, v3 USM with SharpSnmpLib providers): GET, GETNEXT, GETBULK, SET over an OID
/// table, engine discovery and time-window reports, forced reports and silence for failure tests.
/// </summary>
internal sealed class TestAgent : IAsyncDisposable
{
    private const string UsmStats = "1.3.6.1.6.3.15.1.1.";
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly SortedDictionary<string, SnmpValue> _values = new(MibRepository.OidComparer.Instance);
    private readonly Lock _lock = new();
    private readonly UserRegistry _users = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _requests;

    public TestAgent() => _loop = Task.Run(LoopAsync);

    public IPEndPoint EndPoint => (IPEndPoint)_udp.Client.LocalEndPoint!;

    public int Port => EndPoint.Port;

    public string ReadCommunity { get; set; } = "public";

    public string WriteCommunity { get; set; } = "private";

    public HashSet<string> Writable { get; } = new(StringComparer.Ordinal);

    public OctetString EngineId { get; } = new(Convert.FromHexString("80001F8880AABBCCDDEEFF0011"));

    public int EngineBoots { get; set; } = 3;

    public int EngineTime { get; set; } = 1000;

    /// <summary>Gets or sets a value indicating whether the agent ignores every request.</summary>
    public bool Silent { get; set; }

    /// <summary>Gets or sets a usmStats OID (suffix such as <c>5.0</c>) to report to every authenticated v3 request.</summary>
    public string? ForcedReport { get; set; }

    /// <summary>Gets or sets an error status returned for a SET of an OID (0 accepts).</summary>
    public Func<string, SnmpValue, int>? OnSet { get; set; }

    /// <summary>Gets or sets a value indicating whether requests with a wrong digest are answered anyway (a forger, for client checks).</summary>
    public bool IgnoreDigest { get; set; }

    /// <summary>Gets or sets a value indicating whether the next SET is ignored (a slow or lost answer).</summary>
    public bool DropNextSet { get; set; }

    /// <summary>Gets or sets how many of the next requests are lost: received, never answered.</summary>
    public int DropNext { get; set; }

    /// <summary>Gets or sets what the agent sends instead of its answer to a request datagram (<see langword="null"/>, also as its result, answers normally).</summary>
    public Func<byte[], byte[]?>? OddAnswer { get; set; }

    /// <summary>Gets or sets datagrams sent before each answer.</summary>
    public IReadOnlyList<byte[]> BeforeAnswer { get; set; } = [];

    /// <summary>Gets the last request received and where it came from.</summary>
    public UdpReceiveResult LastRequest { get; private set; }

    public int Requests => Volatile.Read(ref _requests);

    /// <summary>Gets how many polls began: each asks for the up time first, and makes several requests.</summary>
    public int Polls
    {
        get
        {
            lock (_lock)
            {
                return Log.Count(r => r.Oids is [PollPlanner.SysUpTime, ..]);
            }
        }
    }

    public List<(SnmpType Kind, IReadOnlyList<string> Oids)> Log { get; } = [];

    public void AddUser(string name, IPrivacyProvider privacy) => _users.Add(new OctetString(name), privacy);

    public void Set(string oid, SnmpValue value)
    {
        lock (_lock)
        {
            _values[oid] = value;
        }
    }

    public void Remove(string oid)
    {
        lock (_lock)
        {
            _values.Remove(oid);
        }
    }

    public SnmpValue? Get(string oid)
    {
        lock (_lock)
        {
            return _values.GetValueOrDefault(oid);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _values.Clear();
        }
    }

    /// <summary>Gets a v2c/v3-free trap sender bound to this agent's loopback address.</summary>
    public static async Task SendAsync(byte[] datagram, IPEndPoint target, CancellationToken ct)
    {
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await client.SendAsync(datagram, target, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        // The socket goes last: disposing it under a running send makes that send throw NullReferenceException.
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _udp.Dispose();
        _stop.Dispose();
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await _udp.ReceiveAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            LastRequest = received;
            Interlocked.Increment(ref _requests);
            if (Silent)
            {
                continue;
            }

            if (DropNext > 0)
            {
                DropNext--;
                continue;
            }

            byte[]? reply;
            try
            {
                reply = OddAnswer?.Invoke(received.Buffer) ?? Handle(received.Buffer);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                reply = null;
            }

            if (reply is not null)
            {
                try
                {
                    foreach (var datagram in BeforeAnswer)
                    {
                        await _udp.SendAsync(datagram, received.RemoteEndPoint, _stop.Token).ConfigureAwait(false);
                    }

                    await _udp.SendAsync(reply, received.RemoteEndPoint, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }
            }
        }
    }

    private byte[]? Handle(byte[] bytes)
    {
        var request = MessageFactory.ParseMessages(bytes, _users)[0];
        var pdu = request.Pdu();
        var oids = pdu.Variables.Select(v => SnmpCodec.Oid(v.Id)).ToList();
        if (DropNextSet && request.TypeCode() == SnmpType.SetRequestPdu)
        {
            DropNextSet = false;
            return null;
        }

        lock (_lock)
        {
            Log.Add((request.TypeCode(), oids));
        }

        if (request.Version != VersionCode.V3)
        {
            var community = request.Parameters!.UserName.ToString();
            var write = request.TypeCode() == SnmpType.SetRequestPdu;
            if (community != (write ? WriteCommunity : ReadCommunity) && !(community == WriteCommunity && !write))
            {
                return null;
            }

            var (status, index, variables) = Respond(request, v1: request.Version == VersionCode.V1);
            return new ResponseMessage(request.RequestId(), request.Version, request.Parameters!.UserName, status, index, variables).ToBytes();
        }

        if (request.Parameters!.EngineId!.GetRaw().Length == 0)
        {
            return Report(request, UsmStats + "4.0", DefaultPrivacyProvider.DefaultPair, OctetString.Empty);
        }

        var privacy = _users.Find(request.Parameters!.UserName);
        if (privacy is null)
        {
            return Report(request, UsmStats + "3.0", DefaultPrivacyProvider.DefaultPair, OctetString.Empty);
        }

        if (ForcedReport is { } forced)
        {
            return Report(request, UsmStats + forced, DefaultPrivacyProvider.DefaultPair, OctetString.Empty);
        }

        if (request.Parameters!.IsInvalid && !IgnoreDigest)
        {
            // RFC 3414 §3.2 step 6: a wrong digest is answered with usmStatsWrongDigests.
            return Report(request, UsmStats + "5.0", DefaultPrivacyProvider.DefaultPair, OctetString.Empty);
        }

        if (Math.Abs(request.Parameters!.EngineTime!.ToInt32() - EngineTime) > 150 || request.Parameters!.EngineBoots!.ToInt32() != EngineBoots)
        {
            return Report(request, UsmStats + "2.0", privacy, request.Parameters!.UserName);
        }

        var (s, i, vars) = Respond(request, v1: false);
        var level = request.Header.SecurityLevel & ~Levels.Reportable;
        var parameters = new SecurityParameters(EngineId, new Integer32(EngineBoots), new Integer32(EngineTime), request.Parameters!.UserName,
            privacy.AuthenticationProvider.CleanDigest, privacy.Salt);
        var scope = new Scope(EngineId, request.Scope!.ContextName!, new ResponsePdu(request.RequestId(), s, i, vars));
        return new ResponseMessage(VersionCode.V3, new Header(new Integer32(request.MessageId()), new Integer32(Messenger.MaxMessageSize), level),
            parameters, scope, privacy, level.HasFlag(Levels.Authentication), null).ToBytes();
    }

    private byte[] Report(ISnmpMessage request, string oid, IPrivacyProvider privacy, OctetString user)
    {
        var authenticated = privacy is not DefaultPrivacyProvider || privacy.AuthenticationProvider is not DefaultAuthenticationProvider;
        var level = authenticated ? request.Header.SecurityLevel & ~Levels.Reportable : (Levels)0;
        var parameters = new SecurityParameters(EngineId, new Integer32(EngineBoots), new Integer32(EngineTime), user,
            authenticated ? privacy.AuthenticationProvider.CleanDigest : OctetString.Empty, authenticated ? privacy.Salt : OctetString.Empty);
        var pdu = new ReportPdu(request.RequestId(), ErrorCode.NoError, 0, [new Variable(new ObjectIdentifier(oid), new Counter32(1))]);
        return new ReportMessage(VersionCode.V3, new Header(new Integer32(request.MessageId()), new Integer32(Messenger.MaxMessageSize), level),
            parameters, new Scope(EngineId, OctetString.Empty, pdu), authenticated ? privacy : DefaultPrivacyProvider.DefaultPair, null).ToBytes();
    }

    private (ErrorCode Status, int Index, List<Variable> Variables) Respond(ISnmpMessage request, bool v1)
    {
        var variables = request.Pdu().Variables;
        lock (_lock)
        {
            switch (request.TypeCode())
            {
                case SnmpType.GetRequestPdu:
                    {
                        var result = new List<Variable>();
                        for (var i = 0; i < variables.Count; i++)
                        {
                            var oid = SnmpCodec.Oid(variables[i].Id);
                            if (_values.TryGetValue(oid, out var value))
                            {
                                result.Add(new Variable(variables[i].Id, SnmpCodec.Encode(value)));
                            }
                            else if (v1)
                            {
                                return (ErrorCode.NoSuchName, i + 1, [.. variables]);
                            }
                            else
                            {
                                var parent = oid[..Math.Max(0, oid.LastIndexOf('.'))] + ".";
                                result.Add(new Variable(variables[i].Id,
                                    _values.Keys.Any(k => k.StartsWith(parent, StringComparison.Ordinal)) ? new NoSuchInstance() : new NoSuchObject()));
                            }
                        }

                        return (ErrorCode.NoError, 0, result);
                    }

                case SnmpType.GetNextRequestPdu:
                    {
                        var result = new List<Variable>();
                        for (var i = 0; i < variables.Count; i++)
                        {
                            if (Next(SnmpCodec.Oid(variables[i].Id)) is { } next)
                            {
                                result.Add(new Variable(new ObjectIdentifier(next.Key), SnmpCodec.Encode(next.Value)));
                            }
                            else if (v1)
                            {
                                return (ErrorCode.NoSuchName, i + 1, [.. variables]);
                            }
                            else
                            {
                                result.Add(new Variable(variables[i].Id, new EndOfMibView()));
                            }
                        }

                        return (ErrorCode.NoError, 0, result);
                    }

                case SnmpType.GetBulkRequestPdu:
                    {
                        var pdu = request.Pdu();
                        var nonRepeaters = Math.Min(pdu.ErrorStatus.ToInt32(), variables.Count);
                        var repetitions = pdu.ErrorIndex.ToInt32();
                        var result = new List<Variable>();
                        for (var i = 0; i < nonRepeaters; i++)
                        {
                            result.Add(NextVariable(SnmpCodec.Oid(variables[i].Id)));
                        }

                        var cursors = variables.Skip(nonRepeaters).Select(v => SnmpCodec.Oid(v.Id)).ToList();
                        for (var r = 0; r < repetitions && cursors.Count > 0; r++)
                        {
                            for (var c = 0; c < cursors.Count; c++)
                            {
                                var variable = NextVariable(cursors[c]);
                                result.Add(variable);
                                cursors[c] = SnmpCodec.Oid(variable.Id);
                            }
                        }

                        return (ErrorCode.NoError, 0, result);
                    }

                case SnmpType.SetRequestPdu:
                    {
                        for (var i = 0; i < variables.Count; i++)
                        {
                            var oid = SnmpCodec.Oid(variables[i].Id);
                            if (!Writable.Contains(oid))
                            {
                                return (v1 ? ErrorCode.NoSuchName : ErrorCode.NotWritable, i + 1, [.. variables]);
                            }

                            var status = OnSet?.Invoke(oid, SnmpCodec.Decode(variables[i].Data)) ?? 0;
                            if (status != 0)
                            {
                                return ((ErrorCode)status, i + 1, [.. variables]);
                            }
                        }

                        foreach (var variable in variables)
                        {
                            _values[SnmpCodec.Oid(variable.Id)] = SnmpCodec.Decode(variable.Data);
                        }

                        return (ErrorCode.NoError, 0, [.. variables]);
                    }

                default:
                    return (ErrorCode.GenError, 0, [.. variables]);
            }
        }
    }

    private Variable NextVariable(string oid) =>
        Next(oid) is { } next ? new Variable(new ObjectIdentifier(next.Key), SnmpCodec.Encode(next.Value)) : new Variable(new ObjectIdentifier(oid), new EndOfMibView());

    private KeyValuePair<string, SnmpValue>? Next(string oid)
    {
        foreach (var pair in _values)
        {
            if (MibRepository.OidComparer.Instance.Compare(pair.Key, oid) > 0)
            {
                return pair;
            }
        }

        return null;
    }
}
