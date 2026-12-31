using Microsoft.Extensions.Logging;

namespace Watchpoint.Integration.Snmp;

/// <summary>Log events of the SNMP connector (spec C-SNMP §9, ids 5400–5499).</summary>
internal static partial class SnmpLog
{
    [LoggerMessage(EventId = 5400, Level = LogLevel.Information, Message = "SNMP connector started: {Agents} agents, {Profiles} profiles, traps on UDP {Port}")]
    public static partial void Started(ILogger logger, int agents, int profiles, string port);

    [LoggerMessage(EventId = 5401, Level = LogLevel.Warning, Message = "Agent {AgentId} unreachable after {Retries} retries")]
    public static partial void AgentUnreachable(ILogger logger, string agentId, int retries);

    [LoggerMessage(EventId = 5402, Level = LogLevel.Warning, Message = "Agent {AgentId} authentication failed ({Report})")]
    public static partial void AgentAuthenticationFailed(ILogger logger, string agentId, string report);

    [LoggerMessage(EventId = 5403, Level = LogLevel.Information, Message = "Agent {AgentId} reachable again")]
    public static partial void AgentOnline(ILogger logger, string agentId);

    [LoggerMessage(EventId = 5404, Level = LogLevel.Debug, Message = "Agent {AgentId} mapping problem: {Problem}")]
    public static partial void MappingProblem(ILogger logger, string agentId, string problem);

    [LoggerMessage(EventId = 5405, Level = LogLevel.Warning, Message = "Poll of agent {AgentId} skipped (previous still running)")]
    public static partial void PollSkipped(ILogger logger, string agentId);

    [LoggerMessage(EventId = 5441, Level = LogLevel.Debug, Message = "Poll of agent {AgentId} skipped again (previous still running)")]
    public static partial void PollSkippedAgain(ILogger logger, string agentId);

    [LoggerMessage(EventId = 5406, Level = LogLevel.Warning, Message = "{Count} datagrams that answer no request dropped, the last from {Source}")]
    public static partial void DatagramsDropped(ILogger logger, long count, string source);

    [LoggerMessage(EventId = 5410, Level = LogLevel.Information, Message = "MIB {Module} imported ({Objects} objects, {Problems} problems)")]
    public static partial void MibImported(ILogger logger, string module, int objects, int problems);

    [LoggerMessage(EventId = 5420, Level = LogLevel.Debug, Message = "Trap {Oid} from {Source} mapped to {Device}")]
    public static partial void TrapMapped(ILogger logger, string oid, string source, string device);

    [LoggerMessage(EventId = 5421, Level = LogLevel.Warning, Message = "Trap from unknown source {Source}")]
    public static partial void TrapUnknownSource(ILogger logger, string source);

    [LoggerMessage(EventId = 5422, Level = LogLevel.Warning, Message = "Traps from more than {Count} unknown sources: further ones are not logged for now")]
    public static partial void TrapUnknownSourcesFull(ILogger logger, int count);

    [LoggerMessage(EventId = 5423, Level = LogLevel.Warning, Message = "More than {Count} informs within the duplicate window: the oldest are forgotten (logged once a minute)")]
    public static partial void InformsForgotten(ILogger logger, int count);

    [LoggerMessage(EventId = 5430, Level = LogLevel.Warning, Message = "UDP port {Port} unavailable: {Error}")]
    public static partial void PortUnavailable(ILogger logger, int port, string error);

    [LoggerMessage(EventId = 5440, Level = LogLevel.Warning, Message = "Diagnostics SET on agent {AgentId}: {Oid} ({Type}) = {Value}")]
    public static partial void DiagnosticSet(ILogger logger, string agentId, string oid, string type, string value);

    [LoggerMessage(EventId = 5442, Level = LogLevel.Information, Message = "Polls of agent {AgentId} are on time again")]
    public static partial void OnTimeAgain(ILogger logger, string agentId);
}
