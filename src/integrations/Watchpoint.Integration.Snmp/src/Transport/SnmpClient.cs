using System.Net;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;

namespace Watchpoint.Integration.Snmp.Transport;

/// <summary>The kind of PDU a request sends.</summary>
internal enum SnmpPduKind
{
    Get,
    GetNext,
    GetBulk,
    Set,
}

/// <summary>A request: its PDU kind and varbinds (values only for SET).</summary>
internal sealed record SnmpRequest(SnmpPduKind Kind, IReadOnlyList<SnmpVarbind> Varbinds, int NonRepeaters = 0, int MaxRepetitions = 0)
{
    private static readonly SnmpValue _null = new(SnmpValueType.Null, string.Empty, null);

    public static SnmpRequest Get(IEnumerable<string> oids) => new(SnmpPduKind.Get, [.. oids.Select(o => new SnmpVarbind(o, _null))]);

    public static SnmpRequest GetNext(IEnumerable<string> oids) => new(SnmpPduKind.GetNext, [.. oids.Select(o => new SnmpVarbind(o, _null))]);

    public static SnmpRequest GetBulk(IEnumerable<string> oids, int maxRepetitions) =>
        new(SnmpPduKind.GetBulk, [.. oids.Select(o => new SnmpVarbind(o, _null))], 0, maxRepetitions);

    public static SnmpRequest Set(IEnumerable<SnmpVarbind> varbinds) => new(SnmpPduKind.Set, [.. varbinds]);
}

/// <summary>SNMP error-status values (RFC 3416 §3).</summary>
internal static class SnmpErrorStatus
{
    public const int NoError = 0;
    public const int TooBig = 1;
    public const int NoSuchName = 2;
    public const int BadValue = 3;
    public const int ReadOnly = 4;
    public const int GenErr = 5;
    public const int NoAccess = 6;
    public const int WrongType = 7;
    public const int WrongLength = 8;
    public const int WrongEncoding = 9;
    public const int WrongValue = 10;
    public const int NoCreation = 11;
    public const int InconsistentValue = 12;
    public const int ResourceUnavailable = 13;
    public const int CommitFailed = 14;
    public const int UndoFailed = 15;
    public const int AuthorizationError = 16;
    public const int NotWritable = 17;
    public const int InconsistentName = 18;

    private static readonly string[] _names =
    [
        "noError", "tooBig", "noSuchName", "badValue", "readOnly", "genErr", "noAccess", "wrongType", "wrongLength", "wrongEncoding",
        "wrongValue", "noCreation", "inconsistentValue", "resourceUnavailable", "commitFailed", "undoFailed", "authorizationError",
        "notWritable", "inconsistentName",
    ];

    public static string Name(int status) => status >= 0 && status < _names.Length ? _names[status] : "error " + status;
}

/// <summary>A response PDU.</summary>
internal sealed record SnmpResponse(int ErrorStatus, int ErrorIndex, IReadOnlyList<SnmpVarbind> Varbinds);

/// <summary>Why a request failed.</summary>
internal enum SnmpFailure
{
    /// <summary>No response after the retries.</summary>
    Timeout,

    /// <summary>The agent's address does not resolve.</summary>
    Unresolved,

    /// <summary>A v3 security report (unknown user, wrong digest, …) or a missing secret.</summary>
    Authentication,
}

/// <summary>A failed request.</summary>
internal sealed class SnmpRequestException(SnmpFailure failure, string message) : Exception(message)
{
    public SnmpFailure Failure { get; } = failure;
}

/// <summary>Sends requests to agents.</summary>
internal interface ISnmpClient
{
    /// <summary>Sends a request with the session's timeout and retries; throws <see cref="SnmpRequestException"/> on failure.</summary>
    ValueTask<SnmpResponse> SendAsync(AgentSession session, SnmpRequest request, CancellationToken ct);

    /// <summary>Gets the request counters, when the client keeps them.</summary>
    SnmpClientStats? Stats => null;
}

/// <summary>Per-agent protocol state: endpoint, credentials, v3 engine parameters.</summary>
internal sealed class AgentSession
{
    public AgentSession(SnmpAgent agent, OctetString? community, OctetString? user, OctetString? contextName, IPrivacyProvider? privacy)
    {
        Agent = agent;
        Community = community;
        User = user;
        ContextName = contextName ?? OctetString.Empty;
        Privacy = privacy;
        Registry = new UserRegistry();
        if (user is not null && privacy is not null)
        {
            Registry.Add(user, privacy);
        }
    }

