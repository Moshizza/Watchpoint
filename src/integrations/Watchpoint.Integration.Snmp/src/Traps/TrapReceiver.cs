using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using Watchpoint.Integration.Snmp.Transport;

namespace Watchpoint.Integration.Snmp.Traps;

/// <summary>A decoded notification (trap or inform).</summary>
/// <param name="Version">The SNMP version.</param>
/// <param name="Oid">The notification OID (v1 traps translated as RFC 3584 §3.1).</param>
/// <param name="Varbinds">The varbinds, without <c>sysUpTime.0</c> and <c>snmpTrapOID.0</c>.</param>
/// <param name="IsInform">Whether the sender waits for an acknowledgement.</param>
/// <param name="Community">The community (v1/v2c).</param>
/// <param name="User">The USM user (v3).</param>
/// <param name="Message">The decoded message, to acknowledge an inform.</param>
internal sealed record TrapNotification(SnmpVersionCode Version, string Oid, IReadOnlyList<SnmpVarbind> Varbinds, bool IsInform, string? Community,
    string? User, ISnmpMessage Message)
{
    /// <summary>Gets the key identifying retransmissions of the same inform.</summary>
    public string DuplicateKey => Version + "/" + (Message.Version == VersionCode.V3 ? Message.MessageId() + "/" : string.Empty) + Message.RequestId();
}

/// <summary>What a datagram means: a notification, a reply to send at once (v3 discovery, time window), or a problem.</summary>
/// <param name="Notification">The notification, if any.</param>
/// <param name="Reply">A datagram to send back now, if any.</param>
/// <param name="Problem">Why the datagram was dropped, if it was.</param>
internal sealed record TrapDecodeResult(TrapNotification? Notification, byte[]? Reply, string? Problem);

/// <summary>
/// Decodes notifications (C-SNMP §6.3). v3 traps are authenticated with the sender as authoritative engine; for v3 informs this
/// receiver is authoritative: it answers discovery with its engine id, boots and time, and checks the time window.
/// </summary>
internal sealed class TrapReceiver(UserRegistry users, OctetString engineId, int engineBoots, TimeProvider time)
{
    /// <summary><c>SNMPv2-MIB::snmpTrapOID.0</c>.</summary>
    public const string SnmpTrapOid = "1.3.6.1.6.3.1.1.4.1.0";

    /// <summary>The generic v1 traps' notifications, <c>snmpTraps</c>.</summary>
    public const string SnmpTraps = "1.3.6.1.6.3.1.1.5";

    private const string UsmStats = "1.3.6.1.6.3.15.1.1.";
    private const int TimeWindowSeconds = 150;

    private readonly long _started = time.GetTimestamp();

    public OctetString EngineId => engineId;

    public int EngineBoots => engineBoots;

    /// <summary>Gets the engine time: seconds since the receiver started.</summary>
    public int EngineTime => (int)time.GetElapsedTime(_started).TotalSeconds;

    /// <summary>Builds a local engine id from the connection id (RFC 3411 format 5, net-snmp enterprise): stable across restarts.</summary>
    public static OctetString EngineIdOf(Guid connection) => new([0x80, 0x00, 0x1F, 0x88, 0x05, .. connection.ToByteArray()]);