    public SnmpAgent Agent { get; }

    /// <summary>Gets or sets where the connection's protocol trace goes.</summary>
    public SnmpTrace? Trace { get; set; }

    public OctetString? Community { get; }

    public OctetString? User { get; }

    public OctetString ContextName { get; }

    public IPrivacyProvider? Privacy { get; }

    /// <summary>Gets the registry used to decode this agent's v3 messages.</summary>
    public UserRegistry Registry { get; }

    public VersionCode Version => Agent.Version switch
    {
        SnmpVersionCode.V1 => VersionCode.V1,
        SnmpVersionCode.V2c => VersionCode.V2,
        _ => VersionCode.V3,
    };

    /// <summary>Gets or sets the resolved endpoint.</summary>
    public IPEndPoint? Endpoint { get; set; }

    /// <summary>Gets or sets the last v3 discovery or time-window report (engine id, boots, time), and when it arrived.</summary>
    public ISnmpMessage? Report { get; set; }

    public DateTimeOffset ReportAt { get; set; }

    /// <summary>Gets the agent's authoritative engine id, once discovered.</summary>
    public string? EngineId => Report?.Parameters.EngineId is { } id ? Convert.ToHexString(id.GetRaw()) : null;
}

/// <summary>Builds sessions from settings and secrets.</summary>
internal static class AgentSessions
{
#pragma warning disable CS0618 // MD5, SHA-1 and DES are legacy but supported, with a security warning (C-SNMP §1).

    /// <summary>Creates the authentication provider of a protocol.</summary>
    public static IAuthenticationProvider? Authentication(AuthProtocol protocol, OctetString phrase) => protocol switch
    {
        AuthProtocol.Md5 => new MD5AuthenticationProvider(phrase),
        AuthProtocol.Sha1 => new SHA1AuthenticationProvider(phrase),
        AuthProtocol.Sha224 => new Sha224AuthenticationProvider(phrase),
        AuthProtocol.Sha256 => new SHA256AuthenticationProvider(phrase),
        AuthProtocol.Sha384 => new SHA384AuthenticationProvider(phrase),
        AuthProtocol.Sha512 => new SHA512AuthenticationProvider(phrase),
        _ => null,
    };

    /// <summary>Creates the privacy provider of a credential set; DefaultPrivacyProvider for noPriv.</summary>
    public static IPrivacyProvider Privacy(AuthProtocol auth, string? authPhrase, PrivProtocol priv, string? privPhrase)
    {
        var authentication = auth == AuthProtocol.None
            ? DefaultAuthenticationProvider.Instance
            : Authentication(auth, new OctetString(authPhrase ?? throw new SnmpRequestException(SnmpFailure.Authentication, "The authentication key is not set.")))!;
        if (priv == PrivProtocol.None)
        {
            return new DefaultPrivacyProvider(authentication);
        }

        var phrase = new OctetString(privPhrase ?? throw new SnmpRequestException(SnmpFailure.Authentication, "The privacy key is not set."));
        IPrivacyProvider library = priv switch
        {
            PrivProtocol.Des => new DESPrivacyProvider(phrase, authentication),
            PrivProtocol.Aes128 => new AESPrivacyProvider(phrase, authentication),
            PrivProtocol.Aes192 => new AES192PrivacyProvider(phrase, authentication),
            _ => new AES256PrivacyProvider(phrase, authentication),
        };
        return new CheckedPrivacyProvider(library, priv, phrase);
    }
#pragma warning restore CS0618
}

/// <summary>USM checks the library leaves to the caller (RFC 3414 §3.2).</summary>
internal static class UsmChecks
{
    /// <summary>
    /// Whether a received message passes USM: a v3 message's digest must be valid (the library only flags it), and a message other
    /// than a report must be at least at the security level of the user it names, so a forged noAuth message cannot pass for an
    /// authenticated user. Reports may come unauthenticated (discovery, error counters).
    /// </summary>
    public static bool Accept(ISnmpMessage message, IPrivacyProvider? privacy)
    {
        if (message.Version != VersionCode.V3)
        {
            return true;
        }

        if (message.Parameters?.IsInvalid == true)
        {
            return false;
        }

        if (message.TypeCode() == SnmpType.ReportPdu || privacy is null)
        {
            return true;
        }

        var level = message.Header.SecurityLevel;
        return (privacy.AuthenticationProvider is DefaultAuthenticationProvider || level.HasFlag(Levels.Authentication))
            && (privacy is DefaultPrivacyProvider || level.HasFlag(Levels.Privacy));
    }
}