    public TrapDecodeResult Decode(ReadOnlyMemory<byte> data)
    {
        if (!BerGuard.IsWellFormed(data.Span))
        {
            return new TrapDecodeResult(null, null, "undecodable: wrong lengths");
        }

        ISnmpMessage message;
        try
        {
            var bytes = data.ToArray();
            var messages = MessageFactory.ParseMessages(bytes, 0, bytes.Length, users);
            if (messages.Count == 0)
            {
                return new TrapDecodeResult(null, null, "empty datagram");
            }

            message = messages[0];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Anyone can send to the trap port: whatever the library throws on it is a bad datagram, not a failure of this handler.
            return new TrapDecodeResult(null, null, "undecodable: " + ex.Message);
        }

        try
        {
            return message.Version == VersionCode.V3 ? DecodeV3(message) : DecodeCommunity(message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TrapDecodeResult(null, null, "invalid notification: " + ex.Message);
        }
    }

    /// <summary>Builds the acknowledgement of an inform: a Response PDU echoing its varbinds.</summary>
    public byte[] Acknowledge(TrapNotification inform)
    {
        var message = inform.Message;
        var variables = message.Pdu().Variables;
        if (message.Version != VersionCode.V3)
        {
            return new ResponseMessage(message.RequestId(), message.Version, message.Parameters!.UserName, ErrorCode.NoError, 0, variables).ToBytes();
        }

        var privacy = users.Find(message.Parameters!.UserName) ?? DefaultPrivacyProvider.DefaultPair;
        var level = message.Header.SecurityLevel & ~Levels.Reportable;
        var parameters = new SecurityParameters(engineId, new Integer32(engineBoots), new Integer32(EngineTime), message.Parameters!.UserName,
            privacy.AuthenticationProvider.CleanDigest, privacy.Salt);
        var scope = new Scope(message.Scope!.ContextEngineId ?? engineId, message.Scope!.ContextName!, new ResponsePdu(message.RequestId(), ErrorCode.NoError, 0, variables));
        return new ResponseMessage(VersionCode.V3, new Header(new Integer32(message.MessageId()), new Integer32(Messenger.MaxMessageSize), level),
            parameters, scope, privacy, level.HasFlag(Levels.Authentication), null).ToBytes();
    }

    private static TrapDecodeResult DecodeCommunity(ISnmpMessage message)
    {
        var community = message.Parameters!.UserName.ToString();
        switch (message)
        {
            case TrapV1Message v1:
                {
                    var oid = v1.Generic == GenericCode.EnterpriseSpecific
                        ? SnmpCodec.Oid(v1.Enterprise) + ".0." + v1.Specific
                        : SnmpTraps + "." + ((int)v1.Generic + 1);
                    return Notification(SnmpVersionCode.V1, oid, [.. v1.Variables().Select(SnmpCodec.Varbind)], false, community, null, message);
                }

            case TrapV2Message or InformRequestMessage:
                return FromV2Pdu(SnmpVersionCode.V2c, message, community, null);
            default:
                return new TrapDecodeResult(null, null, "not a notification: " + message.TypeCode());
        }
    }

    private TrapDecodeResult DecodeV3(ISnmpMessage message)
    {
        var parameters = message.Parameters!;
        var isInform = message.TypeCode() == SnmpType.InformRequestPdu;

        // Discovery of this receiver's engine (before an inform): an unauthenticated request with an empty engine id.
        if (parameters.EngineId is null || parameters.EngineId.GetRaw().Length == 0)
        {
            return new TrapDecodeResult(null, Report(message, UsmStats + "4.0", DefaultPrivacyProvider.DefaultPair, OctetString.Empty), null);
        }

        var known = users.Find(parameters.UserName);
        if (!UsmChecks.Accept(message, known))
        {
            return new TrapDecodeResult(null, null, "authentication failed for user " + parameters.UserName);
        }

        if (!isInform && known is null)
        {
            return new TrapDecodeResult(null, null, "unknown user " + parameters.UserName);
        }

        if (isInform)
        {
            var privacy = known;
            if (privacy is null)
            {
                return new TrapDecodeResult(null, Report(message, UsmStats + "3.0", DefaultPrivacyProvider.DefaultPair, OctetString.Empty),
                    "unknown user " + parameters.UserName);
            }

            if (parameters.EngineId != engineId)
            {
                return new TrapDecodeResult(null, Report(message, UsmStats + "4.0", DefaultPrivacyProvider.DefaultPair, OctetString.Empty), null);
            }

            if (parameters.EngineBoots!.ToInt32() != engineBoots || Math.Abs(parameters.EngineTime!.ToInt32() - EngineTime) > TimeWindowSeconds)
            {
                return new TrapDecodeResult(null, Report(message, UsmStats + "2.0", privacy, parameters.UserName), null);
            }
        }
        else if (message.TypeCode() != SnmpType.TrapV2Pdu)
        {
            return new TrapDecodeResult(null, null, "not a notification: " + message.TypeCode());
        }

        return FromV2Pdu(SnmpVersionCode.V3, message, null, parameters.UserName.ToString());
    }

    private static TrapDecodeResult FromV2Pdu(SnmpVersionCode version, ISnmpMessage message, string? community, string? user)
    {
        // The library keeps sysUpTime.0 and snmpTrapOID.0 out of the PDU's variables (Enterprise holds the notification OID).
        var pdu = message.Pdu();
        var variables = pdu.Variables;
        ObjectIdentifier? trapOid = pdu switch
        {
            TrapV2Pdu trap => trap.Enterprise,
            InformRequestPdu inform => inform.Enterprise,
            _ => null,
        };
        var skip = 0;
        if (variables.Count >= 2 && SnmpCodec.Oid(variables[1].Id) == SnmpTrapOid && variables[1].Data is ObjectIdentifier explicitOid)
        {
            trapOid = explicitOid;
            skip = 2;
        }

        if (trapOid is null)
        {
            return new TrapDecodeResult(null, null, "notification without snmpTrapOID.0");
        }

        return Notification(version, SnmpCodec.Oid(trapOid), [.. variables.Skip(skip).Select(SnmpCodec.Varbind)],
            message.TypeCode() == SnmpType.InformRequestPdu, community, user, message);
    }

    private static TrapDecodeResult Notification(SnmpVersionCode version, string oid, IReadOnlyList<SnmpVarbind> varbinds, bool inform, string? community,
        string? user, ISnmpMessage message) =>
        new(new TrapNotification(version, oid, varbinds, inform, community, user, message), null, null);

    private byte[] Report(ISnmpMessage request, string oid, IPrivacyProvider privacy, OctetString user)
    {
        var authenticated = privacy is not DefaultPrivacyProvider || privacy.AuthenticationProvider is not DefaultAuthenticationProvider;
        var level = authenticated ? request.Header.SecurityLevel & ~Levels.Reportable : (Levels)0;
        var parameters = new SecurityParameters(engineId, new Integer32(engineBoots), new Integer32(EngineTime), user,
            authenticated ? privacy.AuthenticationProvider.CleanDigest : OctetString.Empty, authenticated ? privacy.Salt : OctetString.Empty);
        var pdu = new ReportPdu(request.RequestId(), ErrorCode.NoError, 0, [new Variable(new ObjectIdentifier(oid), new Counter32(1))]);
        return new ReportMessage(VersionCode.V3, new Header(new Integer32(request.MessageId()), new Integer32(Messenger.MaxMessageSize), level),
            parameters, new Scope(engineId, OctetString.Empty, pdu), authenticated ? privacy : DefaultPrivacyProvider.DefaultPair, null).ToBytes();
    }
}
